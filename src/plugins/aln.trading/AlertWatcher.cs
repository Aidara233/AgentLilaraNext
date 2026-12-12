using System.Globalization;
using ALN.Contracts;
using ALN.Contracts.Sessions;

namespace Aln.Trading;

/// <summary>
/// Wakes the Session that armed a line. Best effort, and never the reason a check fails.
///
/// <b>Why the plugin wakes at all.</b> The alternative — "the script that noticed should wake the model itself" — assumes
/// every price line has a script behind it, and the ones a model arms in a conversation do not. A line that only writes
/// to the signal log is a line that fires into a keyboard nobody is looking at: the whole point of arming it was to be
/// told.
///
/// <b>What keeps that from being a promotion.</b> A wake-up runs the Session at its own level with its own tools; this
/// carries a note and a reason, and nothing about the receiver changes (docs/26 §7.1). The reason is
/// <see cref="ActivationReason.ScheduleDue"/> with the line's id as the schedule name, because that is what it is: a
/// condition somebody wrote down, coming due.
/// </summary>
/// <summary>
/// What a firing line needs from the Session side, and nothing else: wake this one, with this note.
///
/// <b>Why a delegate and not <see cref="ISessionManager"/>.</b> The watcher wakes and does nothing else — it does not
/// read state, list Sessions, stop them or open them. Taking the whole manager would mean this class could grow a
/// second reason to hold it, and every test would have to stand up a thirteen-method interface to check "did it
/// wake the right one".
/// </summary>
public delegate ValueTask<Result> WakeSession(string sessionId, string schedule, string payload,
    CancellationToken cancellationToken);

/// <summary>
/// Wakes the Session that armed a line. Best effort, and never the reason a check fails.
///
/// <b>Why the plugin wakes at all.</b> The alternative — "the script that noticed should wake the model itself" — assumes
/// every price line has a script behind it, and the ones a model arms in a conversation do not. A line that only writes
/// to the signal log is a line that fires into a keyboard nobody is looking at: the whole point of arming it was to be
/// told.
///
/// <b>What keeps that from being a promotion.</b> A wake-up runs the Session at its own level with its own tools; this
/// carries a note and a reason, and nothing about the receiver changes (docs/26 §7.1). The reason is
/// <see cref="ActivationReason.ScheduleDue"/> with the line's id as the schedule name, because that is what it is: a
/// condition somebody wrote down, coming due.
/// </summary>
public sealed class AlertWatcher(WakeSession? wake, ISignalLog? signals = null)
{
    public async ValueTask WakeAsync(IReadOnlyList<TradingDesk.AlertHit> hits, string? callerSession,
        CancellationToken cancellationToken)
    {
        if (hits.Count == 0) return;
        // A host with no Session manager has conversations this package cannot reach: the line still fires and the
        // signal log still says so, which is the honest version of "nobody could be told".
        if (wake is null) return;

        // One wake per Session, with every line that fired for it: two lines crossing together are one piece of news,
        // and the second Activation on a busy Session would only be a Conflict.
        foreach (var group in hits.Where(hit => hit.Alert.SessionId is { Length: > 0 }).GroupBy(hit => hit.Alert.SessionId!))
        {
            // A Session that is calling this check itself is already awake and about to read the answer: waking it
            // would be a Conflict at best and a self-inflicted loop at worst.
            if (string.Equals(group.Key, callerSession, StringComparison.Ordinal)) continue;

            var lines = group.Select(hit => hit.Alert).ToArray();
            var payload = Describe(group.ToArray());
            var woken = await wake(group.Key, $"trading.alert:{lines[0].Id}", payload, cancellationToken)
                .ConfigureAwait(false);

            // Money is not involved and nothing was written: a Session that is busy or gone is a skipped wake-up, not a
            // failed check. The line is already marked fired, so the next check will not try it again.
            signals?.Write(new SignalRecord
            {
                Group = "trading",
                Name = "alert.wake",
                From = "aln.trading",
                To = new Address("session", ALN.Contracts.StateName.Encode(group.Key), "state").ToString(),
                Mechanism = "trading.alerts",
                Outcome = woken.Ok ? "ok" : "skipped",
                Level = woken.Ok ? SignalLevel.Info : SignalLevel.Warn,
                Detail = new Dictionary<string, string>
                {
                    ["alerts"] = string.Join(",", lines.Select(line => line.Id)),
                    ["reason"] = woken.Ok ? "woken" : woken.Error?.Code.ToString() ?? "unknown"
                }
            });
        }
    }

    /// <summary>
    /// What the woken turn is told. Plain sentences rather than a JSON blob because this is read by a model that has to
    /// decide whether the crossing means anything — a summary it can act on, with the numbers it would have looked up.
    /// </summary>
    private static string Describe(IReadOnlyList<TradingDesk.AlertHit> hits)
    {
        var lines = hits.Select(hit =>
            $"{hit.Alert.Symbol} 现价 {TradingDesk.Usd(hit.Quote.Close)}，"
            + $"穿过了你设的 {hit.Alert.Describe()}"
            + (hit.Quote.AgeSeconds > 0 ? $"（这个价是 {hit.Quote.AgeSeconds} 秒前取的）" : "")
            + (hit.Alert.Note is { Length: > 0 } note ? $"；当时记的是：{note}" : ""))
            .ToArray();
        return string.Join("；", lines) + "。要接着盯就重新设一条线，设过的线只触发一次。"
            + $"（{DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC）";
    }
}
