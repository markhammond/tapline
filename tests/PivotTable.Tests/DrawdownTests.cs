using Chalk.Client;
using Chalk.Incremental;
using Chalk.Sources.Poco;
using PivotTable.Sample;

/// <summary>
///     The house's drawdown, as the pivot page has it: its live view made with the provider's own options over the
///     provider's own tables (<see cref="Tables.Declare" />). ChalkQL refuses the view if a declaration it relies on goes —
///     a position's unique key, say — and the page then only hides its panel.
/// </summary>
internal static class DrawdownTests
{
    private static readonly DateTime Noon = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    public static void LiveView()
    {
        LiveViewAsync().GetAwaiter().GetResult();
    }

    private static async Task LiveViewAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await using var planner = await PlannerProcess.StartAsync(new PlannerProcessOptions(), ct);
        var source = Tables.Declare(new Pools(), out var tables);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "drawdown-test", Sources = [source], Planner = planner.CreatePlanner(), Clock = "now"
        }, ct);

        // The house: 1,000 US dollars of working capital, two units hedged at 100 on a venue (one, then another), and the
        // other side of a client's one unit, bought at 100.
        var own = Desk.Instruments.First(i => i.Venue == Pivot.House);
        var hedge = Desk.Instruments.First(i => i.Venue != Pivot.House);
        var usd = Desk.Ccys.First(c => c.CcyName == "USD");
        var capital = Guid.CreateVersion7();
        var opened = Noon.AddHours(-2);
        await engine.RefreshAsync(r => r.AdvanceClock(Noon.AddSeconds(70))
            .Replace(tables.Accounts, [new Account(1, "house-usd", Brokerage.HouseId, usd.CcyId, usd.CcyName, "{}", opened)])
            .Replace(tables.Postings, [new Posting(capital, 3, "{}", opened)])
            .Replace(tables.Journal, [new Journal(1, capital, 1, usd.CcyId, 1000, 1, 1000, opened)])
            .Replace(tables.Risk,
            [
                Position(1, Brokerage.HouseId, 2, hedge, Pivot.None, 1, opened.AddMinutes(1)),
                Position(2, Brokerage.HouseId, 2, hedge, Pivot.None, 2, opened.AddMinutes(2)),
                Position(3, 7, 3, own, "API", 1, opened.AddMinutes(3))
            ])
            .Replace(tables.Marks, [.. Marks(5, 110), .. Marks(35, 105)])
            .Replace(tables.Rates, [.. Rates(5), .. Rates(35)]), ct);

        await using var kept = await engine.MaterializeAsync(Drawdown.LiveSql, Drawdown.Options(ViewMaintenance.Incremental, -5), ct);
        await using var twin = await engine.MaterializeAsync(Drawdown.LiveSql, Drawdown.Options(ViewMaintenance.Recompute, -5), ct);
        Check(kept.Maintenance == ViewMaintenance.Incremental, $"kept incrementally: {kept.Maintenance}");

        // 12:00:30: the hedge up 2 × 10, the client's side down 4. 12:01:00: the hedge up 2 × 5 — 10 below the high, past
        // the trigger.
        await Expect("breached", 1006, 1016, -10, breached: true);

        // 12:01:30: the hedge up 2 × 11 — a new high; the breach stays, an episode.
        await engine.RefreshAsync(r => r.AdvanceClock(Noon.AddSeconds(100)).Append(tables.Marks, Marks(65, 111)).Append(tables.Rates, Rates(65)), ct);
        await Expect("clear", 1018, 1018, 0, breached: false);
        return;

        async Task Expect(string when, long equity, long peak, long drawdown, bool breached)
        {
            foreach (var view in new[] { kept, twin })
            {
                await view.UpdateAsync(ct);
                var rows = new Rows();
                var cursor = ViewCursor.Start;
                while (view.Drain(ref cursor, rows, 1 << 10) == DrainOutcome.Partial)
                {
                }

                var name = $"{when}, {view.Maintenance}";
                Check(rows.Held.Count == 2, $"{name}: {rows.Held.Count} rows, not now's and an episode's");
                var now = rows.Held.Single(r => r.Key.Kind == 0).Value;
                Check((now.Equity, now.Capital, now.Peak, now.Drawdown, now.Breached == 1) == (equity * 100, 100_000, peak * 100, drawdown * 100, breached),
                    $"{name}: equity {now.Equity}, capital {now.Capital}, high {now.Peak}, drawdown {now.Drawdown} cents, breached {now.Breached}");
                var episode = rows.Held.Single(r => r.Key.Kind == 1).Value;
                Check((episode.Started, episode.Drawdown) == (Noon.AddSeconds(60).Ticks, -1000),
                    $"{name}: the episode from {new DateTime(episode.Started):T}, its worst {episode.Drawdown} cents");
            }

            Check(kept.Checksum == twin.Checksum, $"{when}: the view kept differs from the one recomputed");
        }

        Mark[] Marks(int seconds, double price)
        {
            return [.. new[] { new Mark(Noon.AddSeconds(seconds), own.InstrumentId, 104), new Mark(Noon.AddSeconds(seconds), hedge.InstrumentId, price) }.OrderBy(m => m.InstrumentId)];
        }

        ConversionRate[] Rates(int seconds)
        {
            return [.. new[] { own.Quote, hedge.Quote }.Distinct().Order(StringComparer.Ordinal).Select(s => new ConversionRate(Noon.AddSeconds(seconds), s, 1))];
        }
    }

    private static PositionRisk Position(long id, long cpty, long account, Instrument instrument, string channel, decimal amount, DateTime at)
    {
        return new PositionRisk(id, cpty, account, instrument.InstrumentId, channel, id, Guid.CreateVersion7(), amount, 100, 100, at, 0, 0, 0, 1);
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    /// <summary>The view's rows, as a drain leaves them.</summary>
    private sealed class Rows : IViewSink<Drawdown.LiveKey, Drawdown.LiveRow>
    {
        public readonly Dictionary<Drawdown.LiveKey, Drawdown.LiveRow> Held = [];

        public void Reset()
        {
            Held.Clear();
        }

        public void Upsert(in Drawdown.LiveKey key, in Drawdown.LiveRow row)
        {
            Held[key] = row;
        }

        public void Delete(in Drawdown.LiveKey key)
        {
            Held.Remove(key);
        }

        public void Commit(long version, uint checksum)
        {
        }
    }
}
