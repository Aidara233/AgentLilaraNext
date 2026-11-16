using System.Text.Json;
using ALN.Contracts;

namespace ALN.Coin;

/// <summary>
/// The only way the balance ever changes.
///
/// Three callers, one door each: a purchase debits, a top-up credits, and a script that was given the depth may do
/// either (it reaches this through the <c>coin.credit</c> / <c>coin.debit</c> actions, whose capability is
/// unregistered in <c>AccessLevels</c> and therefore <c>full</c> — a script may move money exactly when it could
/// already do anything else).
///
/// Every write is one <see cref="IAtomicWork.AtomicallyAsync"/>: read, decide, write, commit. There is no window in
/// which the money is gone and the goods are not.
/// </summary>
public sealed class CoinLedger(IStateStore store, IAtomicWork atomic, ISignalLog? signals = null, IAuditSink? audit = null,
    TimeProvider? time = null)
{
    public const string Scope = "coin";
    public const string Key = "state";

    /// <summary>
    /// How many movements the bill keeps. Two hundred lines is roughly a week of a busy deployment and a few kilobytes
    /// of JSON, which is the trade the one-document purse asks for: the bill may be short, but it may never be wrong.
    /// Everything older is still in the audit and the signal log, which keep every write with its revision.
    /// </summary>
    public const int BillCapacity = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Address Purse = new("coin", "wallet", "state");

    public async ValueTask<Result<CoinState>> ReadAsync(CancellationToken cancellationToken)
    {
        var read = await store.ReadAsync(Scope, Key, cancellationToken).ConfigureAwait(false);
        // Not "!read.Ok": Result&lt;T&gt;.Ok is also false when the value is null, and "this key was never written" is the
        // normal first state of a purse. The error is the only thing that means "the store itself failed".
        if (read.Error is not null) return Result<CoinState>.Failure(read.Error);
        if (string.IsNullOrWhiteSpace(read.Value)) return Result<CoinState>.Success(CoinState.Empty());
        try
        {
            var parsed = JsonSerializer.Deserialize<CoinState>(read.Value, Json);
            return parsed is null
                ? Result<CoinState>.Failure(new(ErrorCode.Invalid, "The purse is empty of meaning: it parsed to null."))
                : Result<CoinState>.Success(parsed);
        }
        catch (JsonException ex)
        {
            // A purse nobody can read is not silently reset to zero: that would erase money without a record.
            return Result<CoinState>.Failure(new(ErrorCode.Invalid, "The purse is not readable JSON.", ex.Message));
        }
    }

    /// <summary>Takes money out, or explains in one sentence how much is missing.</summary>
    public ValueTask<Result<CoinState>> DebitAsync(long amount, string reason, string actor,
        CancellationToken cancellationToken) =>
        ChangeAsync(reason, actor, state =>
        {
            if (amount <= 0) return Result<CoinState>.Failure(new(ErrorCode.Invalid, $"要扣的钱必须大于 0（收到 {amount}）。"));
            if (state.Balance < amount)
                return Result<CoinState>.Failure(new(ErrorCode.Denied,
                    $"还差 {amount - state.Balance}，当前 {state.Balance}，这次要 {amount}。"));
            return Result<CoinState>.Success(state with
            {
                Balance = state.Balance - amount,
                Revision = state.Revision + 1
            });
        }, cancellationToken);

    /// <summary>Puts money in. Only a top-up, and a script that was given the depth, get here.</summary>
    public ValueTask<Result<CoinState>> CreditAsync(long amount, string reason, string actor,
        CancellationToken cancellationToken) =>
        ChangeAsync(reason, actor, state =>
        {
            if (amount <= 0) return Result<CoinState>.Failure(new(ErrorCode.Invalid, $"要存的钱必须大于 0（收到 {amount}）。"));
            return Result<CoinState>.Success(state with
            {
                Balance = state.Balance + amount,
                Revision = state.Revision + 1
            });
        }, cancellationToken);

    /// <summary>
    /// Just the number — the answer to "how many coins are there" for host code that has no use for the rest.
    ///
    /// It exists so that asking does not have to mean loading, parsing and understanding a whole purse: the caller that
    /// wants one number should not have to know what a bag is. Reading is not moving, so nothing here writes.
    /// </summary>
    public async ValueTask<Result<long>> BalanceAsync(CancellationToken cancellationToken)
    {
        var read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return read.Ok && read.Value is not null
            ? Result<long>.Success(read.Value.Balance)
            : Result<long>.Failure(read.Error ?? new(ErrorCode.Unavailable, "读不到钱包。"));
    }

    /// <summary>
    /// The bill, newest first: what moved, why, and where the balance stood after each movement.
    ///
    /// Fails rather than answering empty when the purse could not be read at all, and says out loud when there is no
    /// history to answer with (a purse written before the bill existed) instead of pretending nothing ever moved.
    /// </summary>
    /// <param name="since">Only entries at or after this instant. Null is "as far back as the bill goes".</param>
    public async ValueTask<Result<IReadOnlyList<CoinEntry>>> BillAsync(int limit, DateTimeOffset? since,
        CancellationToken cancellationToken)
    {
        var read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.Ok || read.Value is null)
            return Result<IReadOnlyList<CoinEntry>>.Failure(read.Error ?? new(ErrorCode.Unavailable, "读不到钱包。"));
        if (read.Value.Bill is null)
            return Result<IReadOnlyList<CoinEntry>>.Failure(new(ErrorCode.Invalid,
                "这个钱包是在有账单之前写下的，没有历史可查：从下一次收支开始会记账。"));

        var capped = limit <= 0 ? 20 : Math.Min(limit, BillCapacity);
        var entries = read.Value.Bill
            .Where(entry => since is null || entry.At >= since)
            .Reverse()
            .Take(capped)
            .ToArray();
        return Result<IReadOnlyList<CoinEntry>>.Success(entries);
    }

    /// <summary>
    /// Anything else that changes the purse (goods into the bag, stock down, a purchase recorded). The caller's change
    /// function runs <b>inside</b> the transaction, so it may read the balance it is about to modify.
    /// </summary>
    public ValueTask<Result<CoinState>> ChangeAsync(string reason, string actor,
        Func<CoinState, Result<CoinState>> change, CancellationToken cancellationToken) =>
        new(TracedAsync(reason, actor, change, cancellationToken));

    private async Task<Result<CoinState>> TracedAsync(string reason, string actor,
        Func<CoinState, Result<CoinState>> change, CancellationToken cancellationToken)
    {
        Result<CoinState> written = Result<CoinState>.Failure(new(ErrorCode.Internal, "The transaction did not run."));
        var outcome = await atomic.AtomicallyAsync(async token =>
        {
            var read = await ReadAsync(token).ConfigureAwait(false);
            if (!read.Ok || read.Value is null) return Result.Failure(read.Error ?? new(ErrorCode.Internal, "读不到钱包。"));

            var changed = change(read.Value);
            if (!changed.Ok || changed.Value is null) return Result.Failure(changed.Error!);

            // The line goes into the same write as the change it describes, so the bill cannot disagree with the number
            // it explains. Delta is read off the two states rather than asked for: a caller that forgot to mention a
            // movement would otherwise leave a bill that adds up to the wrong balance.
            var stamped = changed.Value.Recording(new CoinEntry(
                (time ?? TimeProvider.System).GetLocalNow(),
                changed.Value.Balance - read.Value.Balance,
                changed.Value.Balance,
                changed.Value.Revision,
                reason,
                actor), BillCapacity);

            var json = JsonSerializer.Serialize(stamped, Json);
            var saved = await store.WriteAsync(Scope, Key, json, token).ConfigureAwait(false);
            if (!saved.Ok) return saved;

            written = Result<CoinState>.Success(stamped);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);

        if (!outcome.Ok) return Result<CoinState>.Failure(outcome.Error!);

        // The number is the state; what happened is the log. Money moved, so both lanes say so.
        var state = written.Value!;
        signals?.Write(new SignalRecord
        {
            Group = "coin",
            Name = reason,
            From = actor,
            To = Purse.ToString(),
            Mechanism = "coin",
            Outcome = "ok",
            Level = SignalLevel.Info,
            Detail = new Dictionary<string, string>
            {
                ["balance"] = state.Balance.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["revision"] = state.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }
        });
        if (audit is not null)
            await audit.AppendAsync(new AuditRecord(DateTimeOffset.UtcNow, Guid.Empty, actor, Purse, reason, "ok",
                $"balance={state.Balance} revision={state.Revision}"), cancellationToken).ConfigureAwait(false);

        return Result<CoinState>.Success(state);
    }
}
