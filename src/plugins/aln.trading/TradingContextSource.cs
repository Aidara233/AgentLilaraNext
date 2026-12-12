using System.Globalization;
using System.Text;
using ALN.Contracts;
using ALN.Contracts.Sessions;

namespace Aln.Trading;

/// <summary>
/// The account as the round sees it: one line, rebuilt every round, and the same rule the purse's line follows — a
/// floating block may be rendered more than once and must have no effect, so nothing here writes and nothing here
/// fetches. Prices come from whatever the last real call already cached; a holding with no cached price is shown at
/// what it cost, which contributes no invented profit.
///
/// <b>Why it is worth a line every round.</b> A model that has to spend a tool call to find out whether it has cash
/// left cannot weigh a decision against a budget: it either skips the check (and gets refused at the order) or checks
/// every time (and every check is a credit). One free line is what turns "trade" into "manage a position".
/// </summary>
public sealed class TradingContextSource(TradingDesk desk, UniverseStore universe, TradingLedger ledger)
    : IFloatingContextSource
{
    public string Id => "aln.trading";

    /// <summary>The section it renders into — its own block, after the purse's, because they are two pockets.</summary>
    public const string Section = "trading";

    public async ValueTask<Result<IReadOnlyList<RoundContextContribution>>> CollectAsync(RoundContextRequest request,
        CancellationToken cancellationToken)
    {
        var status = await desk.StatusAsync(live: false, cancellationToken).ConfigureAwait(false);
        // An account nobody can read is not worth a broken round: the model simply does not see the line this round,
        // and the money is still there when the file is fixed.
        if (!status.Ok || status.Value is null) return Result<IReadOnlyList<RoundContextContribution>>.Success([]);

        var read = await ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.Ok || read.Value is null) return Result<IReadOnlyList<RoundContextContribution>>.Success([]);

        // Nothing has ever happened on this account, and saying "净值 0.00" every round is a reminder of a feature that
        // is off. The line appears when there is something to say.
        if (read.Value.Revision == 0 && read.Value.Positions.Count == 0 && read.Value.CashUsd == 0m)
            return Result<IReadOnlyList<RoundContextContribution>>.Success([]);

        var allowed = await universe.ReadAsync(cancellationToken).ConfigureAwait(false);

        var view = status.Value;
        var line = new StringBuilder();
        line.Append("模拟盘：").Append(TradingDesk.Usd(view.EquityUsd)).Append(" 美元");
        line.Append(view.ProfitUsd >= 0 ? "（+" : "（").Append(TradingDesk.Usd(view.ProfitUsd)).Append(" / ")
            .Append(view.ProfitPercent.ToString("0.##", CultureInfo.InvariantCulture)).Append("%）");
        line.Append(" · 现金 ").Append(TradingDesk.Usd(view.CashUsd));
        if (view.Holdings.Count > 0)
        {
            line.Append(" · 持仓 ");
            line.Append(string.Join('、', view.Holdings.Select(holding =>
                $"{holding.Symbol}×{holding.Quantity.ToString("0.####", CultureInfo.InvariantCulture)}"
                + (holding.Priced
                    // No cached price means no percentage: "0%" would be this line inventing a flat day out of a cache miss.
                    ? $"({(holding.ProfitPercent >= 0 ? "+" : "")}{holding.ProfitPercent.ToString("0.##", CultureInfo.InvariantCulture)}%)"
                    : "（价格未取）"))));
        }

        if (allowed.Ok && allowed.Value is { } pool && pool.Whitelist.Count > 0)
            line.Append(" · 可交易 ").Append(pool.Whitelist.Count).Append(" 只");
        else
            line.Append(" · 名单是空的（要人工加票）");

        return Result<IReadOnlyList<RoundContextContribution>>.Success(
            [new RoundContextContribution("aln.trading", Section, line.ToString())]);
    }
}
