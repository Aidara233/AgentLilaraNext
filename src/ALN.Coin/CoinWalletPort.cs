using ALN.Contracts;

namespace ALN.Coin;

/// <summary>
/// The purse as the rest of the process sees it: one number in, two movements out, both of them already described.
///
/// It adds no rules of its own — the ledger's are the purse's rules (positive amounts, enough balance, one transaction
/// per movement, a bill line written in the same write). What it does add is a refusal of its own: an empty
/// <c>reason</c> or <c>actor</c> is sent back, because the port's whole purpose is that every movement it causes
/// arrives in the bill already saying what it was for and who asked. A caller that has not decided those two strings
/// has not decided whether it should be spending Lilara's money.
/// </summary>
public sealed class CoinWalletPort(CoinLedger ledger) : ICoinWallet
{
    public ValueTask<Result<long>> BalanceAsync(CancellationToken cancellationToken) =>
        ledger.BalanceAsync(cancellationToken);

    public ValueTask<Result<long>> DebitAsync(long coins, string reason, string actor,
        CancellationToken cancellationToken) =>
        Move(coins, reason, actor, debit: true, cancellationToken);

    public ValueTask<Result<long>> CreditAsync(long coins, string reason, string actor,
        CancellationToken cancellationToken) =>
        Move(coins, reason, actor, debit: false, cancellationToken);

    private async ValueTask<Result<long>> Move(long coins, string reason, string actor, bool debit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return Result<long>.Failure(new(ErrorCode.Invalid,
                "这笔钱要个理由：账单上每一行都要说得清是谁为什么动的。"));
        if (string.IsNullOrWhiteSpace(actor))
            return Result<long>.Failure(new(ErrorCode.Invalid,
                "这笔钱要个主：账单上不知道是谁动的钱，就是以后要查的钱。"));

        var moved = debit
            ? await ledger.DebitAsync(coins, reason.Trim(), actor.Trim(), cancellationToken).ConfigureAwait(false)
            : await ledger.CreditAsync(coins, reason.Trim(), actor.Trim(), cancellationToken).ConfigureAwait(false);

        return moved.Ok && moved.Value is { } state
            ? Result<long>.Success(state.Balance)
            : Result<long>.Failure(moved.Error ?? new(ErrorCode.Internal, "钱包没有说明为什么没动。"));
    }
}
