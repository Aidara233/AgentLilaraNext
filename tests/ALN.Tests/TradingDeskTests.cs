using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ALN.Contracts;
using Aln.Trading;
using ALN.Contracts.Sessions;

namespace ALN.Tests;

/// <summary>
/// The paper desk, with both of its neighbours faked: a market that answers with canned JSON and a purse that says how
/// many coins there are. Nothing here touches a network or Lilara's real wallet — and the arithmetic that decides how
/// much money the account has is exactly the part a test can pin down.
/// </summary>
public sealed class TradingDeskTests
{
    /// <summary>Everything a test might need to poke at, built once so the arrangement is not repeated per test.</summary>
    private sealed record Fixture(TradingDesk Desk, TradingLedger Ledger, UniverseStore Universe, TradingMarket Market,
        FakeMarket Net, FakePurse Purse, MemoryState Store, AlertStore Alerts, TradeSettingsHolder Settings, TestClock Clock);

    /// <summary>Two coins, a thousand dollars each, and one name on the whitelist at a hundred dollars.</summary>
    private static async Task<(TradingDesk Desk, TradingLedger Ledger, UniverseStore Universe,
        FakeMarket Net, FakePurse Purse, MemoryState Store)> BuildAsync(decimal price = 100m, long coins = 10,
        params string[] whitelist)
    {
        var fixture = await BuildFixture(price, coins, whitelist: whitelist);
        return (fixture.Desk, fixture.Ledger, fixture.Universe, fixture.Net, fixture.Purse, fixture.Store);
    }

    private static async Task<Fixture> BuildFixture(decimal price = 100m, long coins = 10, bool marketOpen = false,
        TradeSettings? settings = null, string[]? whitelist = null)
    {
        var store = new MemoryState();
        var atomic = new PassThroughAtomic();
        var clock = new TestClock();
        // The real market object over a fake far side: the parsing, the cache and the lifetime rule are part of what the
        // desk relies on, and faking them away would leave the JSON shapes untested.
        var net = new FakeMarket(price, marketOpen);
        var holder = new TradeSettingsHolder(settings ?? TradeSettings.Default);
        var market = new TradingMarket(net, holder, clock);
        var purse = new FakePurse(coins);
        var ledger = new TradingLedger(store, atomic, NullSignalLog.Instance);
        var universe = new UniverseStore(store, atomic);
        var alerts = new AlertStore(store, atomic);
        // An empty array is what `params` hands over when a caller passes nothing: "no preference", not "no names".
        var names = whitelist is { Length: > 0 } ? whitelist : ["AAPL"];
        await universe.MutateAsync(pool => Result<TradingUniverse>.Success(pool with { Whitelist = [.. names] }),
            CancellationToken.None);

        var desk = new TradingDesk(ledger, universe, market, purse, alerts, holder, clock);
        return new Fixture(desk, ledger, universe, market, net, purse, store, alerts, holder, clock);
    }

    [Fact]
    public async Task A_deposit_turns_whole_coins_into_thousands_of_dollars()
    {
        var (desk, ledger, _, _, purse, _) = await BuildAsync();

        var deposited = await desk.DepositAsync(2, "model:s-1", "call-1", default);

        Assert.True(deposited.Ok, deposited.Error?.Message);
        Assert.Equal(2000m, deposited.Value!.CashUsd);
        Assert.Equal(2, deposited.Value.DepositedCoins);
        // The coins left the real purse with a reason, so Lilara's own bill can explain where they went.
        Assert.Equal(8, purse.Balance);
        Assert.Contains(purse.Movements, move => move is { Delta: -2, Reason: "trade:deposit", Actor: "model:s-1" });
    }

    [Fact]
    public async Task A_deposit_that_is_not_a_whole_positive_number_is_refused()
    {
        var (desk, _, _, _, purse, _) = await BuildAsync();

        Assert.False((await desk.DepositAsync(0, "model:s-1", null, default)).Ok);
        Assert.False((await desk.DepositAsync(-3, "model:s-1", null, default)).Ok);
        // Nothing was taken from the purse for a refusal: the balance is still what it was.
        Assert.Equal(10, purse.Balance);
        Assert.Empty(purse.Movements);
    }

    [Fact]
    public async Task A_deposit_the_purse_cannot_afford_leaves_the_account_alone()
    {
        var (desk, ledger, _, _, purse, _) = await BuildAsync(coins: 3);

        var refused = await desk.DepositAsync(5, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Equal(3, purse.Balance);
        Assert.Equal(0m, (await ledger.ReadAsync(default)).Value!.CashUsd);
    }

    [Fact]
    public async Task A_buy_charges_the_spread_and_the_commission_into_the_cost_basis()
    {
        var (desk, ledger, _, _, purse, _) = await BuildAsync();
        Assert.True((await desk.DepositAsync(2, "model:s-1", "call-1", default)).Ok);

        var bought = await desk.BuyAsync("AAPL", 2m, "model:s-1", "call-2", default);

        Assert.True(bought.Ok, bought.Error?.Message);
        var state = bought.Value!;
        // 100.00 quote → 100.05 paid (5 bps) → 200.10 notional → 0.20 commission → 200.30 total.
        Assert.Equal(1799.70m, state.CashUsd);
        var position = state.Position("AAPL")!;
        Assert.Equal(2m, position.Quantity);
        Assert.Equal(100.15m, position.AvgCostUsd);
        Assert.Equal(0.20m, state.CommissionUsd);
        // The trade itself moved no coins at all: the account's dollars are not Lilara's purse.
        Assert.Equal(2, state.DepositedCoins);
        Assert.Equal(8, purse.Balance);
    }

    [Fact]
    public async Task A_buy_outside_the_whitelist_is_refused_and_says_what_is_allowed()
    {
        var (desk, _, _, market, _, _) = await BuildAsync();

        var refused = await desk.BuyAsync("TSLA", 1m, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Contains("不在可交易的名单里", refused.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("AAPL", refused.Error!.Message, StringComparison.Ordinal);
        // And it refused before asking the market anything: a name off the list is not worth a credit.
        Assert.Empty(market.Paths);
    }

    [Fact]
    public async Task The_starting_list_is_written_once_and_never_pushed_back()
    {
        // A store of its own: the trading fixture already writes a whitelist, and this test is about the state *before*
        // any write ever happened.
        var universe = new UniverseStore(new MemoryState(), new PassThroughAtomic());
        var fresh = await universe.ReadAsync(default);
        Assert.True(fresh.Value!.IsUntouched);
        Assert.Empty(fresh.Value.Whitelist);

        var seeded = await universe.MutateAsync(current => Result<TradingUniverse>.Success(
            current with { Whitelist = [.. TradingUniverse.SeedNames] }), default);
        Assert.True(seeded.Ok, seeded.Error?.Message);
        Assert.Equal(TradingUniverse.SeedNames, seeded.Value!.Whitelist);
        Assert.False(seeded.Value.IsUntouched);

        // An operator clearing the list is a decision, not an empty document: the default must not come back.
        var cleared = await universe.MutateAsync(
            current => Result<TradingUniverse>.Success(current with { Whitelist = [] }), default);
        Assert.True(cleared.Ok, cleared.Error?.Message);
        Assert.Empty(cleared.Value!.Whitelist);
        Assert.False(cleared.Value.IsUntouched);
    }

    [Fact]
    public async Task A_whitelist_is_not_cut_off_at_eight_any_more()
    {
        var fixture = await BuildFixture();
        // Twelve names. The old ceiling was eight, and the trim lived in the document's own canonical form — so writing
        // twelve and reading twelve back is what says the limit is gone, rather than merely no longer checked in one verb.
        var names = new[] { "AAPL", "SPY", "MSFT", "NVDA", "AMZN", "GOOGL", "META", "TSLA", "JPM", "V", "UNH", "XOM" };

        var grown = await fixture.Universe.MutateAsync(
            pool => Result<TradingUniverse>.Success(pool with { Whitelist = [.. names] }), default);

        Assert.True(grown.Ok, grown.Error?.Message);
        Assert.Equal(names, grown.Value!.Whitelist);
        Assert.Equal(names, (await fixture.Universe.ReadAsync(default)).Value!.Whitelist);
    }

    [Fact]
    public async Task One_look_stops_at_its_budget_and_the_next_look_continues()
    {
        var fixture = await BuildFixture();
        var names = Enumerable.Range(1, 12).Select(index => $"S{index}").ToArray();
        var budget = TradeSettings.Default.PullBudget;
        Assert.True(budget < names.Length, "这个测试要一个比一次拉取更长的名单。");

        var first = fixture.Market.PlanLook(names);
        Assert.Equal(names[..budget], first.Priced);
        Assert.Equal(names[budget..], first.Deferred);

        // The next look does not start at the top again: the tail is read next, and the rotation wraps around.
        var second = fixture.Market.PlanLook(names);
        var expected = Enumerable.Range(0, budget).Select(offset => names[(budget + offset) % names.Length]).ToArray();
        Assert.Equal(expected, second.Priced);

        // Three looks of eight cover all twelve, so nothing on a long list is unreachable through the rotation.
        var seen = first.Priced.Concat(second.Priced).Concat(fixture.Market.PlanLook(names).Priced)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(names.Length, seen.Count);
    }

    [Fact]
    public async Task A_book_longer_than_one_look_says_which_holding_it_could_not_price()
    {
        // A budget of one and a ten-second cache: both holdings are priced by their own buy, then the cache goes stale
        // and every status call can only refresh one of them.
        var fixture = await BuildFixture(settings: new TradeSettings(QuoteTtlClosedSeconds: 10, MaxSymbolsPerPull: 1),
            whitelist: ["AAPL", "SPY"]);
        var desk = fixture.Desk;
        Assert.True((await desk.DepositAsync(2, "model:s-1", "call-1", default)).Ok);
        Assert.True((await desk.BuyAsync("AAPL", 1m, "model:s-1", "call-2", default)).Ok);
        Assert.True((await desk.BuyAsync("SPY", 1m, "model:s-1", "call-3", default)).Ok);

        fixture.Clock.Advance(TimeSpan.FromSeconds(11));
        var first = await desk.StatusAsync(live: true, default);
        Assert.True(first.Ok, first.Error?.Message);
        Assert.Equal(1, first.Value!.Holdings.Count(holding => holding.Priced));

        // Unpriced is not flat: it is shown at its own cost and labelled, so nobody reads a cache miss as a quiet day.
        var unpriced = Assert.Single(first.Value!.Holdings, holding => !holding.Priced);
        Assert.Equal(unpriced.AvgCostUsd, unpriced.LastUsd);

        // The next call rotates onto the one it skipped, so a book is priced completely over a couple of rounds.
        var second = await desk.StatusAsync(live: true, default);
        Assert.Contains(second.Value!.Holdings, holding => holding.Symbol == unpriced.Symbol && holding.Priced);
    }

    [Fact]
    public async Task A_buy_without_cash_is_refused_with_the_shortfall()
    {
        var (desk, _, _, _, _, _) = await BuildAsync();

        var refused = await desk.BuyAsync("AAPL", 1m, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Contains("钱不够", refused.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("少", refused.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Selling_more_than_is_held_is_refused()
    {
        var fixture = await BuildFixture();
        var desk = fixture.Desk;
        Assert.True((await desk.DepositAsync(1, "model:s-1", null, default)).Ok);
        Assert.True((await desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);
        // Past the cooldown, so the thing being refused is the quantity and not the clock.
        fixture.Clock.Advance(TimeSpan.FromSeconds(61));

        var refused = await desk.SellAsync("AAPL", 2m, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Contains("卖不了", refused.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_round_trip_at_an_unchanged_quote_loses_exactly_the_fees()
    {
        var fixture = await BuildFixture();
        var desk = fixture.Desk;
        Assert.True((await desk.DepositAsync(2, "model:s-1", null, default)).Ok);
        Assert.True((await desk.BuyAsync("AAPL", 2m, "model:s-1", null, default)).Ok);
        // The round trip is what loses the fees, so the cooldown must not be what this test measures.
        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True((await desk.SellAsync("AAPL", 2m, "model:s-1", null, default)).Ok);

        var status = await desk.StatusAsync(live: false, default);
        Assert.True(status.Ok);
        // 2000.00 in → buy 200.30 → sell 199.70 → 1999.40. The 0.60 is two half-spreads (0.30) plus two commissions (0.60
        // … not quite: 0.10 each side on a 200 notional, rounded to cents). The point of the assertion is that a flat
        // round trip is a loss, not a no-op.
        Assert.Equal(1999.40m, status.Value!.EquityUsd);
        Assert.Equal(-0.60m, status.Value.ProfitUsd);
        Assert.Empty((await desk.StatusAsync(live: false, default)).Value!.Holdings);
    }

    [Fact]
    public async Task Fractions_survive_the_arithmetic()
    {
        var (desk, _, _, _, _, _) = await BuildAsync(price: 338.65m);
        Assert.True((await desk.DepositAsync(1, "model:s-1", null, default)).Ok);

        var bought = await desk.BuyAsync("AAPL", 0.5m, "model:s-1", null, default);

        Assert.True(bought.Ok, bought.Error?.Message);
        var position = bought.Value!.Position("AAPL")!;
        Assert.Equal(0.5m, position.Quantity);
        // Half a share at 338.65 × 1.0005 = 338.8193…, and a 0.1% commission on top of that, so the basis keeps cents
        // that a rounded "share price × quantity" would have quietly thrown away.
        Assert.Equal(169.5796m, Math.Round(position.Cost, 4));
    }

    [Fact]
    public async Task A_redeem_takes_dollars_out_and_puts_only_whole_coins_back()
    {
        var (desk, _, _, _, purse, _) = await BuildAsync();
        Assert.True((await desk.DepositAsync(3, "model:s-1", null, default)).Ok);

        var redeemed = await desk.RedeemAsync(2, "model:s-1", null, default);

        Assert.True(redeemed.Ok, redeemed.Error?.Message);
        Assert.Equal(1000m, redeemed.Value!.CashUsd);
        // 10 → 7 on the deposit → 9 on the redeem: only the direction the caller asked for moved.
        Assert.Equal(9, purse.Balance);
        Assert.Contains(purse.Movements, move => move is { Delta: 2, Reason: "trade:redeem" });
    }

    [Fact]
    public async Task A_redeem_without_enough_cash_is_refused_and_mints_nothing()
    {
        var (desk, _, _, _, purse, _) = await BuildAsync();
        Assert.True((await desk.DepositAsync(1, "model:s-1", null, default)).Ok);

        var refused = await desk.RedeemAsync(2, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Contains("现金不够", refused.Error!.Message, StringComparison.Ordinal);
        // The purse is untouched: no failed conversion ever leaves coins behind.
        Assert.Equal(9, purse.Balance);
    }

    [Fact]
    public async Task The_same_tool_call_twice_does_not_buy_twice()
    {
        var (desk, _, _, _, _, _) = await BuildAsync();
        Assert.True((await desk.DepositAsync(2, "model:s-1", "deposit-1", default)).Ok);
        Assert.True((await desk.BuyAsync("AAPL", 1m, "model:s-1", "buy-1", default)).Ok);

        var again = await desk.BuyAsync("AAPL", 1m, "model:s-1", "buy-1", default);

        Assert.False(again.Ok);
        Assert.Equal(ErrorCode.Conflict, again.Error!.Code);
    }

    [Fact]
    public async Task A_symbol_the_market_does_not_know_is_refused_rather_than_priced()
    {
        var (desk, _, _, _, _, _) = await BuildAsync(whitelist: ["NOPE"]);
        Assert.True((await desk.DepositAsync(1, "model:s-1", null, default)).Ok);

        var refused = await desk.BuyAsync("NOPE", 1m, "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Equal(ErrorCode.Invalid, refused.Error!.Code);
        Assert.Contains("NOPE", refused.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_that_cannot_be_read_is_never_silently_reset()
    {
        var (desk, ledger, _, _, _, store) = await BuildAsync();
        Assert.True((await desk.DepositAsync(1, "model:s-1", null, default)).Ok);
        // Somebody hand-edited the file, or a half write happened. Zero dollars would be "readable" and wrong.
        await store.WriteAsync(TradingLedger.Scope, TradingLedger.WalletKey, "{ not json", default);

        var read = await ledger.ReadAsync(default);

        Assert.False(read.Ok);
        Assert.Equal(ErrorCode.Invalid, read.Error!.Code);
        // The bad document is still on disk, untouched: a failure that erased it would erase the only record of it.
        Assert.Contains($"{TradingLedger.Scope}/{TradingLedger.WalletKey}", store.Keys);
    }

    [Fact]
    public async Task A_second_trade_on_the_same_symbol_waits_for_the_cooldown()
    {
        var fixture = await BuildFixture();
        Assert.True((await fixture.Desk.DepositAsync(2, "model:s-1", null, default)).Ok);
        Assert.True((await fixture.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);

        // Seconds later, on the same symbol: refused, and the answer says how long is left rather than "no".
        var tooSoon = await fixture.Desk.SellAsync("AAPL", 1m, "model:s-1", null, default);
        Assert.False(tooSoon.Ok);
        Assert.Equal(ErrorCode.Conflict, tooSoon.Error!.Code);
        Assert.Contains("冷却", tooSoon.Error.Message, StringComparison.Ordinal);

        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        var allowed = await fixture.Desk.SellAsync("AAPL", 1m, "model:s-1", null, default);
        Assert.True(allowed.Ok, allowed.Error?.Message);
    }

    [Fact]
    public async Task The_cooldown_is_per_symbol_so_switching_holdings_is_one_decision()
    {
        var fixture = await BuildFixture(whitelist: ["AAPL", "SPY"]);
        Assert.True((await fixture.Desk.DepositAsync(3, "model:s-1", null, default)).Ok);
        Assert.True((await fixture.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);

        // A global cooldown would make "sell this, buy that" impossible for a minute; per symbol it is one turn.
        var other = await fixture.Desk.BuyAsync("SPY", 1m, "model:s-1", null, default);
        Assert.True(other.Ok, other.Error?.Message);
    }

    [Fact]
    public async Task A_cooldown_of_zero_means_no_cooldown_at_all()
    {
        var fixture = await BuildFixture(settings: TradeSettings.Default with { TradeCooldownSeconds = 0 });
        Assert.True((await fixture.Desk.DepositAsync(2, "model:s-1", null, default)).Ok);
        Assert.True((await fixture.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);

        var sold = await fixture.Desk.SellAsync("AAPL", 1m, "model:s-1", null, default);
        Assert.True(sold.Ok, sold.Error?.Message);
    }

    [Fact]
    public async Task A_quote_lives_a_minute_while_the_market_is_open_and_much_longer_when_it_is_closed()
    {
        var open = await BuildFixture(marketOpen: true);
        // A holding is what makes the status call reach for a price at all: an empty account has nothing to price.
        Assert.True((await open.Desk.DepositAsync(1, "model:s-1", null, default)).Ok);
        Assert.True((await open.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);
        open.Clock.Advance(TimeSpan.FromSeconds(59));
        await open.Desk.StatusAsync(live: true, default);
        Assert.Single(open.Net.Paths);
        open.Clock.Advance(TimeSpan.FromSeconds(2));
        await open.Desk.StatusAsync(live: true, default);
        Assert.Equal(2, open.Net.Paths.Count);

        // A closed market keeps its last price: looking again sooner buys the same number for another credit.
        var closed = await BuildFixture(marketOpen: false);
        Assert.True((await closed.Desk.DepositAsync(1, "model:s-1", null, default)).Ok);
        Assert.True((await closed.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);
        closed.Clock.Advance(TimeSpan.FromMinutes(9));
        await closed.Desk.StatusAsync(live: true, default);
        Assert.Single(closed.Net.Paths);
    }

    [Fact]
    public async Task A_cached_quote_says_how_old_it_is()
    {
        var fixture = await BuildFixture(marketOpen: true);
        Assert.True((await fixture.Desk.DepositAsync(1, "model:s-1", null, default)).Ok);
        Assert.True((await fixture.Desk.BuyAsync("AAPL", 1m, "model:s-1", null, default)).Ok);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));

        var status = await fixture.Desk.StatusAsync(live: true, default);

        Assert.True(status.Ok, status.Error?.Message);
        Assert.Equal(30, status.Value!.Holdings[0].Quote.AgeSeconds);
    }

    [Fact]
    public async Task A_price_line_fires_once_and_stays_fired()
    {
        var fixture = await BuildFixture(price: 100m);
        var armed = await fixture.Desk.ArmAlertAsync("AAPL", PriceAlert.Above, 105m, "s-1", "model:s-1", "想追", default);
        Assert.True(armed.Ok, armed.Error?.Message);
        Assert.Equal(PriceAlert.Armed, armed.Value!.State);

        // Below the line: nothing fires, and the line is still armed.
        fixture.Net.Price = 104m;
        var quiet = await fixture.Desk.CheckAlertsAsync(force: true, default);
        Assert.True(quiet.Ok, quiet.Error?.Message);
        Assert.Empty(quiet.Value!);
        Assert.Single((await fixture.Alerts.ReadAsync(default)).Value!.Armed);

        fixture.Net.Price = 106m;
        var fired = await fixture.Desk.CheckAlertsAsync(force: true, default);
        Assert.True(fired.Ok, fired.Error?.Message);
        Assert.Single(fired.Value!);
        var hit = fired.Value![0];
        Assert.Equal(106m, hit.Quote.Close);

        // One shot: a second check over the same price finds nothing, because the line is spent.
        var again = await fixture.Desk.CheckAlertsAsync(force: true, default);
        Assert.Empty(again.Value!);
        var spent = (await fixture.Alerts.ReadAsync(default)).Value!;
        Assert.Empty(spent.Armed);
        Assert.Equal(PriceAlert.Fired, spent.Alerts[0].State);
        Assert.Equal(106m, spent.Alerts[0].FiredPriceUsd);
    }

    [Fact]
    public async Task A_price_line_that_is_already_true_is_refused()
    {
        var fixture = await BuildFixture(price: 100m);

        // "Tell me when it goes above 90" is a line that already holds: firing on the next check would wake somebody
        // for something they could see by looking.
        var refused = await fixture.Desk.ArmAlertAsync("AAPL", PriceAlert.Above, 90m, "s-1", "model:s-1", null, default);

        Assert.False(refused.Ok);
        Assert.Contains("现在就已经成立", refused.Error!.Message, StringComparison.Ordinal);
        Assert.Empty((await fixture.Alerts.ReadAsync(default)).Value!.Alerts);
    }

    [Fact]
    public async Task A_firing_line_wakes_only_the_session_that_armed_it()
    {
        var sessions = new RecordingSessions();
        var fixture = await BuildFixture();
        Assert.True((await fixture.Desk.ArmAlertAsync("AAPL", PriceAlert.Below, 90m, "s-1", "model:s-1", null, default)).Ok);

        fixture.Net.Price = 80m;
        var hits = await fixture.Desk.CheckAlertsAsync(force: true, default);
        Assert.Single(hits.Value!);
        var watcher = new AlertWatcher(sessions.Wake, NullSignalLog.Instance);
        await watcher.WakeAsync(hits.Value!, "s-9", default);

        // One line, one wake-up, to the Session that asked — not to whoever happened to run the check.
        Assert.Equal(["s-1"], sessions.Activated);
    }

    [Fact]
    public async Task A_session_checking_its_own_lines_is_not_woken_by_itself()
    {
        var sessions = new RecordingSessions();
        var fixture = await BuildFixture();
        Assert.True((await fixture.Desk.ArmAlertAsync("AAPL", PriceAlert.Below, 90m, "s-1", "model:s-1", null, default)).Ok);
        fixture.Net.Price = 80m;
        var hits = await fixture.Desk.CheckAlertsAsync(force: true, default);

        await new AlertWatcher(sessions.Wake, NullSignalLog.Instance).WakeAsync(hits.Value!, "s-1", default);

        // Already awake and reading the answer: waking it again would be a Conflict at best, a loop at worst.
        Assert.Empty(sessions.Activated);
    }

    private sealed class RecordingSessions
    {
        public List<string> Activated { get; } = [];

        /// <summary>The delegate the watcher would get from the plugin: "wake this Session, with this note".</summary>
        public WakeSession Wake => (sessionId, schedule, payload, cancellationToken) =>
        {
            Activated.Add(sessionId);
            cancellationToken.ThrowIfCancellationRequested();
            // A busy Session is the ordinary case: the sweep turns a Conflict into a skipped wake-up, not a failure.
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Conflict, "busy")));
        };
    }

    /// <summary>In-memory state store. Corrupting a value is how the "unreadable account" test gets its bad document.</summary>
    private sealed class MemoryState : IStateStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Keys => _values.Keys.ToArray();

        public ValueTask<Result<string?>> ReadAsync(string scope, string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result<string?>.Success(_values.GetValueOrDefault($"{scope}/{key}")));

        public ValueTask<Result> WriteAsync(string scope, string key, string json,
            CancellationToken cancellationToken)
        {
            _values[$"{scope}/{key}"] = json;
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask<Result> DeleteAsync(string scope, string key, CancellationToken cancellationToken)
        {
            _values.TryRemove($"{scope}/{key}", out _);
            return ValueTask.FromResult(Result.Success());
        }
    }

    /// <summary>A clock a test can move, because every interval here is measured in seconds against one.</summary>
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>One transaction at a time, which is all the desk needs: it never holds the lock across two documents.</summary>
    private sealed class PassThroughAtomic : IAtomicWork    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public async ValueTask<Result> AtomicallyAsync(Func<CancellationToken, ValueTask<Result>> body,
            CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await body(cancellationToken).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
    }

    /// <summary>A purse with a balance and a memory of every movement, so a test can assert on what the bill will say.</summary>
    private sealed class FakePurse(long balance) : ICoinWallet
    {
        public long Balance { get; private set; } = balance;

        public sealed record Movement(long Delta, string Reason, string Actor);

        public List<Movement> Movements { get; } = [];

        public ValueTask<Result<long>> BalanceAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result<long>.Success(Balance));

        public ValueTask<Result<long>> DebitAsync(long coins, string reason, string actor,
            CancellationToken cancellationToken)
        {
            if (coins > Balance)
                return ValueTask.FromResult(Result<long>.Failure(new(ErrorCode.Invalid,
                    $"余额不足：要 {coins} 枚，只有 {Balance} 枚。")));
            Balance -= coins;
            Movements.Add(new(coins * -1, reason, actor));
            return ValueTask.FromResult(Result<long>.Success(Balance));
        }

        public ValueTask<Result<long>> CreditAsync(long coins, string reason, string actor,
            CancellationToken cancellationToken)
        {
            Balance += coins;
            Movements.Add(new(coins, reason, actor));
            return ValueTask.FromResult(Result<long>.Success(Balance));
        }
    }

    /// <summary>
    /// The far side, canned. It answers <c>/quote</c> and <c>/time_series</c> from one price, and it answers
    /// <c>status: error</c> for a symbol it was not told about — the same shape Twelve Data uses for a name its plan
    /// does not cover, which is the case the desk has to refuse rather than price at zero.
    /// </summary>
    private sealed class FakeMarket(decimal price, bool marketOpen) : INetAccess
    {
        private readonly List<string> _paths = [];

        public IReadOnlyList<string> Paths => _paths;

        /// <summary>The price the next answer hands over. Mutable so a test can walk a line across its threshold.</summary>
        public decimal Price { get; set; } = price;

        public IReadOnlyList<string> Targets { get; } = [TradingMarket.TargetName];

        public NetTarget? Describe(string target) => null;

        public ValueTask<Result<NetResponse>> SendAsync(NetRequest request, CancellationToken cancellationToken)
        {
            _paths.Add(request.Path);
            var json = request.Path.StartsWith("/quote", StringComparison.Ordinal)
                ? Quotes(request.Path)
                : request.Path.StartsWith("/time_series", StringComparison.Ordinal)
                    ? """
                      {"meta":{"symbol":"AAPL"},"values":[
                        {"datetime":"2026-12-11","open":"338.00","high":"342.00","low":"337.00","close":"338.65","volume":"1000"},
                        {"datetime":"2026-12-10","open":"341.00","high":"343.00","low":"338.00","close":"341.43","volume":"1200"}
                      ],"status":"ok"}
                      """
                    : """{"status":"ok","data":[]}""";

            return ValueTask.FromResult(Result<NetResponse>.Success(new NetResponse(200, "application/json", json,
                json.Length, false, new Uri("https://api.twelvedata.com" + request.Path), TimeSpan.Zero)));
        }

        private string Quotes(string path)
        {
            var query = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";
            var symbols = query.Split('&')
                .FirstOrDefault(part => part.StartsWith("symbol=", StringComparison.Ordinal))?["symbol=".Length..]
                .Split(',') ?? [];
            var known = new[] { "AAPL", "SPY" };
            var names = symbols.Where(symbol => known.Contains(symbol, StringComparer.Ordinal)).ToArray();

            if (names.Length == 0)
                return "{\"code\":400,\"message\":\"**symbol** not found\",\"status\":\"error\"}";
            if (names.Length == 1) return QuoteJson(names[0]);

            var builder = new StringBuilder("{");
            for (var index = 0; index < names.Length; index++)
            {
                if (index > 0) builder.Append(',');
                builder.Append('"').Append(names[index]).Append("\":").Append(QuoteJson(names[index]));
            }
            foreach (var refused in symbols.Where(symbol => !names.Contains(symbol, StringComparer.Ordinal)))
                builder.Append(", \"").Append(refused).Append("\":{\"code\":404,\"message\":\"not found\",\"status\":\"error\"}");
            return builder.Append('}').ToString();
        }

        private string QuoteJson(string symbol) => $$"""
            {"symbol":"{{symbol}}","name":"{{symbol}} Test Co","exchange":"NASDAQ","currency":"USD","datetime":"2026-12-11",
             "open":"99.00","high":"101.00","low":"98.50",
             "close":"{{Price.ToString(System.Globalization.CultureInfo.InvariantCulture)}}",
             "previous_close":"99.00","percent_change":"1.01",
             "is_market_open":{{(marketOpen ? "true" : "false")}}}
            """;
    }
}
