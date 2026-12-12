using System.Globalization;
using System.Text;
using System.Text.Json;
using ALN.Contracts;
using ALN.Contracts.Models;
using ALN.Contracts.Sessions;

namespace Aln.Trading;

/// <summary>
/// The tools this plugin offers a round: one source, one name, so <c>Unregister</c> takes all of them back at once.
///
/// <b>The order they are described in is a procedure, not a list.</b> The model has coins it can turn into dollars,
/// dollars it can turn into a holding, and a holding it can turn back — and each of those three has a step that fails
/// loudly if it is skipped (no cash → <c>trading_deposit</c>; no holding → <c>trading_sell</c>; dollars that are not
/// cash → nothing). So every description names the step it belongs to and the one before it, which is the cheapest way
/// to stop a model from spending a round learning this by trying.
/// </summary>
public sealed class TradingTools(TradingDesk desk, TradingLedger ledger, UniverseStore universe, TradingMarket market,
    AlertStore alerts, AlertWatcher watcher) : ISessionToolSource
{
    public const string SourceId = "aln.trading";

    public string Id => SourceId;

    // A nested class cannot see a primary constructor's parameters, so the four collaborators are spelled out as
    // fields. The tool classes are nested on purpose (nothing else should hold them), and this is the price of that.
    private readonly TradingDesk Desk = desk;
    private readonly TradingLedger Ledger = ledger;
    private readonly UniverseStore Universe = universe;
    private readonly TradingMarket Market = market;
    private readonly AlertStore Alerts = alerts;
    private readonly AlertWatcher Watcher = watcher;

    public const string StatusToolName = "trading_status";
    public const string MarketToolName = "trading_market";
    public const string BuyToolName = "trading_buy";
    public const string SellToolName = "trading_sell";
    public const string DepositToolName = "trading_deposit";
    public const string RedeemToolName = "trading_redeem";
    public const string BillToolName = "trading_bill";

    /// <summary>
    /// Who this movement is for, in the bill's language: the model, and which Session asked. The session id travels with
    /// every call rather than with the source, because one source serves every round of every session in this process.
    /// </summary>
    public static string Actor(string sessionId) => $"model:{sessionId}";

    /// <summary>The call that repeats must not trade twice. Both halves come from the host, never from the arguments.</summary>
    public static string CallKey(string sessionId, ModelToolCall call) => $"{sessionId}:{call.Id}";

    public static readonly ModelToolDefinition StatusDefinition = new(StatusToolName,
        "看模拟盘账户：现金、持仓（数量/成本/现价/盈亏）、总净值、累计手续费。\n"
        + "这是一个纸面账户，和真正的硬币是两个口袋：这里的美元要先从硬币换进来，赚了或亏了也先留在账户里。\n"
        + "想知道能不能买得起某只票、上次卖得怎么样，先看这里。",
        """{"type":"object","properties":{},"additionalProperties":false}""");

    public static readonly ModelToolDefinition MarketDefinition = new(MarketToolName,
        "行情。不给参数：把可交易名单里每只票的最新报价一起拿来（一次请求，按标的计费）。\n"
        + "给 symbol：只看那一只。再加 days（比如 20）就拿近 N 个交易日的日线，用来看最近的走势。\n"
        + "报价带时间戳——收盘价可能已经是上周五的了，别把周末的静止当成“今天没动”。",
        """
        {"type":"object","properties":{
          "symbol":{"type":"string","description":"只看（或看走势）的一只票，比如 AAPL。省略 = 名单里全部。"},
          "days":{"type":"integer","description":"给 symbol 时才看的交易日数，2..120。省略 = 不要日线。"}
        },"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition BuyDefinition = new(BuyToolName,
        "用账户里的美元买入（市价，按最新收盘价加上 0.05% 的买价差，再加 0.1% 佣金）。\n"
        + "只能买可交易名单里的票，名单由人工维护——不在名单里会被拒绝，并且告诉你现在能买哪些。\n"
        + "账户里没有美元就先 trading_deposit（硬币 → 美元，1 枚 = 1000 美元）。",
        """
        {"type":"object","properties":{
          "symbol":{"type":"string","description":"代码，比如 AAPL。"},
          "quantity":{"type":"number","description":"买多少股，可以带小数（比如 0.5）。"}
        },"required":["symbol","quantity"],"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition SellDefinition = new(SellToolName,
        "卖出账户里持有的仓位（市价，按最新收盘价减去 0.05% 的卖价差，再扣 0.1% 佣金）。所得是美元现金，留在账户里。\n"
        + "想过回硬币要另外 trading_redeem，而且先得卖掉——持仓不是现金。",
        """
        {"type":"object","properties":{
          "symbol":{"type":"string","description":"代码，比如 AAPL。"},
          "quantity":{"type":"number","description":"卖多少股，不能超过持有数量。"}
        },"required":["symbol","quantity"],"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition DepositDefinition = new(DepositToolName,
        "把硬币换成美元放进模拟盘账户：1 枚硬币 = 1000 美元，双向都不收兑换费，费用只在交易时收。\n"
        + "硬币只能是整数（钱包里的余额就是整数），美元可以是任意小数。换了就不太容易随手换回去，想清楚再换。",
        """
        {"type":"object","properties":{
          "coins":{"type":"integer","description":"存几枚整数硬币。"}
        },"required":["coins"],"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition RedeemDefinition = new(RedeemToolName,
        "把账户里的美元换回硬币：1000 美元 = 1 枚，整数枚，且只能用现金（持仓要先卖掉）。零头留在账户里。\n"
        + "这是这个插件唯一能把东西变回硬币的入口；做亏了也照样能换，换回来多少就是多少。",
        """
        {"type":"object","properties":{
          "coins":{"type":"integer","description":"换回几枚整数硬币，需要 1000 美元/枚。"}
        },"required":["coins"],"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition BillDefinition = new(BillToolName,
        "模拟盘的流水：每一笔买卖、每一次硬币兑美元或换回来，带时间、价格、之后的现金。最近的在前。",
        """
        {"type":"object","properties":{
          "limit":{"type":"integer","description":"要多少条，1..200，默认 20。"}
        },"additionalProperties":false}
        """);

    public const string AlertsToolName = "trading_alerts";
    public const string AlertCheckToolName = "trading_alert_check";

    public static readonly ModelToolDefinition AlertsDefinition = new(AlertsToolName,
        "价格线（到价提醒）。`op: arm` 设一条线：上面穿 or 下面穿、门槛价；`op: list` 看现有的；`op: clear` 清掉。\n"
        + "一条线**只触发一次**：响了就变 fired，想继续盯就再设一条。设线不改钱，所以随时可以设。\n"
        + "谁去比对？不是这条线自己——是**被叫醒的那一轮**：你会带一条醒来的消息，里面写清是哪只票、现价多少。\n"
        + "门口的检查是 `trading_alert_check`（也可以由脚本按定时跑）。",
        """
        {"type":"object","properties":{
          "op":{"type":"string","enum":["arm","list","clear"],"description":"arm 设线 / list 看线 / clear 清线。"},
          "symbol":{"type":"string","description":"arm 时要：代码，比如 AAPL。"},
          "above":{"type":"number","description":"arm 时要一个（above 或 below）：价格涨到这个数就提醒。"},
          "below":{"type":"number","description":"arm 时要一个（above 或 below）：价格跌到这个数就提醒。"},
          "note":{"type":"string","description":"arm 时可选：为什么盯这条线，触发时会原样告诉你。"},
          "id":{"type":"string","description":"clear 时可给：只清这一条。"},
          "all":{"type":"boolean","description":"clear 时给 true：清掉全部线。"}
        },"required":["op"],"additionalProperties":false}
        """);

    public static readonly ModelToolDefinition AlertCheckDefinition = new(AlertCheckToolName,
        "把已设的价格线比对一次：拿一次行情，命中的标成 fired 并叫醒设线的那一轮。\n"
        + "自己调的这一次不会把「正在醒着」当理由——你在这一轮里看到触发结果就够了。\n"
        + "`refresh: true` 才会强制取新价（按标的计费），默认用缓存并把「这个价是几秒前的」一并告诉你。",
        """
        {"type":"object","properties":{
          "refresh":{"type":"boolean","description":"跳过缓存、现在就取一次价。默认 false（用缓存，免费）。"}
        },"additionalProperties":false}
        """);

    /// <summary>The whitelist is re-read every round: an operator may have changed it while the model was thinking.</summary>
    public ValueTask<Result<IReadOnlyList<SessionToolOffer>>> ToolsAsync(RoundContextRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<SessionToolOffer> tools =
        [
            // ActsExternally = false on every one of them: buying a stock is not saying something to a person, and a
            // round that only traded has not answered anybody (docs/08 §5.1).
            //
            // Looking is an agent's work; *moving the account* is operator's (2026-12-12, docs/07 §9): trading is an
            // internal economy behind a whitelist and a cooldown, which is exactly the "not casual, not dangerous"
            // middle — so an agent session reads prices and never places an order until somebody raises it.
            new SessionToolOffer(new StatusTool(this), StatusDefinition, ActsExternally: false),
            new SessionToolOffer(new MarketTool(this), MarketDefinition, ActsExternally: false),
            new SessionToolOffer(new BuyTool(this, request.SessionId), BuyDefinition, ActsExternally: false,
                MinLevel: AccessLevel.Operator),
            new SessionToolOffer(new SellTool(this, request.SessionId), SellDefinition, ActsExternally: false,
                MinLevel: AccessLevel.Operator),
            new SessionToolOffer(new DepositTool(this, request.SessionId), DepositDefinition, ActsExternally: false,
                MinLevel: AccessLevel.Operator),
            new SessionToolOffer(new RedeemTool(this, request.SessionId), RedeemDefinition, ActsExternally: false,
                MinLevel: AccessLevel.Operator),
            new SessionToolOffer(new BillTool(this), BillDefinition, ActsExternally: false),
            new SessionToolOffer(new AlertsTool(this, request.SessionId), AlertsDefinition, ActsExternally: false),
            new SessionToolOffer(new AlertCheckTool(this, request.SessionId), AlertCheckDefinition, ActsExternally: false)
        ];
        return ValueTask.FromResult(Result<IReadOnlyList<SessionToolOffer>>.Success(tools));
    }

    private sealed class StatusTool(TradingTools owner) : ISessionTool
    {
        public string Name => StatusToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var status = await owner.Desk.StatusAsync(live: true, cancellationToken).ConfigureAwait(false);
            if (!status.Ok || status.Value is null)
                return Result<SessionToolResult>.Failure(status.Error!);

            var allowed = await owner.Universe.ReadAsync(cancellationToken).ConfigureAwait(false);
            var whitelist = allowed.Ok && allowed.Value is not null && allowed.Value.Whitelist.Count > 0
                ? string.Join("、", allowed.Value.Whitelist)
                : "（空：请人工先在 trading.universe.add 里加可交易的票）";

            var view = status.Value;
            var text = new StringBuilder();
            text.Append($"模拟盘：净值 {TradingDesk.Usd(view.EquityUsd)} 美元")
                .Append($"（投入 {TradingDesk.Usd(view.NetDepositedUsd)}，")
                .Append(view.ProfitUsd >= 0 ? "+" : "")
                .Append($"{TradingDesk.Usd(view.ProfitUsd)} / {view.ProfitPercent:0.##}%）· ")
                .Append($"现金 {TradingDesk.Usd(view.CashUsd)}\n");

            if (view.Holdings.Count == 0)
            {
                text.Append("当前没有持仓。\n");
            }
            else
            {
                foreach (var holding in view.Holdings)
                {
                    text.Append($"  {holding.Symbol} {holding.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} 股 · ")
                        .Append($"成本 {TradingDesk.Usd(holding.AvgCostUsd)} · 现价 {TradingDesk.Usd(holding.LastUsd)} · ")
                        .Append($"市值 {TradingDesk.Usd(holding.ValueUsd)} · ")
                        .Append(holding.ProfitUsd >= 0 ? "+" : "")
                        .Append($"{TradingDesk.Usd(holding.ProfitUsd)}（{holding.ProfitPercent:0.##}%）");
                    if (!holding.Priced) text.Append(" · 现价这次没取到（按成本价显示，下一次拉取会读到它）");
                    if (holding.Quote.Datetime is { } at) text.Append($" · 报价时间 {at}");
                    if (holding.Quote.AgeSeconds > 0) text.Append($" · 缓存 {holding.Quote.AgeSeconds} 秒");
                    if (holding.Quote.MarketOpen == false) text.Append(" · 市场休市中");
                    text.Append('\n');
                }
            }

            text.Append($"累计手续费 {TradingDesk.Usd(view.CommissionUsd)} · ")
                .Append($"硬币投入 {view.DepositedCoins} 枚、换回 {view.RedeemedCoins} 枚\n")
                .Append($"可交易名单：{whitelist}");
            return Result<SessionToolResult>.Success(new SessionToolResult(text.ToString()));
        }
    }

    private sealed class MarketTool(TradingTools owner) : ISessionTool
    {
        public string Name => MarketToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            if (arguments is null)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "trading_market 的参数字得是个 JSON 对象（也可以是空的 {}）。"));

            var symbol = Arguments.Text(arguments.Value, "symbol");
            var days = (int)(Arguments.Number(arguments.Value, "days") ?? 0);

            if (string.IsNullOrWhiteSpace(symbol))
            {
                // Everything on the whitelist, in one request. Nothing on the whitelist means nothing to price, which is
                // a configuration state worth saying plainly instead of answering with an empty table.
                var allowed = await owner.Universe.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!allowed.Ok || allowed.Value is null)
                    return Result<SessionToolResult>.Failure(allowed.Error!);
                if (allowed.Value.Whitelist.Count == 0)
                    return Result<SessionToolResult>.Success(new SessionToolResult(
                        "可交易名单是空的：请人工用 trading.universe.refresh，然后用 trading.universe.add 挑几只。"));

                // A list longer than one look's budget is read in slices, and the answer says which slice this is: the
                // provider charges per symbol, so an over-budget batch is refused as a whole — "none of these exist" —
                // rather than answered in parts. Reading eight now and four next round costs the same and always works.
                var plan = owner.Market.PlanLook(allowed.Value.Whitelist);
                var quotes = await owner.Market.QuotesAsync(plan.Priced, cancellationToken).ConfigureAwait(false);
                if (!quotes.Ok || quotes.Value is null)
                    return Result<SessionToolResult>.Failure(quotes.Error!);

                var text = new StringBuilder();
                if (plan.IsPartial)
                    text.Append($"名单有 {allowed.Value.Whitelist.Count} 只，这次先读 {plan.Priced.Count} 只"
                        + $"（行情按标的计费，一次拉取的预算是 {owner.Market.PullBudget} 只）：\n");
                foreach (var name in plan.Priced)
                {
                    if (!quotes.Value.TryGetValue(name, out var quote))
                    {
                        text.Append($"{name}：这次没拿到报价\n");
                        continue;
                    }
                    text.Append($"{quote.Symbol} {TradingDesk.Usd(quote.Close)}")
                        .Append(quote.PercentChange is { } change ? $"（{change:+0.##;-0.##;0}%）" : "")
                        .Append(quote.Datetime is { } at ? $" · {at}" : "")
                        .Append(quote.AgeSeconds > 0 ? $" · {quote.AgeSeconds} 秒前取的" : " · 刚取的")
                        .Append(quote.MarketOpen == false ? " · 休市" : "")
                        .Append(quote.Name is { } label ? $" · {label}" : "")
                        .Append('\n');
                }
                if (quotes.Value is TradingMarket.QuoteSet set && set.Refused.Count > 0)
                    text.Append($"没报价的：{string.Join("、", set.Refused)}（代码不对，或这个行情计划不覆盖它）\n");
                if (plan.IsPartial)
                    text.Append($"还没读的 {plan.Deferred.Count} 只：{string.Join("、", plan.Deferred)}"
                        + "（再调一次 trading_market 会从停下的地方接着读，也可以直接给 symbol 点名看）\n");
                text.Append("要看某一只最近的走势，给 symbol 和 days（比如 20）。");
                return Result<SessionToolResult>.Success(new SessionToolResult(text.ToString().TrimEnd()));
            }

            var one = await owner.Market.QuotesAsync([symbol], cancellationToken).ConfigureAwait(false);
            if (!one.Ok || one.Value is null)
                return Result<SessionToolResult>.Failure(one.Error!);
            if (!one.Value.TryGetValue(TradingUniverse.Normalise(symbol), out var single))
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    $"行情源不认识 {symbol}（或这个计划不覆盖它）。换个代码，或者先由人工加进名单。"));

            var summary = new StringBuilder();
            summary.Append($"{single.Symbol} 现价 {TradingDesk.Usd(single.Close)}");
            if (single.PreviousClose is { } previous)
                summary.Append($"，昨收 {TradingDesk.Usd(previous)}");
            if (single.PercentChange is { } percent) summary.Append($"（{percent:+0.##;-0.##;0}%）");
            if (single.Datetime is { } time) summary.Append($" · {time}");
            if (single.MarketOpen == false) summary.Append(" · 市场休市中，这是最近一次收盘价");
            summary.Append('\n');

            if (days >= 2)
            {
                var series = await owner.Market.SeriesAsync(single.Symbol, days, cancellationToken).ConfigureAwait(false);
                if (!series.Ok || series.Value is null)
                    return Result<SessionToolResult>.Failure(series.Error!);

                var bars = series.Value;
                summary.Append($"近 {bars.Count} 个交易日（新→旧）：\n");
                foreach (var bar in bars)
                    summary.Append($"  {bar.Datetime}  收 {TradingDesk.Usd(bar.Close)}  " +
                        $"高 {TradingDesk.Usd(bar.High)}  低 {TradingDesk.Usd(bar.Low)}\n");

                // A plain-language summary, because a list of bars is data and not an answer: the model still decides,
                // but it does not have to do arithmetic on 20 rows to know which way the thing has been going.
                var first = bars[^1].Close;
                var last = bars[0].Close;
                var change = first == 0m ? 0m : (last - first) / first * 100m;
                summary.Append($"这段时间从 {TradingDesk.Usd(first)} 到 {TradingDesk.Usd(last)}，" +
                    $"{(change >= 0 ? "涨" : "跌")} {Math.Abs(change):0.##}%；" +
                    $"区间 {TradingDesk.Usd(bars.Min(bar => bar.Low))} – {TradingDesk.Usd(bars.Max(bar => bar.High))}。");
            }

            return Result<SessionToolResult>.Success(new SessionToolResult(summary.ToString().TrimEnd()));
        }
    }

    private sealed class BuyTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => BuyToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            if (Trade.Pick(call, out var symbol, out var quantity) is { } refused) return refused;

            var bought = await owner.Desk.BuyAsync(symbol!, quantity, TradingTools.Actor(sessionId), TradingTools.CallKey(sessionId, call), cancellationToken)
                .ConfigureAwait(false);
            if (!bought.Ok || bought.Value is null) return Result<SessionToolResult>.Failure(bought.Error!);

            var state = bought.Value;
            var position = state.Position(TradingUniverse.Normalise(symbol!))!;
            return Result<SessionToolResult>.Success(new SessionToolResult(
                $"买成了：{position.Symbol} {position.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} 股，"
                + $"均价成本 {TradingDesk.Usd(position.AvgCostUsd)}（含佣金）。\n"
                + $"账户现金剩下 {TradingDesk.Usd(state.CashUsd)}。"));
        }
    }

    private sealed class SellTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => SellToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            if (Trade.Pick(call, out var symbol, out var quantity) is { } refused) return refused;

            var sold = await owner.Desk.SellAsync(symbol!, quantity, TradingTools.Actor(sessionId), TradingTools.CallKey(sessionId, call), cancellationToken)
                .ConfigureAwait(false);
            if (!sold.Ok || sold.Value is null) return Result<SessionToolResult>.Failure(sold.Error!);

            var state = sold.Value;
            var remaining = state.Position(TradingUniverse.Normalise(symbol!));
            return Result<SessionToolResult>.Success(new SessionToolResult(
                $"卖成了：{TradingUniverse.Normalise(symbol!)} {quantity.ToString("0.####", CultureInfo.InvariantCulture)} 股"
                + $"（扣了佣金）。账户现金 {TradingDesk.Usd(state.CashUsd)}"
                + (remaining is null ? "，这只票已经清仓。" : $"，还剩 {remaining.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} 股。")
                + "\n想换回硬币就 trading_redeem（1000 美元 = 1 枚，只能换整数枚）。"));
        }
    }

    private sealed class DepositTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => DepositToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            if (arguments is null)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "trading_deposit 需要一个 JSON 对象，里面写 coins。"));
            var coins = (long)(Arguments.Number(arguments.Value, "coins") ?? 0);
            if (coins <= 0)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "要存几枚硬币？给一个正整数（硬币只能是整数）。"));

            var deposited = await owner.Desk.DepositAsync(coins, TradingTools.Actor(sessionId), TradingTools.CallKey(sessionId, call), cancellationToken)
                .ConfigureAwait(false);
            if (!deposited.Ok || deposited.Value is null) return Result<SessionToolResult>.Failure(deposited.Error!);

            var state = deposited.Value;
            return Result<SessionToolResult>.Success(new SessionToolResult(
                $"存了 {coins} 枚硬币，账户多了 {TradingDesk.Usd(coins * TradingDesk.UsdPerCoin)} 美元。"
                + $"现在现金 {TradingDesk.Usd(state.CashUsd)}。\n下一步：trading_market 看看名单里的价，然后 trading_buy。"));
        }
    }

    private sealed class RedeemTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => RedeemToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            if (arguments is null)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "trading_redeem 需要一个 JSON 对象，里面写 coins。"));
            var coins = (long)(Arguments.Number(arguments.Value, "coins") ?? 0);
            if (coins <= 0)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "要换回几枚硬币？给一个正整数（硬币只能是整数）。"));

            var redeemed = await owner.Desk.RedeemAsync(coins, TradingTools.Actor(sessionId), TradingTools.CallKey(sessionId, call), cancellationToken)
                .ConfigureAwait(false);
            if (!redeemed.Ok || redeemed.Value is null) return Result<SessionToolResult>.Failure(redeemed.Error!);

            var state = redeemed.Value;
            return Result<SessionToolResult>.Success(new SessionToolResult(
                $"换回了 {coins} 枚硬币。账户现金剩下 {TradingDesk.Usd(state.CashUsd)}。"));
        }
    }

    private sealed class AlertsTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => AlertsToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            if (arguments is null)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    "trading_alerts 需要一个 JSON 对象，里面至少有 op（arm / list / clear）。"));
            var op = Arguments.Text(arguments.Value, "op")?.Trim().ToLowerInvariant();

            switch (op)
            {
                case "arm":
                {
                    var symbol = Arguments.Text(arguments.Value, "symbol");
                    if (string.IsNullOrWhiteSpace(symbol))
                        return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, "arm 需要一个 symbol。"));

                    // Two directions in one tool on purpose: "above or below" is one decision, and a model that had to
                    // pick the tool name before it could name the price would be making the same choice twice.
                    var above = Arguments.Number(arguments.Value, "above");
                    var below = Arguments.Number(arguments.Value, "below");
                    if (above is null && below is null)
                        return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                            "arm 需要 above 或 below 之一（价格穿过这个数就提醒）。"));

                    var armed = await owner.Desk.ArmAlertAsync(symbol, above is not null ? PriceAlert.Above : PriceAlert.Below,
                        (decimal)(above ?? below)!, sessionId, TradingTools.Actor(sessionId),
                        Arguments.Text(arguments.Value, "note"), cancellationToken).ConfigureAwait(false);
                    if (!armed.Ok || armed.Value is null) return Result<SessionToolResult>.Failure(armed.Error!);

                    return Result<SessionToolResult>.Success(new SessionToolResult(
                        $"设好了：{armed.Value.Describe()}（线 {armed.Value.Id}）。一次性的：响了就失效，要接着盯再设一条。\n"
                        + "触发时你会被叫醒，消息里有现价；要它现在就比对一次，调 trading_alert_check。"));
                }

                case "list":
                {
                    var read = await owner.Alerts.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (!read.Ok || read.Value is null) return Result<SessionToolResult>.Failure(read.Error!);
                    if (read.Value.Alerts.Count == 0)
                        return Result<SessionToolResult>.Success(new SessionToolResult("现在一条价格线也没有。"));

                    var text = new StringBuilder();
                    foreach (var alert in read.Value.Alerts.Reverse())
                    {
                        text.Append(alert.IsArmed ? "○ " : "● ").Append(alert.Id).Append(' ').Append(alert.Describe());
                        if (!alert.IsArmed && alert.FiredPriceUsd is { } firedAt)
                            text.Append($" — 已触发（现价 {TradingDesk.Usd(firedAt)}");
                        if (!alert.IsArmed && alert.FiredAt is { } at)
                            text.Append($"，{at.ToLocalTime():yyyy-MM-dd HH:mm}）");
                        else if (!alert.IsArmed) text.Append('）');
                        if (alert.Note is { Length: > 0 } note) text.Append($" · {note}");
                        text.Append('\n');
                    }
                    return Result<SessionToolResult>.Success(new SessionToolResult(text.ToString().TrimEnd()));
                }

                case "clear":
                {
                    var id = Arguments.Text(arguments.Value, "id");
                    var symbol = Arguments.Text(arguments.Value, "symbol");
                    var all = arguments.Value.TryGetProperty("all", out var flag) && flag.ValueKind == JsonValueKind.True;
                    if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(symbol) && !all)
                        return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                            "clear 要表明清哪些：给 id、给 symbol，或者 all: true（全部）。"));

                    var cleared = await owner.Alerts.MutateAsync(book =>
                    {
                        var keep = book.Alerts.Where(alert =>
                            !(all ||
                              (id is { Length: > 0 } wanted && string.Equals(alert.Id, wanted, StringComparison.Ordinal)) ||
                              (symbol is { Length: > 0 } named &&
                               string.Equals(alert.Symbol, TradingUniverse.Normalise(named), StringComparison.Ordinal)))).ToArray();
                        return keep.Length == book.Alerts.Count
                            ? Result<AlertBook>.Failure(new(ErrorCode.Invalid, "没有匹配的价格线，什么都没清。"))
                            : Result<AlertBook>.Success(book with { Alerts = keep });
                    }, cancellationToken).ConfigureAwait(false);
                    if (!cleared.Ok) return Result<SessionToolResult>.Failure(cleared.Error!);

                    return Result<SessionToolResult>.Success(new SessionToolResult(
                        $"清掉了。还剩 {cleared.Value!.Alerts.Count} 条（其中 {cleared.Value.Armed.Count} 条在等）。"));
                }

                default:
                    return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, "op 只能是 arm / list / clear。"));
            }
        }
    }

    private sealed class AlertCheckTool(TradingTools owner, string sessionId) : ISessionTool
    {
        public string Name => AlertCheckToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            var force = arguments is { } given && given.TryGetProperty("refresh", out var refresh) &&
                        refresh.ValueKind == JsonValueKind.True;

            var evaluated = await owner.Desk.CheckAlertsAsync(force, cancellationToken).ConfigureAwait(false);
            if (!evaluated.Ok || evaluated.Value is null) return Result<SessionToolResult>.Failure(evaluated.Error!);

            if (evaluated.Value.Count == 0)
                return Result<SessionToolResult>.Success(new SessionToolResult(
                    "没有触发。（设过线的话，它们还在等；价格没穿过门槛。）"));

            // The arming Session is woken by the watcher — except this one, which is already awake and reading this.
            await owner.Watcher.WakeAsync(evaluated.Value, sessionId, cancellationToken).ConfigureAwait(false);

            var text = new StringBuilder();
            foreach (var hit in evaluated.Value)
            {
                text.Append(hit.Alert.Symbol).Append(" 现价 ").Append(TradingDesk.Usd(hit.Quote.Close))
                    .Append("，穿过了 ").Append(hit.Alert.Describe());
                if (hit.Quote.AgeSeconds > 0) text.Append($"（这个价是 {hit.Quote.AgeSeconds} 秒前取的）");
                if (hit.Alert.Note is { Length: > 0 } note) text.Append($" · 当时记的是：{note}");
                text.Append('\n');
            }
            text.Append("这些线都标成 fired 了，一次性的。要接着盯就重新设一条。");
            return Result<SessionToolResult>.Success(new SessionToolResult(text.ToString()));
        }
    }

    private sealed class BillTool(TradingTools owner) : ISessionTool
    {
        public string Name => BillToolName;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call,
            CancellationToken cancellationToken)
        {
            var arguments = Arguments.Parse(call.ArgumentsJson);
            var limit = (int)Math.Clamp(Arguments.Number(arguments ?? default, "limit") ?? 20, 1, 200);

            var read = await owner.Ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!read.Ok || read.Value is null) return Result<SessionToolResult>.Failure(read.Error!);
            if (read.Value.Entries.Count == 0)
                return Result<SessionToolResult>.Success(new SessionToolResult("流水是空的：还没有换过钱，也没有买卖过。"));

            var lines = new StringBuilder();
            foreach (var entry in read.Value.Entries.Reverse().Take(limit))
            {
                lines.Append(entry.Kind switch
                {
                    "buy" => $"买入 {entry.Symbol} {entry.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} @ {TradingDesk.Usd(entry.PriceUsd)}",
                    "sell" => $"卖出 {entry.Symbol} {entry.Quantity.ToString("0.####", CultureInfo.InvariantCulture)} @ {TradingDesk.Usd(entry.PriceUsd)}",
                    "deposit" => $"存 {entry.Quantity} 枚硬币",
                    "redeem" => $"换回 {entry.Quantity} 枚硬币",
                    _ => entry.Kind
                });
                lines.Append($" · 之后现金 {TradingDesk.Usd(entry.CashUsd)}");
                if (entry.Note is { Length: > 0 } note) lines.Append($" · {note}");
                lines.Append('\n');
            }
            return Result<SessionToolResult>.Success(new SessionToolResult(lines.ToString().TrimEnd()));
        }
    }

    /// <summary>
    /// The symbol-and-quantity pair both trading tools need, refused in one place so they cannot drift into disagreeing
    /// about what "0" means.
    /// </summary>
    private static class Trade
    {
        /// <summary>Null when the pair is usable; the refusal otherwise.</summary>
        public static Result<SessionToolResult>? Pick(ModelToolCall call, out string? symbol, out decimal quantity)
        {
            symbol = null;
            quantity = 0m;

            var arguments = Arguments.Parse(call.ArgumentsJson);
            if (arguments is null)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    $"{call.Name} 需要 symbol 和 quantity 两个参数的 JSON 对象。"));

            symbol = Arguments.Text(arguments.Value, "symbol");
            quantity = (decimal)(Arguments.Number(arguments.Value, "quantity") ?? 0d);
            if (string.IsNullOrWhiteSpace(symbol))
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, "需要一个 symbol（比如 AAPL）。"));
            if (quantity <= 0m)
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid,
                    $"quantity 得大于 0（收到 {quantity.ToString(CultureInfo.InvariantCulture)}）。"));
            return null;
        }
    }

    /// <summary>
    /// The little bit of JSON a tool needs. A plugin cannot use the host's argument helpers — they live in the
    /// implementation assembly — so the rules it does share are spelled the same way: a missing or mistyped argument is
    /// a failure with a sentence, never a default.
    /// </summary>
    private static class Arguments
    {
        public static JsonElement? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    ? document.RootElement.Clone()
                    : null;
            }
            catch (JsonException) { return null; }
        }

        public static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        public static double? Number(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var number)
                ? number
                : null;
    }
}
