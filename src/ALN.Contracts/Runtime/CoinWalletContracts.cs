namespace ALN.Contracts;

/// <summary>
/// Lilara's purse as another module sees it: a number, and two ways to move it — never a way to set it.
///
/// <b>Why this exists at all.</b> The purse lives in <c>ALN.Coin</c>, which a plugin is not allowed to reference, and
/// the two verbs that move money (<c>coin.credit</c> / <c>coin.debit</c>) are <c>full</c> — so a module that wanted to
/// take coins had exactly two options, and both were wrong: reach into the implementation (it cannot), or build itself
/// an actor at <c>full</c> and use the control plane's door (an ability it was never granted). This is the third
/// answer: a narrow port, registered by the host, holding only what a paying module needs.
///
/// <b>What it deliberately does not have.</b> No <c>SetAsync</c>, no revision, no bag, no bill. A caller that could
/// write an absolute balance could mint coins without saying so; a caller that could read the bag would be able to
/// spend things it was not given. Both stay inside <c>ALN.Coin</c>, where the bill is written in the same transaction
/// as the number.
///
/// <b>Why <paramref name="reason"/> and <paramref name="actor"/> are required.</b> Every movement this port causes
/// lands in the coin bill, and a bill line that says "−1000" without saying who took it is a line somebody has to
/// investigate. <c>reason</c> is what the entry is for (<c>trade:deposit</c>), <c>actor</c> is who asked
/// (<c>model:s-1</c>, <c>operator</c>) — the same two strings <c>CoinLedger</c> already takes.
///
/// The answer is the balance <b>after</b> the movement, so a caller can report the consequence without a second read
/// that might already disagree with it.
/// </summary>
public interface ICoinWallet
{
    /// <summary>How many coins there are now. Reading is not moving: nothing here writes.</summary>
    ValueTask<Result<long>> BalanceAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Takes coins out. Refused with the missing amount when there are not enough — a sentence a caller can pass on
    /// rather than a number it has to format itself.
    /// </summary>
    ValueTask<Result<long>> DebitAsync(long coins, string reason, string actor, CancellationToken cancellationToken);

    /// <summary>
    /// Puts coins back in. This is the direction that prints money, so who may call it is the coin module's decision
    /// and not this contract's: the port carries the ask, and the host decides whom to hand it to.
    /// </summary>
    ValueTask<Result<long>> CreditAsync(long coins, string reason, string actor, CancellationToken cancellationToken);
}
