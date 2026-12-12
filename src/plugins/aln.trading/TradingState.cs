using System.Text.Json;

namespace Aln.Trading;

/// <summary>
/// One holding. <c>Quantity</c> is a decimal because the whitelist may hold something that is not sold in whole units —
/// 0.05 BTC is an order somebody would actually place — and because half a share of a $1000 stock is a way to buy it
/// with the cash you have.
/// </summary>
public sealed record TradingPosition(string Symbol, decimal Quantity, decimal AvgCostUsd, DateTimeOffset OpenedAt)
{
    /// <summary>What this lot cost, fees included. The reference every later "did I make money" is measured against.</summary>
    public decimal Cost => Quantity * AvgCostUsd;
}

/// <summary>
/// One line of the account's story: a trade, or a conversion in either direction.
///
/// It is kept even when it moves no cash — a conversion does — because the interesting question later is "how did the
/// balance get here", and a history that only recorded the buys would answer it wrongly.
/// </summary>
public sealed record TradingEntry(
    DateTimeOffset At,
    /// <summary><c>buy</c>, <c>sell</c>, <c>deposit</c>, <c>redeem</c>.</summary>
    string Kind,
    /// <summary>The symbol traded, or empty for a conversion.</summary>
    string Symbol,
    decimal Quantity,
    decimal PriceUsd,
    decimal CashUsd,
    string? Note = null);

/// <summary>
/// The paper account — a second wallet, deliberately not Lilara's purse.
///
/// <b>Why two documents.</b> Coins and dollars are different money with different rules: the purse is global, integer,
/// and only a person may print it; this account is decimal, belongs to the model's own decisions, and is the one place
/// where it can make value rather than spend it. Keeping them apart means a bug in the trading arithmetic cannot move
/// a coin, and the conversion is the only place the two ever meet.
/// </summary>
public sealed record TradingState(
    decimal CashUsd,
    IReadOnlyList<TradingPosition> Positions,
    IReadOnlyList<TradingEntry> Entries,
    int Revision = 0,
    long DepositedCoins = 0,
    long RedeemedCoins = 0,
    /// <summary>
    /// Every commission ever paid, in both directions. Accumulated rather than re-summed from the history, because the
    /// history is capped: a total recomputed from it would silently shrink when the oldest lines fall off.
    /// </summary>
    decimal CommissionUsd = 0m,
    /// <summary>
    /// When each symbol was last traded, for the per-symbol cooldown. A map rather than a single instant because
    /// getting out of one holding to buy another is one decision: a global cooldown would make "sell then buy"
    /// impossible for a minute, which is the one thing a person watching would call over-trading.
    /// </summary>
    IReadOnlyDictionary<string, DateTimeOffset>? LastTrades = null,
    /// <summary>
    /// Keys of the calls that already went through, newest last, capped. A model that repeats a tool call inside one
    /// turn (retry after a timeout, two rounds that raced) must not buy twice: the same pair the coin module uses —
    /// <c>session:toolCallId</c> — is the key, and a repeat is refused rather than replayed.
    /// </summary>
    IReadOnlyList<string>? RecentCalls = null)
{
    /// <summary>How many movements the history keeps. Same trade as the purse's bill: short, but never wrong.</summary>
    public const int EntryCapacity = 200;

    /// <summary>How many idempotency keys are remembered. Enough for a long turn, small enough to stay one document.</summary>
    public const int CallKeyCapacity = 64;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static TradingState Empty => new(0m, [], []);

    public TradingPosition? Position(string symbol) =>
        Positions.FirstOrDefault(position => string.Equals(position.Symbol, symbol, StringComparison.OrdinalIgnoreCase));

    /// <summary>When this symbol was last traded, if it ever was.</summary>
    public DateTimeOffset? LastTradeOf(string symbol) =>
        LastTrades?.TryGetValue(TradingUniverse.Normalise(symbol), out var at) == true ? at : null;

    /// <summary>Remembers a trade against the symbol's cooldown. The rest of the state is the caller's business.</summary>
    public TradingState Touched(string symbol, DateTimeOffset at) =>
        this with
        {
            LastTrades = new Dictionary<string, DateTimeOffset>(LastTrades ?? new Dictionary<string, DateTimeOffset>(),
                StringComparer.Ordinal)
            {
                [TradingUniverse.Normalise(symbol)] = at
            }
        };

    /// <summary>Cost of everything held, at the prices it was bought at.</summary>
    public decimal CostBasis => Positions.Sum(position => position.Cost);

    /// <summary>
    /// Replaces one holding, or removes it when the quantity reaches zero. A position that was sold out is dropped
    /// rather than kept at zero: a list of zero-quantity rows is how a status line starts reporting holdings nobody has.
    /// </summary>
    public TradingState WithPosition(string symbol, decimal quantity, decimal avgCostUsd, DateTimeOffset openedAt)
    {
        var others = Positions.Where(position => !string.Equals(position.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
        return this with
        {
            Positions = quantity <= 0m
                ? [.. others]
                : [.. others, new TradingPosition(symbol, quantity, avgCostUsd, openedAt)],
            Revision = Revision + 1
        };
    }

    /// <summary>Appends one line, dropping the oldest when the cap is reached.</summary>
    public TradingState Recording(TradingEntry entry)
    {
        var kept = Entries.Count >= EntryCapacity ? Entries.Skip(Entries.Count - EntryCapacity + 1) : Entries;
        return this with { Entries = [.. kept, entry] };
    }
}
