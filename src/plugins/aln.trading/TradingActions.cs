using System.Globalization;
using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>
/// The verbs, split along the line the whole plugin is built on: <b>looking is open to an agent, deciding what may be
/// traded is not.</b>
///
/// <b>Why the model has no verb here.</b> It has tools for everything that moves money, and the tools check the
/// whitelist on every order; a verb that could add a symbol would be a second door into the same decision, opened at a
/// depth the model already has. So <c>trading.universe.*</c> is the operator's, and the model's only way to widen what
/// it may buy is to ask the person who owns the list.
///
/// <b>Why the read verbs exist at all.</b> The account is meant to be watched: a person who cannot see the cash, the
/// holding and the fees has no way to say "you are over-trading" from anything but the chat text. Reading is free and
/// does not write.
/// </summary>
public static class TradingActions
{
    public const string ReadCapability = "trading.read";
    public const string ManageCapability = "trading.manage";

    /// <summary>Icon-ish names, one per verb, so an audit line reads like the thing it did.</summary>
    public const string AccountVerb = "trading.account";
    public const string BillVerb = "trading.bill";
    public const string UniverseListVerb = "trading.universe.list";
    public const string UniverseSearchVerb = "trading.universe.search";
    public const string UniverseRefreshVerb = "trading.universe.refresh";
    public const string UniverseAddVerb = "trading.universe.add";
    public const string UniverseRemoveVerb = "trading.universe.remove";

    /// <summary>
    /// The script-facing read. It exists because "read one price" has to be reachable without a Session: a price line
    /// checked by a scheduled script, or a script that wants to decide before it wakes anybody, has no tool list and no
    /// round — it has verbs. Reading is agent-level and costs whatever the cache says it costs.
    /// </summary>
    public const string QuoteVerb = "trading.quote";
    public const string AlertsArmVerb = "trading.alerts.arm";
    public const string AlertsListVerb = "trading.alerts.list";
    public const string AlertsClearVerb = "trading.alerts.clear";
    /// <summary>What a script calls on its own cadence: compare every armed line once and wake whoever armed them.</summary>
    public const string AlertsCheckVerb = "trading.alerts.check";
    public const string ConfigGetVerb = "trading.config.get";
    public const string ConfigSetVerb = "trading.config.set";

    public static Result Register(IControlPlane plane, TradingDesk desk, TradingLedger ledger, UniverseStore universe,
        TradingMarket market, AlertStore alerts, AlertWatcher watcher, TradeSettingsHolder settings,
        SettingsStore settingsStore)
    {
        var account = plane.Register(new ActionDescriptor(AccountVerb,
            "看模拟盘账户：现金、持仓成本与现价、净值、累计手续费。只读。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent),
            async (_, cancellationToken) =>
            {
                var status = await desk.StatusAsync(live: true, cancellationToken).ConfigureAwait(false);
                if (!status.Ok || status.Value is null) return Result<JsonElement>.Failure(status.Error!);
                var view = status.Value;
                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("cashUsd", Math.Round(view.CashUsd, 2));
                    writer.WriteNumber("marketValueUsd", Math.Round(view.MarketValueUsd, 2));
                    writer.WriteNumber("equityUsd", Math.Round(view.EquityUsd, 2));
                    writer.WriteNumber("costBasisUsd", Math.Round(view.CostBasisUsd, 2));
                    writer.WriteNumber("commissionUsd", Math.Round(view.CommissionUsd, 2));
                    writer.WriteNumber("netDepositedUsd", Math.Round(view.NetDepositedUsd, 2));
                    writer.WriteNumber("profitUsd", Math.Round(view.ProfitUsd, 2));
                    writer.WriteNumber("profitPercent", Math.Round(view.ProfitPercent, 2));
                    writer.WriteNumber("depositedCoins", view.DepositedCoins);
                    writer.WriteNumber("redeemedCoins", view.RedeemedCoins);
                    writer.WriteStartArray("holdings");
                    foreach (var holding in view.Holdings)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("symbol", holding.Symbol);
                        writer.WriteNumber("quantity", holding.Quantity);
                        writer.WriteNumber("avgCostUsd", Math.Round(holding.AvgCostUsd, 4));
                        writer.WriteNumber("lastUsd", Math.Round(holding.LastUsd, 4));
                        writer.WriteNumber("valueUsd", Math.Round(holding.ValueUsd, 2));
                        writer.WriteNumber("profitUsd", Math.Round(holding.ProfitUsd, 2));
                        writer.WriteNumber("profitPercent", Math.Round(holding.ProfitPercent, 2));
                        writer.WriteBoolean("priced", holding.Priced);
                        if (holding.Quote.Datetime is { } at) writer.WriteString("quoteDatetime", at);
                        if (holding.Quote.MarketOpen is { } open) writer.WriteBoolean("marketOpen", open);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }));
            });
        if (!account.Ok) return account;

        var bill = plane.Register(new ActionDescriptor(BillVerb,
            "模拟盘流水：买卖与硬币兑换，最近的在前。只读。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent,ParamsJson: 
            """{"type":"object","properties":{"limit":{"type":"integer","description":"1..200，默认 20。"}},"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var read = await ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!read.Ok || read.Value is null) return Result<JsonElement>.Failure(read.Error!);
                var limit = arguments.ValueKind == JsonValueKind.Object &&
                            arguments.TryGetProperty("limit", out var given) && given.TryGetInt32(out var count)
                    ? Math.Clamp(count, 1, 200)
                    : 20;
                var entries = read.Value.Entries.Reverse().Take(limit).ToArray();
                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("count", entries.Length);
                    writer.WriteStartArray("entries");
                    foreach (var entry in entries)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("at", entry.At);
                        writer.WriteString("kind", entry.Kind);
                        if (entry.Symbol.Length > 0) writer.WriteString("symbol", entry.Symbol);
                        writer.WriteNumber("quantity", entry.Quantity);
                        writer.WriteNumber("priceUsd", Math.Round(entry.PriceUsd, 4));
                        writer.WriteNumber("cashUsd", Math.Round(entry.CashUsd, 2));
                        if (entry.Note is { Length: > 0 } note) writer.WriteString("note", note);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }));
            });
        if (!bill.Ok) return bill;

        var list = plane.Register(new ActionDescriptor(UniverseListVerb,
            "看股票池：可交易的白名单，以及已拉取的候选条数与时间。只读。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent),
            async (_, cancellationToken) =>
            {
                var read = await universe.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!read.Ok || read.Value is null) return Result<JsonElement>.Failure(read.Error!);
                var pool = read.Value;
                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("whitelistCount", pool.Whitelist.Count);
                    // One pull prices at most this many names (the provider meters credits per symbol). Saying it here
                    // is how a person with a long list learns that a long list is fine and a long *look* is not.
                    writer.WriteNumber("maxSymbolsPerPull", settings.Current.MaxSymbolsPerPull);
                    writer.WriteStartArray("whitelist");
                    foreach (var symbol in pool.Whitelist) writer.WriteStringValue(symbol);
                    writer.WriteEndArray();
                    writer.WriteNumber("candidates", pool.Candidates.Count);
                    if (pool.RefreshedAt is { } at) writer.WriteString("refreshedAt", at);
                }));
            });
        if (!list.Ok) return list;

        var search = plane.Register(new ActionDescriptor(UniverseSearchVerb,
            "在已拉取的候选里搜代码或名字（不联网、不花钱）。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent,ParamsJson: 
            """{"type":"object","properties":{"query":{"type":"string","description":"代码或名字的一部分。"},"limit":{"type":"integer","description":"1..50，默认 20。"}},"required":["query"],"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var query = JsonText(arguments, "query");
                if (string.IsNullOrWhiteSpace(query))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "需要一个 query。"));
                var read = await universe.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!read.Ok || read.Value is null) return Result<JsonElement>.Failure(read.Error!);

                var limit = arguments.TryGetProperty("limit", out var given) && given.TryGetInt32(out var count)
                    ? Math.Clamp(count, 1, 50)
                    : 20;
                var matches = read.Value.Candidates
                    .Where(candidate => candidate.Symbol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                        candidate.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Take(limit).ToArray();

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("count", matches.Length);
                    writer.WriteNumber("candidates", read.Value.Candidates.Count);
                    writer.WriteStartArray("matches");
                    foreach (var match in matches)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("symbol", match.Symbol);
                        writer.WriteString("name", match.Name);
                        writer.WriteString("exchange", match.Exchange);
                        writer.WriteString("type", match.Type);
                        writer.WriteBoolean("whitelisted", read.Value.Allows(match.Symbol));
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }));
            });
        if (!search.Ok) return search;

        var refresh = plane.Register(new ActionDescriptor(UniverseRefreshVerb,
            "从行情源拉一批候选（一个交易所的一段），供 search 挑。要 Operator：它决定这个账户能看见什么。",
            ManageCapability, Mutating: true, MinLevel: AccessLevel.Operator,ParamsJson: 
            """{"type":"object","properties":{"exchange":{"type":"string","description":"比如 NASDAQ、NYSE。省略 = NASDAQ。"},"type":{"type":"string","description":"默认 Common Stock；ETF 用 ETF。"},"count":{"type":"integer","description":"1..400，默认 200。"}},"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var exchange = JsonText(arguments, "exchange") ?? "NASDAQ";
                var type = JsonText(arguments, "type") ?? "Common Stock";
                var count = arguments.TryGetProperty("count", out var given) && given.TryGetInt32(out var size) ? size : 200;

                var pulled = await market.ListAsync(exchange, type, count, cancellationToken).ConfigureAwait(false);
                if (!pulled.Ok || pulled.Value is null) return Result<JsonElement>.Failure(pulled.Error!);

                var symbols = pulled.Value;
                var written = await universe.MutateAsync(pool => Result<TradingUniverse>.Success(
                    pool with { Candidates = symbols, RefreshedAt = DateTimeOffset.UtcNow }), cancellationToken)
                    .ConfigureAwait(false);
                if (!written.Ok) return Result<JsonElement>.Failure(written.Error!);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("candidates", symbols.Count);
                    writer.WriteString("exchange", exchange);
                    writer.WriteString("type", type);
                    writer.WriteNumber("whitelist", written.Value!.Whitelist.Count);
                }));
            });
        if (!refresh.Ok) return refresh;

        var add = plane.Register(new ActionDescriptor(UniverseAddVerb,
            "把代码加进可交易白名单（数量不限）。要 Operator：加错了票，模型就会去买它。",
            ManageCapability, Mutating: true, MinLevel: AccessLevel.Operator,ParamsJson: 
            """{"type":"object","properties":{"symbol":{"type":"string","description":"一个代码，比如 AAPL。"}},"required":["symbol"],"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var symbol = JsonText(arguments, "symbol");
                if (string.IsNullOrWhiteSpace(symbol))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "需要一个 symbol。"));
                var name = TradingUniverse.Normalise(symbol);

                // Checked against the far side before it is allowed: a whitelist entry that the provider does not know
                // is a name the model can see, try, and be refused on — one wasted round per attempt, forever.
                var priced = await market.QuotesAsync([name], cancellationToken).ConfigureAwait(false);
                if (!priced.Ok || priced.Value is null || !priced.Value.ContainsKey(name))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                        $"行情源不认识 {name}，没有加进白名单。",
                        priced.Error?.Detail));

                // No ceiling on the count. What a long list costs is a longer *look*, and that is the pull's business
                // (TradeSettings.MaxSymbolsPerPull), not this verb's: refusing the eighth name would be charging the
                // list for a limit that lives somewhere else.
                var written = await universe.MutateAsync(pool =>
                    Result<TradingUniverse>.Success(pool with { Whitelist = [.. pool.Whitelist, name] }),
                    cancellationToken).ConfigureAwait(false);
                if (!written.Ok) return Result<JsonElement>.Failure(written.Error!);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteStartArray("whitelist");
                    foreach (var entry in written.Value!.Whitelist) writer.WriteStringValue(entry);
                    writer.WriteEndArray();
                    writer.WriteNumber("whitelistCount", written.Value!.Whitelist.Count);
                    if (written.Value!.Whitelist.Count > settings.Current.MaxSymbolsPerPull)
                        writer.WriteString("note",
                            $"名单有 {written.Value!.Whitelist.Count} 只，超过一次拉取的预算（{settings.Current.MaxSymbolsPerPull} 只）；"
                            + "一次读不完的部分要用代码点名看，或者分几次各读几只。");
                }));
            });
        if (!add.Ok) return add;

        var remove = plane.Register(new ActionDescriptor(UniverseRemoveVerb,
            "把代码移出可交易白名单（已经持有的仓位不动）。要 Operator。",
            ManageCapability, Mutating: true, MinLevel: AccessLevel.Operator,ParamsJson: 
            """{"type":"object","properties":{"symbol":{"type":"string","description":"要移出的代码。"}},"required":["symbol"],"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var symbol = JsonText(arguments, "symbol");
                if (string.IsNullOrWhiteSpace(symbol))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "需要一个 symbol。"));
                var name = TradingUniverse.Normalise(symbol);

                var written = await universe.MutateAsync(pool =>
                    pool.Allows(name)
                        ? Result<TradingUniverse>.Success(
                            pool with { Whitelist = [.. pool.Whitelist.Where(entry => entry != name)] })
                        : Result<TradingUniverse>.Failure(new(ErrorCode.Invalid, $"{name} 本来就不在白名单里。")),
                    cancellationToken).ConfigureAwait(false);
                if (!written.Ok) return Result<JsonElement>.Failure(written.Error!);

                var held = await ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteStartArray("whitelist");
                    foreach (var entry in written.Value!.Whitelist) writer.WriteStringValue(entry);
                    writer.WriteEndArray();
                    // Saying which positions are now out of the list matters: a holding can no longer be added to, and
                    // the next buy of it will be refused — that should not arrive as a surprise.
                    if (held.Ok && held.Value?.Position(name) is { } position)
                    {
                        writer.WriteStartObject("stillHeld");
                        writer.WriteString("symbol", position.Symbol);
                        writer.WriteNumber("quantity", position.Quantity);
                        writer.WriteEndObject();
                    }
                }));
            });

        if (!remove.Ok) return remove;

        // The script-facing read. "Read one price" has to be reachable without a Session — a scheduled script checking
        // a line, or one that wants to decide before it wakes anybody, has no tool list and no round; it has verbs.
        var quote = plane.Register(new ActionDescriptor(QuoteVerb,
            "读一个或几个标的的现价（脚本用）。默认只读缓存（免费），refresh: true 才取新价（按标的计费）。"
            + "回答里带 marketOpen 与 ageSeconds：这个价是几秒前的，休市的话它不会变。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent,ParamsJson:
            """{"type":"object","properties":{"symbols":{"type":"array","items":{"type":"string"},"description":"要读的代码，最多 8 个。"},"refresh":{"type":"boolean","description":"跳过缓存，现在就取一次价。"}},"required":["symbols"],"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var wanted = JsonTexts(arguments, "symbols");
                if (wanted.Count == 0)
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "symbols 要至少一个代码。"));
                var force = arguments.TryGetProperty("refresh", out var refresh) && refresh.ValueKind == JsonValueKind.True;

                var priced = await market.QuotesAsync(wanted, cancellationToken, force).ConfigureAwait(false);
                if (!priced.Ok || priced.Value is null) return Result<JsonElement>.Failure(priced.Error!);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteStartArray("quotes");
                    foreach (var symbol in wanted.Select(TradingUniverse.Normalise))
                    {
                        if (!priced.Value.TryGetValue(symbol, out var found)) continue;
                        writer.WriteStartObject();
                        writer.WriteString("symbol", found.Symbol);
                        writer.WriteNumber("priceUsd", Math.Round(found.Close, 4));
                        if (found.PreviousClose is { } previous) writer.WriteNumber("previousCloseUsd", Math.Round(previous, 4));
                        if (found.PercentChange is { } change) writer.WriteNumber("percentChange", Math.Round(change, 2));
                        if (found.Datetime is { } at) writer.WriteString("datetime", at);
                        if (found.MarketOpen is { } open) writer.WriteBoolean("marketOpen", open);
                        writer.WriteNumber("ageSeconds", found.AgeSeconds);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    if (priced.Value is TradingMarket.QuoteSet set && set.Refused.Count > 0)
                    {
                        writer.WriteStartArray("unknown");
                        foreach (var symbol in set.Refused) writer.WriteStringValue(symbol);
                        writer.WriteEndArray();
                    }
                }));
            });
        if (!quote.Ok) return quote;

        var arm = plane.Register(new ActionDescriptor(AlertsArmVerb,
            "设一条价格线（到价提醒）。一次性：触发即失效，想接着盯就再设一条。设线不改钱。",
            ReadCapability, Mutating: true, MinLevel: AccessLevel.Agent,ParamsJson:
            """{"type":"object","properties":{"symbol":{"type":"string"},"op":{"type":"string","enum":["above","below"]},"priceUsd":{"type":"number"},"session":{"type":"string","description":"触发时叫醒哪个会话；省略 = 只留记录，不叫醒。"},"note":{"type":"string"},"by":{"type":"string","description":"谁设的，进记录用。"}},"required":["symbol","op","priceUsd"],"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var symbol = JsonText(arguments, "symbol");
                var op = JsonText(arguments, "op");
                if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(op))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "需要 symbol 和 op。"));

                var price = arguments.TryGetProperty("priceUsd", out var value) && value.ValueKind == JsonValueKind.Number &&
                            value.TryGetDecimal(out var number)
                    ? number
                    : 0m;

                var armed = await desk.ArmAlertAsync(symbol, op, price, JsonText(arguments, "session"),
                    JsonText(arguments, "by") ?? "script", JsonText(arguments, "note"), cancellationToken)
                    .ConfigureAwait(false);
                if (!armed.Ok || armed.Value is null) return Result<JsonElement>.Failure(armed.Error!);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteString("id", armed.Value.Id);
                    writer.WriteString("symbol", armed.Value.Symbol);
                    writer.WriteString("op", armed.Value.Op);
                    writer.WriteNumber("thresholdUsd", Math.Round(armed.Value.PriceUsd, 4));
                    writer.WriteString("state", armed.Value.State);
                }));
            });
        if (!arm.Ok) return arm;

        var listAlerts = plane.Register(new ActionDescriptor(AlertsListVerb,
            "看所有价格线：还在等的、已经触发的（带触发价与时间）。只读。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent),
            async (_, cancellationToken) =>
            {
                await Task.CompletedTask.ConfigureAwait(false);
                var read = await alerts.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!read.Ok || read.Value is null) return Result<JsonElement>.Failure(read.Error!);
                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("armed", read.Value.Armed.Count);
                    writer.WriteStartArray("alerts");
                    foreach (var alert in read.Value.Alerts) WriteAlert(writer, alert);
                    writer.WriteEndArray();
                }));
            });
        if (!listAlerts.Ok) return listAlerts;

        var clearAlerts = plane.Register(new ActionDescriptor(AlertsClearVerb,
            "清掉价格线：给 id、给 symbol，或者 all: true。",
            ReadCapability, Mutating: true, MinLevel: AccessLevel.Agent,ParamsJson:
            """{"type":"object","properties":{"id":{"type":"string"},"symbol":{"type":"string"},"all":{"type":"boolean"}},"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var clearId = JsonText(arguments, "id");
                var clearSymbol = JsonText(arguments, "symbol");
                var all = arguments.TryGetProperty("all", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (string.IsNullOrWhiteSpace(clearId) && string.IsNullOrWhiteSpace(clearSymbol) && !all)
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "要表明清哪些：id、symbol 或 all: true。"));

                var written = await alerts.MutateAsync(book =>
                {
                    var keep = book.Alerts.Where(alert =>
                        !(all ||
                          (clearId is { Length: > 0 } wanted && string.Equals(alert.Id, wanted, StringComparison.Ordinal)) ||
                          (clearSymbol is { Length: > 0 } named &&
                           string.Equals(alert.Symbol, TradingUniverse.Normalise(named), StringComparison.Ordinal)))).ToArray();
                    return keep.Length == book.Alerts.Count
                        ? Result<AlertBook>.Failure(new(ErrorCode.Invalid, "没有匹配的价格线，什么都没清。"))
                        : Result<AlertBook>.Success(book with { Alerts = keep });
                }, cancellationToken).ConfigureAwait(false);
                if (!written.Ok) return Result<JsonElement>.Failure(written.Error!);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("remaining", written.Value!.Alerts.Count);
                    writer.WriteNumber("armed", written.Value.Armed.Count);
                }));
            });
        if (!clearAlerts.Ok) return clearAlerts;

        var checkAlerts = plane.Register(new ActionDescriptor(AlertsCheckVerb,
            "把所有在等的价格线比对一次（脚本按定时调这个）。命中就标 fired 并叫醒设线的那一轮；没命中也照实回答。"
            + "refresh: true 才强制取新价。",
            ReadCapability, Mutating: true, MinLevel: AccessLevel.Agent,ParamsJson:
            """{"type":"object","properties":{"refresh":{"type":"boolean","description":"跳过缓存取新价。默认 false。"}},"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var force = arguments.ValueKind == JsonValueKind.Object &&
                            arguments.TryGetProperty("refresh", out var refresh) && refresh.ValueKind == JsonValueKind.True;

                var hits = await desk.CheckAlertsAsync(force, cancellationToken).ConfigureAwait(false);
                if (!hits.Ok || hits.Value is null) return Result<JsonElement>.Failure(hits.Error!);

                // A script is not a Session: there is nothing to skip, so every armed line's Session is woken.
                await watcher.WakeAsync(hits.Value, null, cancellationToken).ConfigureAwait(false);

                return Result<JsonElement>.Success(Json(writer =>
                {
                    writer.WriteNumber("fired", hits.Value.Count);
                    writer.WriteStartArray("alerts");
                    foreach (var hit in hits.Value)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", hit.Alert.Id);
                        writer.WriteString("symbol", hit.Alert.Symbol);
                        writer.WriteString("op", hit.Alert.Op);
                        writer.WriteNumber("thresholdUsd", Math.Round(hit.Alert.PriceUsd, 4));
                        writer.WriteNumber("priceUsd", Math.Round(hit.Quote.Close, 4));
                        writer.WriteNumber("ageSeconds", hit.Quote.AgeSeconds);
                        if (hit.Alert.SessionId is { } session) writer.WriteString("session", session);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }));
            });
        if (!checkAlerts.Ok) return checkAlerts;

        var getConfig = plane.Register(new ActionDescriptor(ConfigGetVerb,
            "看模拟盘的运行参数：开市/休市各自的报价缓存秒数、每标的买卖冷却秒数、一次拉取最多读几只标的。只读。",
            ReadCapability, Mutating: false, MinLevel: AccessLevel.Agent),
            (_, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = settings.Current;
                return ValueTask.FromResult(Result<JsonElement>.Success(
                    Json(writer => WriteSettings(writer, current))));
            });
        if (!getConfig.Ok) return getConfig;

        var setConfig = plane.Register(new ActionDescriptor(ConfigSetVerb,
            "改模拟盘的运行参数（缓存 TTL、买卖冷却、一次拉取的标的数）。要 Operator：它决定模型多久能看一次、多久能动一次、一次能看多少。",
            ManageCapability, Mutating: true, MinLevel: AccessLevel.Operator, ParamsJson:
            """{"type":"object","properties":{"quoteTtlOpenSeconds":{"type":"integer","description":"开市时报价缓存秒数，10..3600。"},"quoteTtlClosedSeconds":{"type":"integer","description":"休市时报价缓存秒数，10..3600。"},"tradeCooldownSeconds":{"type":"integer","description":"同一标的两次买卖之间的冷却秒数，0..3600，0 = 不限。"},"maxSymbolsPerPull":{"type":"integer","description":"一次拉取最多读几只标的（行情按标的计费），1..60。"}},"additionalProperties":false}"""),
            async (arguments, cancellationToken) =>
            {
                var current = settings.Current;
                var open = ReadInt(arguments, "quoteTtlOpenSeconds") ?? current.QuoteTtlOpenSeconds;
                var closed = ReadInt(arguments, "quoteTtlClosedSeconds") ?? current.QuoteTtlClosedSeconds;
                var cooldown = ReadInt(arguments, "tradeCooldownSeconds") ?? current.TradeCooldownSeconds;
                var budget = ReadInt(arguments, "maxSymbolsPerPull") ?? current.MaxSymbolsPerPull;

                if (open is < TradeSettings.MinTtlSeconds or > TradeSettings.MaxTtlSeconds ||
                    closed is < TradeSettings.MinTtlSeconds or > TradeSettings.MaxTtlSeconds)
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                        $"缓存秒数要在 {TradeSettings.MinTtlSeconds}..{TradeSettings.MaxTtlSeconds} 之间。"));
                if (cooldown is < 0 or > TradeSettings.MaxCooldownSeconds)
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                        $"冷却秒数要在 0..{TradeSettings.MaxCooldownSeconds} 之间。"));
                if (budget is < TradeSettings.MinPullBudget or > TradeSettings.MaxPullBudget)
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                        $"一次拉取的标的数要在 {TradeSettings.MinPullBudget}..{TradeSettings.MaxPullBudget} 之间"
                        + "（免费档一分钟 8 credits，按标的算）。"));

                var next = new TradeSettings(open, closed, cooldown, budget);
                var written = await settingsStore.WriteAsync(next, cancellationToken).ConfigureAwait(false);
                if (!written.Ok) return Result<JsonElement>.Failure(written.Error!);

                // The holder is what the running market and desk read, so this takes effect on the next call rather than
                // on the next restart — the whole reason these are a document instead of constants.
                settings.Set(next);
                return Result<JsonElement>.Success(Json(writer => WriteSettings(writer, next)));
            });

        return setConfig;
    }

    private static void WriteAlert(Utf8JsonWriter writer, PriceAlert alert)
    {
        writer.WriteStartObject();
        writer.WriteString("id", alert.Id);
        writer.WriteString("symbol", alert.Symbol);
        writer.WriteString("op", alert.Op);
        writer.WriteNumber("thresholdUsd", Math.Round(alert.PriceUsd, 4));
        writer.WriteString("state", alert.State);
        writer.WriteString("createdAt", alert.CreatedAt);
        if (alert.FiredAt is { } at) writer.WriteString("firedAt", at);
        if (alert.FiredPriceUsd is { } price) writer.WriteNumber("firedPriceUsd", Math.Round(price, 4));
        if (alert.SessionId is { } session) writer.WriteString("session", session);
        if (alert.CreatedBy is { } by) writer.WriteString("by", by);
        if (alert.Note is { Length: > 0 } note) writer.WriteString("note", note);
        writer.WriteEndObject();
    }

    private static void WriteSettings(Utf8JsonWriter writer, TradeSettings settings)
    {
        writer.WriteNumber("quoteTtlOpenSeconds", settings.QuoteTtlOpenSeconds);
        writer.WriteNumber("quoteTtlClosedSeconds", settings.QuoteTtlClosedSeconds);
        writer.WriteNumber("tradeCooldownSeconds", settings.TradeCooldownSeconds);
        writer.WriteNumber("maxSymbolsPerPull", settings.PullBudget);
    }

    private static int? ReadInt(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>An array of strings, or nothing when the argument is missing or is not an array.</summary>
    private static IReadOnlyList<string> JsonTexts(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(text => text.Trim().Length > 0)]
            : [];

    private static string? JsonText(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement Json(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            // Every answer this file writes is an object, so the braces live here rather than in nine lambdas — a
            // property written outside an object is not a JSON document and the writer refuses it mid-write.
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }
}
