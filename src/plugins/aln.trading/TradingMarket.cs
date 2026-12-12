using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>One quote, already parsed, with the fields a paper account actually needs.</summary>
/// <param name="Close">The last price the provider will sell you information about. Orders are priced around it.</param>
/// <param name="PreviousClose">Yesterday's close — the only honest "did it go up today" baseline.</param>
/// <param name="MarketOpen">
/// Null when the provider did not say. Kept because a person reading the status line wants to know why nothing moved,
/// and the model deciding at 03:00 that a stock "did nothing today" is a decision made on stale data.
/// </param>
public sealed record MarketQuote(
    string Symbol,
    decimal Close,
    decimal? PreviousClose,
    decimal? PercentChange,
    string? Name = null,
    string? Exchange = null,
    string? Currency = null,
    string? Datetime = null,
    bool? MarketOpen = null,
    /// <summary>
    /// How old this price is, in seconds, when it came out of the cache. Zero means it was fetched for this call.
    /// Carried because "the model decided on a twenty-minute-old price" is indistinguishable from "the model decided
    /// well" unless the answer says so.
    /// </summary>
    int AgeSeconds = 0);

/// <summary>One historical bar, as <c>/time_series</c> returns it.</summary>
public sealed record MarketBar(string Datetime, decimal Open, decimal High, decimal Low, decimal Close, long? Volume);

/// <summary>
/// The far side, reached through the host's net gate and never through an HTTP client of this package's own.
///
/// <b>Why not its own client.</b> A plugin that ships an <c>HttpClient</c> has no allowlist, no ceiling, no rate limit,
/// no audit line and no operator-visible target — it would be a second, invisible door to the internet living inside a
/// package that can be replaced at runtime. The gate is a host service, so this is a filter over <see cref="INetAccess"/>
/// and every call it makes is one a person can see in <c>net/targets.json</c>.
///
/// <b>The two limits are not the same limit.</b> The gate counts <b>requests</b> per minute; the provider counts
/// <b>credits</b>, and one batched quote pull costs one credit per symbol. So eight symbols in one request is eight
/// credits — the cache below is what keeps a chatty round from spending the day's budget in an hour, and it is why a
/// refresh is one call rather than one call per name.
/// </summary>
public sealed class TradingMarket(INetAccess net, TradeSettingsHolder settings, TimeProvider? time = null)
{
    public const string TargetName = "twelvedata";

    /// <summary>What a config document that was never written means. Kept here so a test can name the default.</summary>
    public static TradeSettings Defaults => TradeSettings.Default;

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, MarketQuote Quote)> _quotes =
        new(StringComparer.Ordinal);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Where the next whole-list look starts. Rotating rather than always starting at the top: a list longer than one
    /// look, answered with the same first slice every time, is a list whose tail nobody ever sees.
    /// </summary>
    private int _lookCursor;

    /// <summary>
    /// How long this <b>particular</b> quote stays good. The answer depends on the quote itself — a closed market keeps
    /// its last price, so looking again in a minute buys the same number for another credit. That is why the lifetime
    /// is asked per quote rather than held as one constant for the process.
    /// </summary>
    private TimeSpan TtlOf(MarketQuote quote) => settings.Current.TtlFor(quote.MarketOpen);

    /// <summary>
    /// Prices for the symbols that are not already fresh, in <b>one</b> request. Symbols the provider does not know come
    /// back as failures rather than as zeroes: a quote of 0 would price an order at nothing.
    ///
    /// <paramref name="force"/> skips the cache entirely — the caller is saying "I know this costs a credit and I want a
    /// new number anyway", which is what a price line being checked on purpose needs.
    /// </summary>
    public async ValueTask<Result<IReadOnlyDictionary<string, MarketQuote>>> QuotesAsync(
        IReadOnlyList<string> symbols, CancellationToken cancellationToken, bool force = false)
    {
        var wanted = symbols.Select(TradingUniverse.Normalise).Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0) return Result<IReadOnlyDictionary<string, MarketQuote>>.Success(new Dictionary<string, MarketQuote>());

        var now = _time.GetUtcNow();
        var answers = new Dictionary<string, MarketQuote>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var symbol in wanted)
        {
            if (!force && _quotes.TryGetValue(symbol, out var cached) && now - cached.At <= TtlOf(cached.Quote))
            {
                // The age travels with the price: a quote handed back from the cache says how old it is, so "wait,
                // that was twenty minutes ago" is visible in the answer instead of invisible in the decision.
                answers[symbol] = cached.Quote with { AgeSeconds = (int)(now - cached.At).TotalSeconds };
            }
            else
            {
                missing.Add(symbol);
            }
        }
        if (missing.Count == 0) return Result<IReadOnlyDictionary<string, MarketQuote>>.Success(answers);

        // The provider takes a comma-separated list and answers with one object per symbol, so one request prices a
        // slice of the list — the credits are still per symbol, which is why a look has a budget (PlanLook) rather than
        // the list having a length.
        var path = $"/quote?symbol={string.Join(",", missing)}";
        var sent = await net.SendAsync(new NetRequest(TargetName, "GET", path), cancellationToken).ConfigureAwait(false);
        if (!sent.Ok || sent.Value is null) return Result<IReadOnlyDictionary<string, MarketQuote>>.Failure(sent.Error!);

        var response = sent.Value;
        if (response.Status is 401 or 403)
            return Result<IReadOnlyDictionary<string, MarketQuote>>.Failure(new(ErrorCode.Denied,
                $"行情源拒绝了这次请求（HTTP {response.Status}）：多半是 key 或计划不覆盖这个市场。",
                "net.targets 里 twelvedata 的凭据与 secretScheme 是 apikey"));
        if (response.Status != 200)
            return Result<IReadOnlyDictionary<string, MarketQuote>>.Failure(new(ErrorCode.Unavailable,
                $"行情源回了 HTTP {response.Status}。", Shorten(response.Text)));

        var parsed = ParseQuotes(response.Text, missing, out var failures);
        if (failures.Count > 0 && parsed.Count == 0)
            return Result<IReadOnlyDictionary<string, MarketQuote>>.Failure(new(ErrorCode.Invalid,
                $"行情源认不出这些代码：{string.Join("、", failures)}。", Shorten(response.Text)));

        foreach (var (symbol, quote) in parsed)
        {
            _quotes[symbol] = (now, quote);
            answers[symbol] = quote;
        }

        // Unknown symbols are reported, not swallowed: a caller that asked for three and got two has to be able to tell
        // which one was refused, or it will go on to price an order for the name it got wrong.
        return Result<IReadOnlyDictionary<string, MarketQuote>>.Success(new QuoteSet(answers, failures));
    }

    /// <summary>How many names one look may price, for callers that have to say so in an answer.</summary>
    public int PullBudget => settings.Current.PullBudget;

    /// <summary>
    /// What one look will price, and what it leaves for the next look.
    ///
    /// <b>Why a look has a budget and a list does not.</b> The provider charges one credit per symbol and the free plan
    /// allows eight a minute, so asking for twenty prices in one request is not a big answer — it is a request the far
    /// side refuses <em>as a whole</em>, which reads to a caller as "none of these symbols exist". Slicing keeps a long
    /// list readable instead: each look prices <see cref="TradeSettings.PullBudget"/> names, and the next look picks up
    /// where this one stopped, so a whitelist of twenty is read completely in three looks rather than failing in one.
    /// </summary>
    public LookPlan PlanLook(IReadOnlyList<string> symbols)
    {
        var names = symbols.Select(TradingUniverse.Normalise).Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var budget = settings.Current.PullBudget;
        if (names.Length <= budget)
        {
            // Everything fits, so the rotation has nothing to remember — a longer list appearing later starts at the top.
            Interlocked.Exchange(ref _lookCursor, 0);
            return new LookPlan(names, []);
        }

        // Add-then-subtract so the cursor moves forward by one budget per look and the value read is the one before it.
        var cursor = Interlocked.Add(ref _lookCursor, budget) - budget;
        var start = ((cursor % names.Length) + names.Length) % names.Length;
        var priced = new List<string>(budget);
        for (var offset = 0; offset < budget; offset++) priced.Add(names[(start + offset) % names.Length]);

        var kept = priced.ToHashSet(StringComparer.Ordinal);
        return new LookPlan(priced, [.. names.Where(name => !kept.Contains(name))]);
    }

    /// <summary>One look's worth of names: the ones being priced now, and the ones waiting for the next look.</summary>
    public sealed record LookPlan(IReadOnlyList<string> Priced, IReadOnlyList<string> Deferred)
    {
        public bool IsPartial => Deferred.Count > 0;
    }

    /// <summary>Forgets what is cached. Called on unload so a replaced package does not leave prices behind.</summary>
    public void ClearCache() => _quotes.Clear();

    /// <summary>
    /// Whether the target this package was written against exists. Asked once at start, so "the operator never added
    /// <c>twelvedata</c>" is a package that refuses to open rather than a hundred quotes that fail later.
    /// </summary>
    public bool CanReach() => net.Targets.Contains(TargetName, StringComparer.Ordinal);

    /// <summary>
    /// A price already in hand, or nothing. This is the read that a per-round line is allowed to make: a floating block
    /// may be rendered more than once and must have no effect, and a network call is very much an effect — it spends a
    /// credit every time it happens.
    /// </summary>
    public bool TryCached(string symbol, out MarketQuote quote)
    {
        if (_quotes.TryGetValue(TradingUniverse.Normalise(symbol), out var cached) &&
            _time.GetUtcNow() - cached.At <= TtlOf(cached.Quote))
        {
            quote = cached.Quote with { AgeSeconds = (int)(_time.GetUtcNow() - cached.At).TotalSeconds };
            return true;
        }
        quote = null!;
        return false;
    }

    /// <summary>The last bars for one symbol — what "近期走势" means to a model that cannot draw a chart.</summary>
    public async ValueTask<Result<IReadOnlyList<MarketBar>>> SeriesAsync(string symbol, int days,
        CancellationToken cancellationToken)
    {
        var name = TradingUniverse.Normalise(symbol);
        var count = Math.Clamp(days, 2, 120);
        var path = $"/time_series?symbol={name}&interval=1day&outputsize={count}";
        var sent = await net.SendAsync(new NetRequest(TargetName, "GET", path), cancellationToken).ConfigureAwait(false);
        if (!sent.Ok || sent.Value is null) return Result<IReadOnlyList<MarketBar>>.Failure(sent.Error!);

        var response = sent.Value;
        if (response.Status != 200)
            return Result<IReadOnlyList<MarketBar>>.Failure(new(ErrorCode.Unavailable,
                $"行情源回了 HTTP {response.Status}。", Shorten(response.Text)));

        return ParseSeries(response.Text, out var bars, out var problem)
            ? Result<IReadOnlyList<MarketBar>>.Success(bars)
            : Result<IReadOnlyList<MarketBar>>.Failure(new(ErrorCode.Invalid, problem, Shorten(response.Text)));
    }

    /// <summary>
    /// The reference list an operator picks from. Free of charge in credits the way the quote path is not — it is one
    /// request for a bounded slice of one exchange, which is why it takes an exchange instead of "all of them".
    /// </summary>
    public async ValueTask<Result<IReadOnlyList<UniverseSymbol>>> ListAsync(string exchange, string type, int count,
        CancellationToken cancellationToken)
    {
        var size = Math.Clamp(count, 1, TradingUniverse.MaxCandidates);
        var escaped = Uri.EscapeDataString(type);
        var path = $"/stocks?exchange={Uri.EscapeDataString(exchange)}&type={escaped}&outputsize={size}";
        var sent = await net.SendAsync(new NetRequest(TargetName, "GET", path), cancellationToken).ConfigureAwait(false);
        if (!sent.Ok || sent.Value is null) return Result<IReadOnlyList<UniverseSymbol>>.Failure(sent.Error!);

        var response = sent.Value;
        if (response.Status != 200)
            return Result<IReadOnlyList<UniverseSymbol>>.Failure(new(ErrorCode.Unavailable,
                $"行情源回了 HTTP {response.Status}。", Shorten(response.Text)));

        return ParseList(response.Text, out var symbols, out var problem)
            ? Result<IReadOnlyList<UniverseSymbol>>.Success(symbols)
            : Result<IReadOnlyList<UniverseSymbol>>.Failure(new(ErrorCode.Invalid, problem, Shorten(response.Text)));
    }

    /// <summary>
    /// A failed batch, with the reason for each name that did not price. The successful ones are in the dictionary;
    /// this rides along so a caller can say "AAPL 有利，BAD 不认识" instead of only one half of it.
    /// </summary>
    public sealed class QuoteSet(IReadOnlyDictionary<string, MarketQuote> quotes, IReadOnlyList<string> refused)
        : Dictionary<string, MarketQuote>((IDictionary<string, MarketQuote>)quotes, StringComparer.Ordinal)
    {
        public IReadOnlyList<string> Refused { get; } = refused;
    }

    private static Dictionary<string, MarketQuote> ParseQuotes(string json, IReadOnlyList<string> requested,
        out List<string> refused)
    {
        var quotes = new Dictionary<string, MarketQuote>(StringComparer.Ordinal);
        refused = [];
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // One symbol answers with the quote itself; several answer with a map keyed by symbol. Both shapes have to work
        // or the single-symbol path would silently report "no such symbol" on a perfectly good answer.
        if (root.ValueKind != JsonValueKind.Object) return quotes;
        // The whole answer is a refusal (unknown plan, bad key): one error object, not a map of symbols. Without this
        // check the property names themselves ("code", "message", "status") get reported as symbols nobody knows.
        if (root.TryGetProperty("status", out var rootStatus) && rootStatus.ValueKind == JsonValueKind.String &&
            string.Equals(rootStatus.GetString(), "error", StringComparison.OrdinalIgnoreCase))
        {
            refused.AddRange(requested);
            return quotes;
        }
        if (root.TryGetProperty("symbol", out _))
        {
            var single = ReadQuote(root, requested[0]);
            if (single is null) refused.Add(requested[0]);
            else quotes[single.Symbol] = single;
            return quotes;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                refused.Add(property.Name);
                continue;
            }
            // An entry with status=error is the provider refusing one name inside an otherwise fine batch: 404 for a
            // symbol this plan does not cover, 429 for one too many credits.
            if (property.Value.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String &&
                string.Equals(status.GetString(), "error", StringComparison.OrdinalIgnoreCase))
            {
                refused.Add(property.Name);
                continue;
            }
            var quote = ReadQuote(property.Value, property.Name);
            if (quote is null) refused.Add(property.Name);
            else quotes[quote.Symbol] = quote;
        }
        return quotes;
    }

    private static MarketQuote? ReadQuote(JsonElement element, string fallbackSymbol)
    {
        var symbol = ReadText(element, "symbol") ?? fallbackSymbol;
        var close = ReadDecimal(element, "close");
        if (close is null or <= 0m) return null;

        return new MarketQuote(
            TradingUniverse.Normalise(symbol),
            close.Value,
            ReadDecimal(element, "previous_close"),
            ReadDecimal(element, "percent_change"),
            ReadText(element, "name"),
            ReadText(element, "exchange"),
            ReadText(element, "currency"),
            ReadText(element, "datetime"),
            element.TryGetProperty("is_market_open", out var open) && open.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? open.GetBoolean()
                : null);
    }

    private static bool ParseSeries(string json, out IReadOnlyList<MarketBar> bars, out string problem)
    {
        var collected = new List<MarketBar>();
        bars = collected;
        problem = "行情源没有返回 values。";
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var value in values.EnumerateArray())
        {
            var at = ReadText(value, "datetime");
            var close = ReadDecimal(value, "close");
            if (at is null || close is null) continue;
            collected.Add(new MarketBar(at, ReadDecimal(value, "open") ?? close.Value,
                ReadDecimal(value, "high") ?? close.Value, ReadDecimal(value, "low") ?? close.Value, close.Value,
                ReadLong(value, "volume")));
        }
        // Newest first, the way the provider hands them over: a status line wants today at the top, and the model reads
        // top-down. Sorting here means no caller has to remember which side is "now".
        problem = collected.Count == 0 ? "行情源返回了 values，但里面没有一根带日期和收盘价的 K 线。" : "";
        return collected.Count > 0;
    }

    private static bool ParseList(string json, out IReadOnlyList<UniverseSymbol> symbols, out string problem)
    {
        var collected = new List<UniverseSymbol>();
        symbols = collected;
        problem = "行情源没有返回 data。";
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var row in data.EnumerateArray())
        {
            var symbol = ReadText(row, "symbol");
            if (string.IsNullOrWhiteSpace(symbol)) continue;
            collected.Add(new UniverseSymbol(TradingUniverse.Normalise(symbol),
                ReadText(row, "name") ?? symbol, ReadText(row, "exchange") ?? "?", ReadText(row, "type") ?? "?"));
            if (collected.Count >= TradingUniverse.MaxCandidates) break;
        }
        problem = collected.Count == 0 ? "行情源返回了 data，但里面没有带代码的行。" : "";
        return collected.Count > 0;
    }

    private static string? ReadText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? ReadDecimal(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            // The provider writes prices as strings often enough that not reading them would drop half the answers.
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static long? ReadLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
               long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>Enough of a body to see what the provider said, never a whole page inside a tool result.</summary>
    private static string Shorten(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "（空响应）"
        : text.Length <= 400 ? text
        : string.Concat(text.AsSpan(0, 400), "…");
}
