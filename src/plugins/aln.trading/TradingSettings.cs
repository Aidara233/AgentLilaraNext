using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>
/// The numbers that decide how often this desk is allowed to look and to act.
///
/// <b>Why they are data and not constants.</b> These are the two knobs whose right value depends on the market, the plan
/// and how much the person running this wants to watch it: too tight a quote cache and a chatty round spends the day's
/// credits in an hour, too loose and the model decides on a price from twenty minutes ago. A constant means a redeploy
/// to change a number; a document means one verb.
/// </summary>
public sealed record TradeSettings(
    /// <summary>How long one quote is reused while the market is open. Free tier: 8 credits/min, one per symbol.</summary>
    int QuoteTtlOpenSeconds = 60,
    /// <summary>
    /// How long a quote is reused while the provider says the market is closed. Ten minutes, because a closed market
    /// does not change its last price: looking again sooner is the same number for another credit.
    /// </summary>
    int QuoteTtlClosedSeconds = 600,
    /// <summary>
    /// How long one symbol must rest between two trades. Per symbol, not global: getting out of one holding to buy
    /// another is one decision, not two trades that wait for each other.
    /// </summary>
    int TradeCooldownSeconds = 60,
    /// <summary>
    /// How many names <b>one look</b> may price. Not a limit on how many names may be listed: the provider meters
    /// credits per symbol (8 a minute on the free plan), so the ceiling is on what a single pull spends. A longer list
    /// is read in slices — each look picks up where the last one stopped.
    /// </summary>
    int MaxSymbolsPerPull = 8)
{
    public const int MinTtlSeconds = 10;
    public const int MaxTtlSeconds = 3600;
    public const int MaxCooldownSeconds = 3600;
    public const int MinPullBudget = 1;
    public const int MaxPullBudget = 60;

    public static TradeSettings Default { get; } = new();

    /// <summary>The per-look budget, clamped so a nonsense document cannot ask for zero or for the whole market.</summary>
    public int PullBudget => Math.Clamp(MaxSymbolsPerPull, MinPullBudget, MaxPullBudget);

    /// <summary>The cache lifetime for a quote, chosen by whether the market behind it is open.</summary>
    public TimeSpan TtlFor(bool? marketOpen) =>
        TimeSpan.FromSeconds(marketOpen == false
            ? Math.Clamp(QuoteTtlClosedSeconds, MinTtlSeconds, MaxTtlSeconds)
            : Math.Clamp(QuoteTtlOpenSeconds, MinTtlSeconds, MaxTtlSeconds));

    public TimeSpan Cooldown => TimeSpan.FromSeconds(Math.Clamp(TradeCooldownSeconds, 0, MaxCooldownSeconds));
}

/// <summary>
/// The settings document, plus the one copy the running objects read.
///
/// The holder exists because the market and the desk built themselves at package start and cannot be rebuilt when a
/// verb changes a number: they ask <see cref="Current"/> each time instead, so a <c>trading.config.set</c> takes effect
/// on the next call rather than on the next restart.
/// </summary>
public sealed class TradeSettingsHolder(TradeSettings initial)
{
    private volatile TradeSettings _current = initial;

    public TradeSettings Current => _current;

    public void Set(TradeSettings settings) => _current = settings;
}

/// <summary>The settings document: read at start, written by one operator verb.</summary>
public sealed class SettingsStore(IStateStore store)
{
    public const string Scope = "trading";
    public const string Key = "config";

    public async ValueTask<Result<TradeSettings>> ReadAsync(CancellationToken cancellationToken)
    {
        var read = await store.ReadAsync(Scope, Key, cancellationToken).ConfigureAwait(false);
        if (read.Error is not null) return Result<TradeSettings>.Failure(read.Error);
        // Never written is not a problem: the defaults are the answer, and saying so beats a package that refuses to
        // start because nobody had a reason to write a file yet.
        if (string.IsNullOrWhiteSpace(read.Value)) return Result<TradeSettings>.Success(TradeSettings.Default);
        try
        {
            var parsed = JsonSerializer.Deserialize<TradeSettings>(read.Value, TradingState.Json);
            return parsed is null
                ? Result<TradeSettings>.Failure(new(ErrorCode.Invalid, "模拟盘配置解析成了 null，改用默认值。"))
                : Result<TradeSettings>.Success(parsed);
        }
        catch (JsonException ex)
        {
            return Result<TradeSettings>.Failure(new(ErrorCode.Invalid,
                "模拟盘配置不是可读的 JSON：请人工检查 trading/config。", ex.Message));
        }
    }

    public async ValueTask<Result<TradeSettings>> WriteAsync(TradeSettings settings, CancellationToken cancellationToken)
    {
        var saved = await store.WriteAsync(Scope, Key, JsonSerializer.Serialize(settings, TradingState.Json),
            cancellationToken).ConfigureAwait(false);
        return saved.Ok ? Result<TradeSettings>.Success(settings) : Result<TradeSettings>.Failure(saved.Error!);
    }
}
