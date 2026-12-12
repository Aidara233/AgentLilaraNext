using System.Globalization;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>What the account is worth right now, split into the part that is cash and the part that is not.</summary>
public sealed record AccountView(
    decimal CashUsd,
    IReadOnlyList<HoldingView> Holdings,
    decimal MarketValueUsd,
    decimal CostBasisUsd,
    decimal CommissionUsd,
    long DepositedCoins,
    long RedeemedCoins)
{
    public decimal EquityUsd => CashUsd + MarketValueUsd;

    /// <summary>
    /// What was put in and never taken back out — the baseline profit is measured against. Measuring against the
    /// current balance instead would make a deposit look like a gain and a redeem look like a loss.
    /// </summary>
    public decimal NetDepositedUsd => (DepositedCoins - RedeemedCoins) * TradingDesk.UsdPerCoin;

    /// <summary>Net of every commission the account has ever paid, in both directions.</summary>
    public decimal ProfitUsd => EquityUsd - NetDepositedUsd;

    public decimal ProfitPercent => NetDepositedUsd == 0m ? 0m : ProfitUsd / NetDepositedUsd * 100m;
}

/// <summary>One holding, priced: what it cost, what it is worth, and the difference.</summary>
/// <param name="Priced">
/// Whether <paramref name="LastUsd"/> is a quote or the average cost standing in for one. Kept because the two must not
/// look alike: a holding shown at its cost reads as "flat today", which is a fact about the book rather than about the
/// market. A long book is priced a look at a time, so some holdings are legitimately unpriced at any given moment.
/// </param>
public sealed record HoldingView(
    string Symbol,
    decimal Quantity,
    decimal AvgCostUsd,
    decimal LastUsd,
    MarketQuote Quote,
    bool Priced = true)
{
    public decimal CostUsd => Quantity * AvgCostUsd;
    public decimal ValueUsd => Quantity * LastUsd;
    public decimal ProfitUsd => ValueUsd - CostUsd;
    public decimal ProfitPercent => CostUsd == 0m ? 0m : ProfitUsd / CostUsd * 100m;
}

/// <summary>
/// The paper desk: the arithmetic of buying, selling and converting, and nothing else.
///
/// <b>The two money rules, in order, because the order is the whole safety argument.</b>
/// <list type="number">
/// <item><b>Coins leave before dollars arrive</b> (deposit) and <b>dollars leave before coins arrive</b> (redeem). The
/// two documents cannot be written in one transaction, so a crash between them has to fail in the direction that does
/// not print money. Both orders above lose value on a crash instead of creating it; the HTTP-shaped failure (a write
/// that returns an error) is compensated on the spot by a refund line, so the bill explains it.</item>
/// <item><b>Every fee is charged in cash, at both sides.</b> The spread is applied to the price (buy at the ask, sell
/// at the bid) and the commission on top — so a round trip at an unchanged quote loses exactly what the two of them
/// cost, which is the thing a paper account exists to teach.</item>
/// </list>
///
/// <b>What is deliberately missing.</b> No shorting, no leverage, no limit orders, no partial fills, no intraday
/// simulation: an order is filled at the last close the provider will tell us about, immediately, and the entry says
/// which price and which timestamp that was. Anything longer than that would be pretending to know what happened
/// between two quotes.
/// </summary>
public sealed class TradingDesk(TradingLedger ledger, UniverseStore universe, TradingMarket market,
    ICoinWallet wallet, AlertStore alerts, TradeSettingsHolder settings, TimeProvider? time = null)
{
    /// <summary>
    /// The rate. One coin is a thousand dollars — coins are few (a deployment holds a handful) and a paper account that
    /// started at eleven dollars could not buy one share of anything, so the scale is what makes the game playable
    /// rather than what makes it realistic.
    /// </summary>
    public const decimal UsdPerCoin = 1000m;

    /// <summary>Commission on each side, in basis points of the notional. 10 bps = 0.10%.</summary>
    public const int CommissionBps = 10;

    /// <summary>
    /// Half-spread in basis points, applied in the direction that costs the caller: buys pay above the quote, sells
    /// receive below it. 5 bps = 0.05%.
    /// </summary>
    public const int SpreadBps = 5;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static string Usd(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Buys dollars with coins: integer coins in, dollars out, one conversion line in the history.</summary>
    public async ValueTask<Result<TradingState>> DepositAsync(long coins, string actor, string? callKey,
        CancellationToken cancellationToken)
    {
        if (coins <= 0)
            return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                $"要存多少硬币？得是正整数（收到 {coins}）。一枚硬币换 {Usd(UsdPerCoin)} 美元。"));

        // Coins out first. If the account write then fails we refund the coins, so the pair is either both or neither
        // from the caller's point of view; a crash in between costs coins, and never mints them.
        var spent = await wallet.DebitAsync(coins, "trade:deposit", actor, cancellationToken).ConfigureAwait(false);
        if (!spent.Ok)
            return Result<TradingState>.Failure(spent.Error ?? new(ErrorCode.Unavailable, "硬币没有扣成功。"));

        var added = coins * UsdPerCoin;
        var written = await ledger.MutateAsync(callKey, state =>
        {
            var next = state with { CashUsd = state.CashUsd + added, DepositedCoins = state.DepositedCoins + coins };
            return Result<TradingState>.Success(
                next.Recording(new TradingEntry(_time.GetUtcNow(), "deposit", "", coins, UsdPerCoin, next.CashUsd,
                    $"存了 {coins} 枚硬币")));
        }, cancellationToken).ConfigureAwait(false);

        if (!written.Ok)
        {
            // Give the coins back. The reason is what the bill will show, so it has to say why, not "refund".
            var back = await wallet.CreditAsync(coins, "trade:refund-deposit", actor, cancellationToken).ConfigureAwait(false);
            return Result<TradingState>.Failure(new(ErrorCode.Unavailable,
                $"账户没写进去，硬币已退回{((back.Ok) ? "" : "失败")}：{written.Error?.Message}", written.Error?.Detail));
        }
        return written;
    }

    /// <summary>
    /// Sells dollars back into coins. Only whole coins: the purse counts in integers, so what cannot buy a whole one
    /// stays on the account as cash rather than disappearing into a remainder nobody can see.
    /// </summary>
    public async ValueTask<Result<TradingState>> RedeemAsync(long coins, string actor, string? callKey,
        CancellationToken cancellationToken)
    {
        if (coins <= 0)
            return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                $"要换回几枚硬币？得是正整数（收到 {coins}）。一枚硬币值 {Usd(UsdPerCoin)} 美元。"));

        var needed = coins * UsdPerCoin;
        var taken = await ledger.MutateAsync(callKey, state =>
        {
            if (state.CashUsd < needed)
                return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                    $"现金不够：要 {Usd(needed)} 美元，账上只有 {Usd(state.CashUsd)}。"
                    + $"（持仓里的钱得先卖掉才算现金。）"));
            var next = state with { CashUsd = state.CashUsd - needed, RedeemedCoins = state.RedeemedCoins + coins };
            return Result<TradingState>.Success(
                next.Recording(new TradingEntry(_time.GetUtcNow(), "redeem", "", coins, UsdPerCoin, next.CashUsd,
                    $"换回 {coins} 枚硬币")));
        }, cancellationToken).ConfigureAwait(false);
        if (!taken.Ok) return taken;

        // Dollars are already gone, so a failure here is a refund of cash, never a free coin.
        var minted = await wallet.CreditAsync(coins, "trade:redeem", actor, cancellationToken).ConfigureAwait(false);
        if (minted.Ok) return taken;

        var restored = await ledger.MutateAsync(null, state => Result<TradingState>.Success(
            state with { CashUsd = state.CashUsd + needed, RedeemedCoins = state.RedeemedCoins - coins }), cancellationToken)
            .ConfigureAwait(false);
        return Result<TradingState>.Failure(new(ErrorCode.Unavailable,
            $"硬币没加上，现金已退回{(restored.Ok ? "" : "失败")}：{minted.Error?.Message}",
            minted.Error?.Detail));
    }

    /// <summary>One market buy at the last close, priced through the spread, commission on top, settled at once.</summary>
    public async ValueTask<Result<TradingState>> BuyAsync(string symbol, decimal quantity, string actor,
        string? callKey, CancellationToken cancellationToken)
    {
        var name = TradingUniverse.Normalise(symbol);
        if (quantity <= 0m)
            return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                $"要买多少股？得大于 0（收到 {quantity.ToString(CultureInfo.InvariantCulture)}）。"));

        var allowed = await universe.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed.Ok || allowed.Value is null)
            return Result<TradingState>.Failure(allowed.Error ?? new(ErrorCode.Unavailable, "读不到股票池。"));
        if (!allowed.Value.Allows(name))
            return Result<TradingState>.Failure(new(ErrorCode.Denied,
                $"{name} 不在可交易的名单里。名单由人工维护，不接受模型自己加："
                + $"现在能买的是 {string.Join("、", allowed.Value.Whitelist)}。"));

        var priced = await QuoteOneAsync(name, cancellationToken).ConfigureAwait(false);
        if (!priced.Ok) return Result<TradingState>.Failure(priced.Error!);

        var quote = priced.Value!;
        var price = Round(quote.Close * (1m + SpreadBps / 10_000m), 4);
        var notional = price * quantity;
        var commission = Round(notional * (CommissionBps / 10_000m), 2);
        var total = notional + commission;

        return await ledger.MutateAsync(callKey, state =>
        {
            if (CooldownOf(state, name) is { } remaining)
                return Result<TradingState>.Failure(new(ErrorCode.Conflict,
                    $"{name} 刚动过，还有 {Math.Ceiling(remaining.TotalSeconds):0} 秒冷却。同一只票的冷却按标的算；"
                    + "换个标的，或者等一下（`wait` 到点再来）。", null, true));
            if (state.CashUsd < total)
                return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                    $"钱不够：这一单要 {Usd(total)} 美元（含佣金 {Usd(commission)}），账上现金 {Usd(state.CashUsd)}。"
                    + $"少 {Usd(total - state.CashUsd)}。先 trading_deposit 把硬币换成美元。"));

            // The basis carries the commission: a lot's cost is what the account actually paid for it, so the profit a
            // later sell reports is net rather than flattering.
            var held = state.Position(name);
            var heldQty = held?.Quantity ?? 0m;
            var heldCost = held?.Cost ?? 0m;
            var newQty = heldQty + quantity;
            var average = (heldCost + notional + commission) / newQty;
            var openedAt = (held?.OpenedAt) ?? _time.GetUtcNow();

            var next = state
                .WithPosition(name, newQty, average, openedAt)
                .Recording(new TradingEntry(_time.GetUtcNow(), "buy", name, quantity, price, state.CashUsd - total,
                    $"佣金 {Usd(commission)} · 报价 {quote.Close.ToString("0.00", CultureInfo.InvariantCulture)}"
                    + (quote.Datetime is null ? "" : $" · {quote.Datetime}")));
            return Result<TradingState>.Success(next.Touched(name, _time.GetUtcNow()) with
            {
                CashUsd = state.CashUsd - total,
                CommissionUsd = state.CommissionUsd + commission
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One market sell of what is actually held, at the bid. Proceeds are cash; the coin only comes back on a redeem.</summary>
    public async ValueTask<Result<TradingState>> SellAsync(string symbol, decimal quantity, string actor,
        string? callKey, CancellationToken cancellationToken)
    {
        var name = TradingUniverse.Normalise(symbol);
        if (quantity <= 0m)
            return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                $"要卖多少股？得大于 0（收到 {quantity.ToString(CultureInfo.InvariantCulture)}）。"));

        var priced = await QuoteOneAsync(name, cancellationToken).ConfigureAwait(false);
        if (!priced.Ok) return Result<TradingState>.Failure(priced.Error!);

        var quote = priced.Value!;
        var price = Round(quote.Close * (1m - SpreadBps / 10_000m), 4);

        return await ledger.MutateAsync(callKey, state =>
        {
            if (CooldownOf(state, name) is { } cooling)
                return Result<TradingState>.Failure(new(ErrorCode.Conflict,
                    $"{name} 刚动过，还有 {Math.Ceiling(cooling.TotalSeconds):0} 秒冷却。同一只票的冷却按标的算；"
                    + "换个标的，或者等一下（`wait` 到点再来）。", null, true));

            var held = state.Position(name);
            if (held is null || held.Quantity < quantity)
                return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                    $"手上只有 {((held is null) ? "0" : held.Quantity.ToString("0.####", CultureInfo.InvariantCulture))} 股 {name}，"
                    + $"卖不了 {quantity.ToString("0.####", CultureInfo.InvariantCulture)} 股。"));

            var notional = price * quantity;
            var commission = Round(notional * (CommissionBps / 10_000m), 2);
            var proceeds = notional - commission;
            var remaining = held.Quantity - quantity;

            // Selling does not rewrite the average cost of what stays: the surviving shares cost what they cost.
            var next = state
                .WithPosition(name, remaining, held.AvgCostUsd, held.OpenedAt)
                .Recording(new TradingEntry(_time.GetUtcNow(), "sell", name, quantity, price, state.CashUsd + proceeds,
                    $"佣金 {Usd(commission)} · 报价 {quote.Close.ToString("0.00", CultureInfo.InvariantCulture)}"
                    + (quote.Datetime is null ? "" : $" · {quote.Datetime}")));
            return Result<TradingState>.Success(next.Touched(name, _time.GetUtcNow()) with
            {
                CashUsd = state.CashUsd + proceeds,
                CommissionUsd = state.CommissionUsd + commission
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How much of this symbol's cooldown is left, or null when it is free to trade. Null rather than zero because
    /// "no cooldown configured" and "cooldown expired" must not be the same value to the caller that refuses on it.
    /// </summary>
    private TimeSpan? CooldownOf(TradingState state, string symbol)
    {
        var length = settings.Current.Cooldown;
        if (length <= TimeSpan.Zero) return null;
        if (state.LastTradeOf(symbol) is not { } last) return null;
        var elapsed = _time.GetUtcNow() - last;
        return elapsed >= length ? null : length - elapsed;
    }

    /// <summary>One price line's firing, with the price that fired it — the answer needs both to be useful.</summary>
    public sealed record AlertHit(PriceAlert Alert, MarketQuote Quote);

    /// <summary>
    /// Compares every armed line against one price pull, marks what crossed, and answers with what fired.
    ///
    /// <b>One pull, not one per line.</b> Ten lines on three symbols is three credits, not ten — the same reason the
    /// whitelist is priced in one request. A line whose symbol could not be priced stays armed and is reported as
    /// unmeasured rather than silently treated as "did not cross".
    /// </summary>
    public async ValueTask<Result<IReadOnlyList<AlertHit>>> CheckAlertsAsync(bool force,
        CancellationToken cancellationToken)
    {
        var book = await alerts.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!book.Ok || book.Value is null)
            return Result<IReadOnlyList<AlertHit>>.Failure(book.Error ?? new(ErrorCode.Unavailable, "读不到价格线。"));
        var armed = book.Value.Armed;
        if (armed.Count == 0) return Result<IReadOnlyList<AlertHit>>.Success([]);

        // Every armed line is compared against one pull, so the distinct symbols behind them have to fit inside one look's
        // budget. Refused rather than sliced: a line this check quietly skipped is a line that never fires, and "the alert
        // did not go off" is the worst possible shape for this feature to fail in.
        var look = market.PlanLook([.. armed.Select(alert => alert.Symbol)]);
        if (look.IsPartial)
            return Result<IReadOnlyList<AlertHit>>.Failure(new(ErrorCode.Invalid,
                $"在等的 {armed.Count} 条线涉及 {look.Priced.Count + look.Deferred.Count} 个标的，超过一次拉取的预算"
                + $"（{market.PullBudget} 个）。先清掉几条，或者在 trading.config.set 里把 maxSymbolsPerPull 调大"
                + "（行情按标的计费，免费档一分钟 8 credits）。"));

        var priced = await market.QuotesAsync(look.Priced, cancellationToken, force)
            .ConfigureAwait(false);
        if (!priced.Ok || priced.Value is null) return Result<IReadOnlyList<AlertHit>>.Failure(priced.Error!);

        var hits = new List<AlertHit>();
        foreach (var alert in armed)
        {
            if (!priced.Value.TryGetValue(alert.Symbol, out var quote)) continue;
            if (alert.HasCrossed(quote.Close)) hits.Add(new AlertHit(alert, quote));
        }
        if (hits.Count == 0) return Result<IReadOnlyList<AlertHit>>.Success([]);

        // Fired lines are marked inside the transaction, so two checkers racing cannot both wake the same Session for
        // the same crossing — the second one reads a book where the line is already fired.
        var fired = hits.Select(hit => hit.Alert.Id).ToHashSet(StringComparer.Ordinal);
        var marked = await alerts.MutateAsync(current =>
        {
            var stamped = current.Alerts.Select(alert => fired.Contains(alert.Id) && alert.IsArmed
                ? alert with
                {
                    State = PriceAlert.Fired,
                    FiredAt = _time.GetUtcNow(),
                    FiredPriceUsd = hits.First(hit => hit.Alert.Id == alert.Id).Quote.Close
                }
                : alert).ToArray();
            return Result<AlertBook>.Success(current with { Alerts = stamped });
        }, cancellationToken).ConfigureAwait(false);
        if (!marked.Ok) return Result<IReadOnlyList<AlertHit>>.Failure(marked.Error!);

        return Result<IReadOnlyList<AlertHit>>.Success(hits);
    }

    /// <summary>Arms one line. Refused when it is already true: a line that fires the moment it is written is a line
    /// that wakes somebody for something they already knew.</summary>
    public async ValueTask<Result<PriceAlert>> ArmAlertAsync(string symbol, string op, decimal priceUsd,
        string? sessionId, string? createdBy, string? note, CancellationToken cancellationToken)
    {
        var name = TradingUniverse.Normalise(symbol);
        if (name.Length == 0) return Result<PriceAlert>.Failure(new(ErrorCode.Invalid, "要提醒哪只票？给一个 symbol。"));
        if (priceUsd <= 0m)
            return Result<PriceAlert>.Failure(new(ErrorCode.Invalid,
                $"门槛价得大于 0（收到 {priceUsd.ToString(CultureInfo.InvariantCulture)}）。"));
        if (!string.Equals(op, PriceAlert.Above, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(op, PriceAlert.Below, StringComparison.OrdinalIgnoreCase))
            return Result<PriceAlert>.Failure(new(ErrorCode.Invalid, "op 只能是 above 或 below。"));

        var normalized = string.Equals(op, PriceAlert.Above, StringComparison.OrdinalIgnoreCase)
            ? PriceAlert.Above
            : PriceAlert.Below;

        var priced = await market.QuotesAsync([name], cancellationToken).ConfigureAwait(false);
        if (!priced.Ok || priced.Value is null) return Result<PriceAlert>.Failure(priced.Error!);
        if (!priced.Value.TryGetValue(name, out var quote))
            return Result<PriceAlert>.Failure(new(ErrorCode.Invalid,
                $"行情源不认识 {name}（或这个计划不覆盖它），这条线会永远量不到。",
                "先把票加进白名单，或者换一只"));

        var alert = new PriceAlert(Guid.NewGuid().ToString("N")[..8], name, normalized, Round(priceUsd, 4),
            PriceAlert.Armed, _time.GetUtcNow(), sessionId, createdBy, note);
        if (alert.HasCrossed(quote.Close))
            return Result<PriceAlert>.Failure(new(ErrorCode.Invalid,
                $"{alert.Describe()} 现在就已经成立（现价 {Usd(quote.Close)}）。这条线不会触发，因为它不需要等。"));

        var written = await alerts.MutateAsync(current =>
            current.Alerts.Count >= AlertBook.Capacity
                ? Result<AlertBook>.Failure(new(ErrorCode.Invalid,
                    $"价格线满了（{AlertBook.Capacity} 条）。先清掉几条再设。"))
                : Result<AlertBook>.Success(current with { Alerts = [.. current.Alerts, alert] }),
            cancellationToken).ConfigureAwait(false);
        return written.Ok ? Result<PriceAlert>.Success(alert) : Result<PriceAlert>.Failure(written.Error!);
    }

    /// <summary>The account with prices. <paramref name="live"/> false is the per-round read: it uses only what is already cached
    /// and never reaches the far side, because a floating line is re-rendered and must not spend anything.
    /// </summary>
    public async ValueTask<Result<AccountView>> StatusAsync(bool live, CancellationToken cancellationToken)
    {
        var read = await ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.Ok || read.Value is null)
            return Result<AccountView>.Failure(read.Error ?? new(ErrorCode.Unavailable, "读不到模拟盘账户。"));

        var state = read.Value;
        if (state.Positions.Count == 0)
            return Result<AccountView>.Success(new AccountView(state.CashUsd, [], 0m, 0m, state.CommissionUsd,
                state.DepositedCoins, state.RedeemedCoins));

        var quotes = new Dictionary<string, MarketQuote>(StringComparer.Ordinal);
        // Whatever is already cached is reported, whatever `live` says: the budget limits what this call *fetches*,
        // never what it may repeat. A cache hit spends nothing, so a long book still shows every price it already has.
        foreach (var position in state.Positions)
            if (market.TryCached(position.Symbol, out var cached)) quotes[position.Symbol] = cached;

        if (live)
        {
            // A look's worth at a time, for the same reason the whitelist is read in slices: credits are per symbol, and
            // an over-budget batch is refused as a whole rather than answered in parts. Rotation is cheap here — the
            // names this look skips are the ones the cache has by the next one.
            var plan = market.PlanLook([.. state.Positions.Select(position => position.Symbol)]);
            var pulled = await market.QuotesAsync(plan.Priced, cancellationToken).ConfigureAwait(false);
            if (pulled.Ok && pulled.Value is not null)
                foreach (var (symbol, quote) in pulled.Value) quotes[symbol] = quote;
        }

        var holdings = new List<HoldingView>(state.Positions.Count);
        foreach (var position in state.Positions)
        {
            // A missing quote is not a zero: the holding is reported at its own average cost (so it contributes no
            // invented profit) and the status line says the price was unavailable.
            var quoted = quotes.TryGetValue(position.Symbol, out var earlier) ? earlier : null;
            var quote = quoted ?? new MarketQuote(position.Symbol, position.AvgCostUsd, null, null, MarketOpen: null);
            holdings.Add(new HoldingView(position.Symbol, position.Quantity, position.AvgCostUsd,
                quote.Close, quote, quoted is not null));
        }

        var value = holdings.Sum(holding => holding.ValueUsd);
        return Result<AccountView>.Success(new AccountView(state.CashUsd, holdings, value,
            holdings.Sum(holding => holding.CostUsd), state.CommissionUsd, state.DepositedCoins, state.RedeemedCoins));
    }

    private async ValueTask<Result<MarketQuote>> QuoteOneAsync(string name, CancellationToken cancellationToken)
    {
        var priced = await market.QuotesAsync([name], cancellationToken).ConfigureAwait(false);
        if (!priced.Ok || priced.Value is null)
            return Result<MarketQuote>.Failure(priced.Error ?? new(ErrorCode.Unavailable, "行情源没有回话。"));
        if (priced.Value.TryGetValue(name, out var quote)) return Result<MarketQuote>.Success(quote);

        var refused = priced.Value is TradingMarket.QuoteSet set && set.Refused.Count > 0
            ? $"行情源不认识 {name}（或这个计划不覆盖它）。"
            : $"行情源没有给 {name} 报价。";
        return Result<MarketQuote>.Failure(new(ErrorCode.Invalid, refused));
    }

    private static decimal Round(decimal value, int digits) =>
        Math.Round(value, digits, MidpointRounding.AwayFromZero);
}
