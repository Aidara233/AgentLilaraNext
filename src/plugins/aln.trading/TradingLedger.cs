using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>
/// The account document: read it, decide, write it — all inside one transaction, the same shape the purse uses.
///
/// <b>Why a transaction and not read-then-write.</b> A buy is "check the cash, check the symbol, move both". Two rounds
/// calling at once would each read enough cash and each spend it, and the account would end up with a negative balance
/// that no later arithmetic can explain. <see cref="IAtomicWork"/> is the host's answer to exactly this, and this is
/// the place that needs it.
/// </summary>
public sealed class TradingLedger(IStateStore store, IAtomicWork atomic, ISignalLog? signals = null)
{
    public const string Scope = "trading";
    public const string WalletKey = "wallet";

    public async ValueTask<Result<TradingState>> ReadAsync(CancellationToken cancellationToken)
    {
        var read = await store.ReadAsync(Scope, WalletKey, cancellationToken).ConfigureAwait(false);
        // Not "!read.Ok": a missing key is the normal first state of an account, and Result<T>.Ok is also false for a
        // null value. The error is the only thing that means the store itself failed.
        if (read.Error is not null) return Result<TradingState>.Failure(read.Error);
        if (string.IsNullOrWhiteSpace(read.Value)) return Result<TradingState>.Success(TradingState.Empty);
        try
        {
            var parsed = JsonSerializer.Deserialize<TradingState>(read.Value, TradingState.Json);
            return parsed is null
                ? Result<TradingState>.Failure(new(ErrorCode.Invalid, "账户文档解析成了 null。"))
                : Result<TradingState>.Success(parsed);
        }
        catch (JsonException ex)
        {
            // An account nobody can read is not silently reset to zero dollars: that would erase a position somebody
            // paid a coin for, with nothing written down. Refuse and say where.
            return Result<TradingState>.Failure(new(ErrorCode.Invalid,
                "模拟盘账户不是可读的 JSON，不敢归零：请人工检查 trading/wallet。", ex.Message));
        }
    }

    /// <summary>
    /// Runs one change inside the transaction. When <paramref name="callKey"/> is given, the same key twice is refused
    /// (<see cref="ErrorCode.Conflict"/>) instead of replayed — a retry must not buy the same stock twice.
    /// </summary>
    public async ValueTask<Result<TradingState>> MutateAsync(string? callKey,
        Func<TradingState, Result<TradingState>> change, CancellationToken cancellationToken)
    {
        Result<TradingState> written = Result<TradingState>.Failure(new(ErrorCode.Internal, "事务没有运行。"));

        var outcome = await atomic.AtomicallyAsync(async token =>
        {
            var read = await ReadAsync(token).ConfigureAwait(false);
            if (!read.Ok || read.Value is null) return Result.Failure(read.Error!);

            var current = read.Value;
            if (callKey is not null)
            {
                if (current.RecentCalls?.Contains(callKey, StringComparer.Ordinal) == true)
                    return Result.Failure(new(ErrorCode.Conflict,
                        "这次调用已经结算过了（同一个 toolCallId 第二次不会重做）。要再买一次，请新的调用。"));
            }

            var changed = change(current);
            if (!changed.Ok || changed.Value is null) return Result.Failure(changed.Error!);

            var next = changed.Value;
            if (callKey is not null)
            {
                var keys = next.RecentCalls ?? [];
                var kept = keys.Count >= TradingState.CallKeyCapacity
                    ? keys.Skip(keys.Count - TradingState.CallKeyCapacity + 1)
                    : keys;
                next = next with { RecentCalls = [.. kept, callKey] };
            }

            var saved = await store.WriteAsync(Scope, WalletKey,
                JsonSerializer.Serialize(next, TradingState.Json), token).ConfigureAwait(false);
            if (!saved.Ok) return saved;

            written = Result<TradingState>.Success(next);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);

        if (!outcome.Ok) return Result<TradingState>.Failure(outcome.Error!);

        var state = written.Value!;
        signals?.Write(new SignalRecord
        {
            Group = "trading",
            Name = callKey is null ? "change" : "trade",
            From = "aln.trading",
            To = new Address("trading", "wallet", "state").ToString(),
            Mechanism = "trading",
            Outcome = "ok",
            Level = SignalLevel.Info,
            Detail = new Dictionary<string, string>
            {
                ["cash"] = state.CashUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                ["revision"] = state.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }
        });
        return Result<TradingState>.Success(state);
    }
}
