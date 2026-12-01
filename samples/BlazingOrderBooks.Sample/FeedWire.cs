using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BlazingOrderBooks.Sample;

/// <summary>
///     The exchange's wire: fixed little-endian layouts (SBE-like), each message a 16-byte header — template, length,
///     the exchange's sequence number — then its block, lengths multiples of 8. Read in place: a message's bytes are seen
///     as these structs (<see cref="Read{T}" />, <see cref="Levels" />), copying nothing, each read checked against the
///     message's length. Two feeds share the wire, told apart by template: trades, printed as they happen, and depth,
///     conflated per interval — and, from a venue that publishes one (Binance's <c>bookTicker</c>), its best bid and
///     offer as they change.
/// </summary>
internal static class Wire
{
    public const ushort Pad = 0, TradeTemplate = 1, DepthTemplate = 2, SnapshotTemplate = 3, TopTemplate = 4;
    public const int HeaderSize = 16, TradeSize = 56, TopSize = 56, DepthSize = 48, DepthLevelSize = 24;

    /// <summary>
    ///     The message's first <typeparamref name="T" />, in place (no copy): a <see cref="Header" />, or the whole of a
    ///     fixed-size message. A message shorter than <typeparamref name="T" /> throws.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref readonly T Read<T>(ReadOnlySpan<byte> message) where T : unmanaged
    {
        return ref MemoryMarshal.AsRef<T>(message);
    }

    /// <summary>
    ///     The levels after a depth update's or snapshot's block, in place: <see cref="Depth.Count" /> of them. A message
    ///     too short to hold them throws.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<DepthLevel> Levels(ReadOnlySpan<byte> message, in Depth depth)
    {
        return MemoryMarshal.Cast<byte, DepthLevel>(message.Slice(DepthSize, depth.Count * DepthLevelSize));
    }

    /// <summary>A message's first 16 bytes. A pad (skipping to the ring's start) is its first 8: template and length.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = HeaderSize)]
    public struct Header
    {
        public ushort Template;
        public ushort Length; // the whole message, header included
        public uint Reserved;
        public long Seq; // the exchange's event sequence: a trade's own; a depth update's last
    }

    /// <summary>A fill, printed at once: template 1, 56 bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = TradeSize)]
    public struct Trade
    {
        public Header Header;
        public long TradeId;
        public long Price; // ticks
        public long Size;
        public long Timestamp; // the exchange's clock, ns
        public byte Aggressor; // Level.Bid: a buyer took asks; Level.Ask: a seller hit bids
        private byte _p1, _p2, _p3, _p4, _p5, _p6, _p7;
    }

    /// <summary>
    ///     The venue's best bid and offer, as they changed: template 4, 56 bytes. Nothing is better than either; each is
    ///     at its size. Faster than depth, so it accelerates the book as prints do, and more exactly: it states the top.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = TopSize)]
    public struct Top
    {
        public Header Header;
        public long BidPrice, BidSize, AskPrice, AskSize;
        public long Timestamp; // the venue's clock, ns
    }

    /// <summary>
    ///     A depth update: template 2, 48 bytes then <see cref="Count" /> levels (<see cref="DepthLevel" />) — the levels
    ///     that changed since the last update, each with its size as it stands now (0: gone). The events it reflects are
    ///     <see cref="FirstSeq" /> through the header's seq; the last trade or top-of-book update among them,
    ///     <see cref="LastTradeSeq" />. A
    ///     snapshot (template 3, the recovery channel) has the same layout: every level, as of the header's seq.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = DepthSize)]
    public struct Depth
    {
        public Header Header;
        public long FirstSeq;
        public long LastTradeSeq;
        public long Timestamp;
        public ushort Count;
        private ushort _p1;
        private uint _p2;
    }

    /// <summary>A level in a depth update or a snapshot: 24 bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = DepthLevelSize)]
    public struct DepthLevel
    {
        public byte Side;
        private byte _p1, _p2, _p3, _p4, _p5, _p6, _p7;
        public long Price;
        public long Size;
    }
}

/// <summary>
///     The wire's dispatch: a message read in place and handed to the book builder by its template, typed — so the
///     builder deals in messages, never in bytes, and a source that has its messages typed already (a venue normalized
///     from JSON) calls the builder's entry points itself.
/// </summary>
internal static class WireDispatch
{
    /// <summary>
    ///     Handles <paramref name="message" /> (one of the wire's, read in place) as of <paramref name="nowNs" />: the
    ///     builder's books updated, their changes in its change sets.
    /// </summary>
    public static BookBuilder.Outcome Handle(this BookBuilder builder, ReadOnlySpan<byte> message, long nowNs)
    {
        ref readonly var header = ref Wire.Read<Wire.Header>(message);
        switch (header.Template)
        {
            case Wire.TradeTemplate:
                return builder.OnTrade(in Wire.Read<Wire.Trade>(message), nowNs);
            case Wire.TopTemplate:
                return builder.OnTop(in Wire.Read<Wire.Top>(message), nowNs);
            case Wire.DepthTemplate:
            {
                ref readonly var depth = ref Wire.Read<Wire.Depth>(message);
                return builder.OnDepth(in depth, Wire.Levels(message, depth), nowNs);
            }
            default:
            {
                ref readonly var snapshot = ref Wire.Read<Wire.Depth>(message);
                return builder.OnSnapshot(in snapshot, Wire.Levels(message, snapshot));
            }
        }
    }
}
