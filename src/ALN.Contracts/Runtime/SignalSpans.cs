namespace ALN.Contracts;

/// <summary>
/// What a span says about itself when it starts. Deliberately not a whole <see cref="SignalRecord"/>: the id,
/// the parent, the step and the outcome belong to the log and the scope, and letting a caller fill those in is
/// how a close record ends up pointing at the wrong parent.
/// </summary>
public sealed record SignalOpening(
    string Group,
    string Name,
    string From = "",
    string To = "",
    string Mechanism = "",
    SignalLevel Level = SignalLevel.Info,
    IReadOnlyDictionary<string, string>? Detail = null);

/// <summary>
/// One span: an open record when it starts, a close record when it settles, and nothing else in between —
/// every record written while this is open points at the open record as its parent.
///
/// The point of the pair is not decoration. An open record with no close pointing back at it is the only
/// evidence the log has that something is still running, and "where is it stuck" is the question this log
/// exists to answer. So the open record is written unconditionally (not gated by MinLevel) and is indexed
/// outside the rotating window (see <c>SignalLog.OpenSpans</c>).
///
/// <see cref="Dispose"/> does NOT settle the span. A span whose owner forgot to settle is exactly the
/// unclosed fact worth showing; closing it quietly would turn a stuck call into a normal one.
/// </summary>
public sealed class SignalSpan : IDisposable
{
    private readonly ISignalLog _log;
    private readonly SignalOpening _opening;
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly IDisposable _scope;
    private readonly Guid _id;
    private readonly Guid _stepId;
    private bool _settled;

    private SignalSpan(ISignalLog log, Guid id, Guid stepId, SignalOpening opening, IDisposable scope)
    {
        _log = log;
        _id = id;
        _stepId = stepId;
        _opening = opening;
        _scope = scope;
    }

    /// <summary>The open record's id: the parent of everything written inside this span.</summary>
    public Guid Id => _id;

    public static SignalSpan Open(ISignalLog log, Guid id, Guid stepId, SignalOpening opening)
    {
        // The step has to be resolved here, not inside the scope: an idle caller may pass nothing and rely on
        // the ambient one, and the ambient one is about to be replaced by this span.
        var step = stepId != Guid.Empty ? stepId : SignalScope.StepId ?? Guid.Empty;
        // Parent too, and for the same reason: inside the span, the current record is this record.
        log.Write(new SignalRecord
        {
            Id = id,
            ParentId = SignalScope.CurrentId,
            Group = opening.Group,
            Name = opening.Name,
            StepId = step,
            From = opening.From,
            To = opening.To,
            Mechanism = opening.Mechanism,
            Outcome = SignalTypes.InFlight,
            Level = opening.Level,
            Type = SignalTypes.Open,
            Detail = opening.Detail
        });
        return new SignalSpan(log, id, step, opening, SignalScope.Enter(id, step));
    }

    /// <summary>
    /// Writes the close record: same group/name/from/to/mechanism as the open, outcome and detail from the
    /// caller, duration measured here rather than added up from whatever the caller happened to remember.
    /// A second call is a no-op — a span settles once, and saying so is cheaper than two close records that
    /// disagree.
    /// </summary>
    public void Settle(string outcome, IReadOnlyDictionary<string, string>? detail = null, SignalLevel? level = null)
    {
        if (_settled) return;
        _settled = true;
        _log.Write(new SignalRecord
        {
            Id = Guid.NewGuid(),
            ParentId = _id,
            Group = _opening.Group,
            Name = _opening.Name,
            StepId = _stepId,
            From = _opening.From,
            To = _opening.To,
            Mechanism = _opening.Mechanism,
            Outcome = string.IsNullOrEmpty(outcome) ? "ok" : outcome,
            DurationMs = System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
            Level = level ?? _opening.Level,
            Type = SignalTypes.Close,
            Detail = detail
        });
    }

    /// <summary>Restores the ambient scope. Does not settle (see the type's own note).</summary>
    public void Dispose() => _scope.Dispose();
}
