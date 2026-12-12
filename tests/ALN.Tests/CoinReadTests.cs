using System.Text.Json;
using ALN.Coin;
using ALN.Contracts;
using ALN.Contracts.Models;
using ALN.Contracts.Sessions;
using ALN.Runtime;

namespace ALN.Tests;

/// <summary>
/// Two things the purse could not answer before: "how many coins are there" without loading the whole wallet, and
/// "where did they go" — which the purse had never written down at all.
///
/// The rule both halves follow is the same one the module already had: <b>reading is not moving, and looking is not a
/// decision.</b> So the reads are <see cref="AccessLevel.Agent"/> names in the action table (which is how a script or
/// another module asks), and the writes stay where they were — <c>coin.control</c>, absent from the level table, which
/// makes them <see cref="AccessLevel.Full"/>.
/// </summary>
public sealed class CoinReadTests
{
    private readonly MemoryStateStore _store = new();
    private readonly MemoryAtomic _atomic = new();

    private CoinLedger Ledger() => new(_store, _atomic);

    // ---- the bill ------------------------------------------------------------------------------

    [Fact]
    public async Task Every_movement_leaves_a_line_carrying_its_reason_and_the_balance_after_it()
    {
        var ledger = Ledger();
        await ledger.CreditAsync(100, "topup", "operator", default);
        await ledger.DebitAsync(30, "buy:box", "model:s-1", default);
        // A settlement moves goods, not money — it is still a line, because "why did the bag change" is the question the
        // line after a purchase gets asked.
        await ledger.ChangeAsync("settle:buy:box", "model:s-1", state => Result<CoinState>.Success(state with
        {
            Bag = [new CoinStack("candy", 2)],
            Revision = state.Revision + 1
        }), default);

        var bill = await ledger.BillAsync(limit: 10, since: null, default);

        Assert.True(bill.Ok, bill.Error?.Message);
        // Newest first: the most recent thing to happen is the one somebody is asking about.
        Assert.Equal(3, bill.Value!.Count);
        Assert.Equal(["settle:buy:box", "buy:box", "topup"], bill.Value.Select(entry => entry.Reason));
        Assert.Equal([0, -30, 100], bill.Value.Select(entry => entry.Delta));
        Assert.Equal([70, 70, 100], bill.Value.Select(entry => entry.Balance));
        // Balance - Delta is the balance before, so the bill can be read backwards as well as forwards.
        Assert.Equal(100, bill.Value[1].Balance - bill.Value[1].Delta);
        Assert.Equal("model:s-1", bill.Value[1].Actor);
        // Revisions increase with time, so a line can be tied back to the exact version of the purse it describes.
        Assert.True(bill.Value[0].Revision > bill.Value[2].Revision);
    }

    [Fact]
    public async Task A_since_filter_and_a_limit_are_both_the_callers_choice()
    {
        var ledger = Ledger();
        await ledger.CreditAsync(10, "first", "test", default);
        await ledger.CreditAsync(20, "second", "test", default);
        var midpoint = (await ledger.ReadAsync(default)).Value!.Bill![0].At;

        var recent = await ledger.BillAsync(limit: 10, since: midpoint, default);

        Assert.True(recent.Ok, recent.Error?.Message);
        // "since" is inclusive of the instant it names, so a caller that passes the last line it saw does not lose it.
        Assert.Contains(recent.Value!, entry => entry.Reason == "second");

        var capped = await ledger.BillAsync(limit: 1, since: null, default);
        Assert.Single(capped.Value!);
        Assert.Equal("second", capped.Value![0].Reason);
    }

    [Fact]
    public void The_bill_is_capped_from_the_front_so_it_can_be_short_but_never_wrong()
    {
        // The cap is exercised on the state itself rather than by writing two hundred times: the trimming is the part that
        // could be wrong, and it is one function.
        var state = CoinState.Empty(5);
        for (var index = 0; index < 5; index++)
            state = state.Recording(new CoinEntry(DateTimeOffset.UnixEpoch.AddMinutes(index), index, index, index,
                $"n{index}", "test"), capacity: 2);

        Assert.Equal(2, state.Bill!.Count);
        Assert.Equal(["n3", "n4"], state.Bill.Select(entry => entry.Reason));
    }

    [Fact]
    public async Task A_purse_written_before_the_bill_existed_keeps_working_and_says_it_has_no_history()
    {
        // A real upgrade path: the document on disk has no `bill` field at all.
        await _store.WriteAsync(CoinLedger.Scope, CoinLedger.Key,
            """{"balance":42,"revision":7,"bag":[],"sold":{},"purchased":{}}""", default);

        var ledger = Ledger();
        var read = await ledger.ReadAsync(default);
        Assert.True(read.Ok, read.Error?.Message);
        Assert.Equal(42, read.Value!.Balance);
        Assert.Null(read.Value.Bill);

        // Not an empty bill: "nothing ever moved" and "we never wrote it down" are different sentences, and only one of
        // them is true here.
        var bill = await ledger.BillAsync(10, null, default);
        Assert.False(bill.Ok);
        Assert.Equal(ErrorCode.Invalid, bill.Error!.Code);
        Assert.Contains("没有历史", bill.Error.Message);

        // And the next movement starts the bill.
        await ledger.CreditAsync(1, "topup", "test", default);
        var after = await ledger.BillAsync(10, null, default);
        Assert.True(after.Ok, after.Error?.Message);
        Assert.Equal("topup", Assert.Single(after.Value!).Reason);
    }

    [Fact]
    public async Task Asking_for_the_balance_answers_one_number_and_changes_nothing()
    {
        var ledger = Ledger();
        Assert.Equal(0, (await ledger.BalanceAsync(default)).Value);   // a purse never written is zero, not an error

        await ledger.CreditAsync(120, "topup", "test", default);
        var before = (await ledger.ReadAsync(default)).Value!;

        Assert.Equal(120, (await ledger.BalanceAsync(default)).Value);
        var after = (await ledger.ReadAsync(default)).Value!;
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.Bill!.Count, after.Bill!.Count);
    }

    // ---- the interfaces ------------------------------------------------------------------------

    [Fact]
    public async Task The_two_reads_are_in_the_table_at_agent_level_and_the_writes_stay_full()
    {
        var plane = new ControlPlane(new SilentAudit(), SignalLog.Open(null));
        Assert.True(CoinActions.Register(plane, Ledger()).Ok);

        var balance = plane.Catalog.Single(action => action.Id == CoinActions.Balance);
        var bill = plane.Catalog.Single(action => action.Id == CoinActions.Bill);
        foreach (var read in new[] { balance, bill })
        {
            Assert.Equal(AccessLevel.Agent, read.RequiredLevel);
            Assert.False(read.Mutating);
            Assert.Equal(CoinActions.Read, read.Capability);
        }
        // 2026-12-12：写入口是**底层口**，抬到 framework —— 它能凭空给钱包加数或减数，数量任意、没有对价。
        // 相对的，把硬币换进模拟盘的 `trading_deposit` 那种封装停在 agent：它的安全来自自己的换算与边界。
        Assert.Equal(AccessLevel.Framework, plane.Catalog.Single(action => action.Id == CoinActions.Credit).RequiredLevel);
        Assert.Equal(AccessLevel.Framework, plane.Catalog.Single(action => action.Id == CoinActions.Debit).RequiredLevel);
    }

    [Fact]
    public async Task A_script_can_ask_how_much_is_left_and_what_moved_through_the_action_table()
    {
        var ledger = Ledger();
        await ledger.CreditAsync(200, "topup", "test", default);
        await ledger.DebitAsync(30, "buy:box", "model:s-1", default);
        var plane = new ControlPlane(new SilentAudit(), SignalLog.Open(null));
        Assert.True(CoinActions.Register(plane, ledger).Ok);

        var model = new Actor("model", ActorKind.Model, [Actor.Any], AccessLevel.Agent);
        var balance = await plane.InvokeAsync(model, CoinActions.Balance, JsonSerializer.SerializeToElement(new { }), default);
        Assert.True(balance.Ok, balance.Error?.Message);
        Assert.Equal(170, balance.Value.GetProperty("balance").GetInt64());
        Assert.Equal(0, balance.Value.GetProperty("bagUsed").GetInt32());

        var bill = await plane.InvokeAsync(model, CoinActions.Bill,
            JsonSerializer.SerializeToElement(new { limit = 5 }), default);
        Assert.True(bill.Ok, bill.Error?.Message);
        Assert.Equal(2, bill.Value.GetProperty("count").GetInt32());
        var latest = bill.Value.GetProperty("entries")[0];
        Assert.Equal(-30, latest.GetProperty("delta").GetInt64());
        Assert.Equal(170, latest.GetProperty("balance").GetInt64());
        Assert.Equal("buy:box", latest.GetProperty("reason").GetString());

        // The one that must not move for a model: money out is still a person's or a script's act.
        var denied = await plane.InvokeAsync(model, CoinActions.Debit,
            JsonSerializer.SerializeToElement(new { amount = 1, reason = "test" }), default);
        Assert.Equal(ErrorCode.Denied, denied.Error!.Code);
    }

    [Fact]
    public async Task The_money_tools_state_their_level_instead_of_letting_the_default_decide()
    {
        // A tool that says nothing sits at agent — the shallow end. For an economy that is the wrong direction for
        // silence to fall in, so the two that spend are pinned here (2026-12-12, docs/07 §9).
        var ledger = Ledger();
        var source = new CoinToolSource(ledger, new CoinMarket(ledger, CoinCatalogue.Empty, null));
        var tools = await source.ToolsAsync(new RoundContextRequest("s-1", Guid.NewGuid(), 1), default);
        Assert.True(tools.Ok, tools.Error?.Message);

        var offers = tools.Value!;
        foreach (var name in new[] { CoinToolSource.Buy, CoinToolSource.Use })
            Assert.Equal(AccessLevel.Operator,
                offers.Single(offer => offer.Definition.Name == name).MinLevel);
        foreach (var name in new[] { CoinToolSource.Wallet, CoinToolSource.Shop, CoinToolSource.Bag,
                     CoinToolSource.Ledger })
            Assert.Equal(AccessLevel.Agent,
                offers.Single(offer => offer.Definition.Name == name).MinLevel);
    }

    [Fact]
    public async Task The_models_own_bill_tool_reads_the_same_lines()
    {
        var ledger = Ledger();
        await ledger.CreditAsync(50, "topup", "test", default);
        var source = new CoinToolSource(ledger, new CoinMarket(ledger, CoinCatalogue.Empty, null));

        var tools = await source.ToolsAsync(new RoundContextRequest("s-1", Guid.NewGuid(), 1, Level: AccessLevel.Agent), default);
        Assert.True(tools.Ok, tools.Error?.Message);
        var tool = tools.Value!.Single(offer => offer.Definition.Name == CoinToolSource.Ledger);
        // Free like the price list: a bill that costs a coin is a bill the model learns not to read.
        Assert.False(tool.ActsExternally);

        var answered = await tool.Tool.ExecuteAsync(new ModelToolCall("call-1", CoinToolSource.Ledger, "{}"), default);
        Assert.True(answered.Ok, answered.Error?.Message);
        using var parsed = JsonDocument.Parse(answered.Value!.Content!);
        Assert.Equal(50, parsed.RootElement.GetProperty("entries")[0].GetProperty("delta").GetInt64());
        Assert.Equal("topup", parsed.RootElement.GetProperty("entries")[0].GetProperty("reason").GetString());
    }

    // ---- plumbing ------------------------------------------------------------------------------

    private sealed class MemoryStateStore : IStateStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        public ValueTask<Result<string?>> ReadAsync(string scope, string key, CancellationToken cancellationToken)
        {
            lock (_gate)
                return ValueTask.FromResult(Result<string?>.Success(
                    _values.TryGetValue($"{scope}/{key}", out var value) ? value : null));
        }

        public ValueTask<Result> WriteAsync(string scope, string key, string json, CancellationToken cancellationToken)
        {
            lock (_gate) _values[$"{scope}/{key}"] = json;
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask<Result> DeleteAsync(string scope, string key, CancellationToken cancellationToken)
        {
            lock (_gate) _values.Remove($"{scope}/{key}");
            return ValueTask.FromResult(Result.Success());
        }
    }

    private sealed class MemoryAtomic : IAtomicWork
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public async ValueTask<Result> AtomicallyAsync(Func<CancellationToken, ValueTask<Result>> body,
            CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await body(cancellationToken); }
            finally { _gate.Release(); }
        }
    }

    private sealed class SilentAudit : IAuditSink
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
