using System.Buffers;
using Chalk.Catalog;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Array = System.Array;

namespace PivotTable.Sample;

/// <summary>
///     The brokerage's tables in ChalkQL, by their handles: what the provider's loop refreshes, and what the statements
///     read. Declared here, apart from the loop, so a test makes a view over the very declarations the page's are made over:
///     what ChalkQL accepts depends on them.
/// </summary>
internal sealed record Tables(
    PocoTable<Posting> Postings,
    PocoTable<Journal> Journal,
    PocoTable<HedgeFill> Fills,
    PocoTable<PositionRisk> Risk,
    PocoTable<Mark> Marks,
    PocoTable<ConversionRate> Rates,
    PocoTable<ZoneOffset> Zones,
    PocoTable<Ccy> Ccys,
    PocoTable<Instrument> Instruments,
    PocoTable<Cpty> Cptys,
    PocoTable<Account> Accounts)
{
    /// <summary>The source: each table with its order, keys and indexes, empty but for the desk's own; and the trading days.</summary>
    public static PocoSource Declare(Pools pools, out Tables tables)
    {
        var source = new PocoSourceBuilder("brokerage")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .DefaultDecimalScale(
                8) // quantities, balances, a hedge's PnL: DECIMAL(28,8); prices, rates, a client's PnL: DOUBLE
            .AddTable("time_zones", TimeZones.Offsets, out var zones,
                t => t.OrderedBy(x => x.Zone).ThenBy(x => x.Starts)) // the application's: fixed
            .AddTable("ccy", Desk.Ccys, out var ccys,
                t => t.OrderedBy(x => x.CcyId).UniqueKey(x => x.CcyId))
            .AddTable("instrument", Desk.Instruments, out var instruments,
                t => t.OrderedBy(x => x.InstrumentId).UniqueKey(x => x.InstrumentId))
            .AddTable("cpty", Array.Empty<Cpty>(), out var cptys,
                t => t.OrderedBy(x => x.CptyId).UniqueKey(x => x.CptyId))
            .AddTable("account", Array.Empty<Account>(), out var accounts,
                t => t.OrderedBy(x => x.AccountId).UniqueKey(x => x.AccountId))
            // The ledger and the hedges, append-only: each row as it happened.
            .AddTable("posting", Array.Empty<Posting>(), out var postings,
                t => t.OrderedBy(x => x.UpdateTime).ArrayPool(pools.Postings.Pool))
            // The journal, by account then time too: an account's balance as of a time is an index lookup.
            .AddTable("journal", Array.Empty<Journal>(), out var journal,
                t => t.OrderedBy(x => x.JournalId).UniqueKey(x => x.JournalId).Index(x => x.AccountId, x => x.UpdateTime)
                    .ArrayPool(pools.Journal.Pool))
            // A position's rows, by account, channel and time — unique: a position changes once at a time (a window over a
            // position's rows, LAG say, is maintained over a unique order). The key is declared as well as the index: a
            // view required to be totally ordered, the house's drawdown, is judged by keys.
            .AddTable("position_risk", Array.Empty<PositionRisk>(), out var positionRisk,
                t => t.OrderedBy(x => x.UpdateTime).UniqueKey(x => x.AccountId, x => x.Channel, x => x.UpdateTime)
                    .UniqueIndex(x => x.AccountId, x => x.Channel, x => x.UpdateTime).ArrayPool(pools.Risk.Pool))
            .AddTable("fills", Array.Empty<HedgeFill>(), out var fills,
                t => t.OrderedBy(x => x.UpdateTime).UniqueKey(x => x.FillId).ArrayPool(pools.Fills.Pool))
            // The marks, by time; and by instrument, then time — and indexed by time: the house's drawdown reads the last
            // hours' marks, a range, not every day kept.
            .AddTable("marks", Array.Empty<Mark>(), out var marks,
                t => t.OrderedBy(x => x.Ts).ThenBy(x => x.InstrumentId).Index(x => x.InstrumentId, x => x.Ts)
                    .Index(x => x.Ts).ArrayPool(pools.Marks.Pool))
            // The rates, by time; and by symbol, then time: a reporting currency's rates are an index lookup (and indexed by
            // time, as the marks are).
            .AddTable("conversion_rate", Array.Empty<ConversionRate>(), out var rates,
                t => t.OrderedBy(x => x.Ts).ThenBy(x => x.Symbol).Index(x => x.Symbol, x => x.Ts).Index(x => x.Ts)
                    .ArrayPool(pools.Rates.Pool))
            // A zone's trading days ending at a cutoff (on the hour), as of now — in SQL, from time_zones: a macro, inlined.
            .AddFunction("trading_days", f => f.TableFunction()
                .Parameter<string>("zone_name").Parameter<int>("cutoff_hour")
                .Column<string>("trading_day").Column<int>("days_ago").Column("opens", ChalkType.Timestamp())
                .Column("closes", ChalkType.Timestamp())
                .Sql(PivotCriteria.TradingDaysSql))
            .Build();
        tables = new Tables(postings, journal, fills, positionRisk, marks, rates, zones, ccys, instruments, cptys, accounts);
        return source;
    }
}

/// <summary>
///     A table's row arrays: its pool — ChalkQL's arrays for the table come from it and go back to it, its appends'
///     and the rewrites handed over — and the rows of its last rewrite, kept: ours to splice in once it's committed.
/// </summary>
internal sealed class Pooled<T>
{
    public readonly ArrayPool<T> Pool = ArrayPool<T>.Create(1 << 22, 4); // (an array past 4M rows isn't kept)
    public readonly List<T> Rewritten = [];
}

/// <summary>The tables' row arrays, each its pool (<see cref="Pooled{T}" />).</summary>
internal sealed class Pools
{
    public readonly Pooled<HedgeFill> Fills = new();
    public readonly Pooled<Journal> Journal = new();
    public readonly Pooled<Mark> Marks = new();
    public readonly Pooled<Posting> Postings = new();
    public readonly Pooled<ConversionRate> Rates = new();
    public readonly Pooled<PositionRisk> Risk = new();
}
