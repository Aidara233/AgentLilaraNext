using System.Text.Json;
using ALN.Contracts;

namespace ALN.Runtime;

/// <summary>
/// Actions a package registered while it started, so unloading that package can take them back.
///
/// The plane has no idea who owns a verb — every <see cref="IControlPlane.Register"/> call looks the same. The owner
/// is therefore recorded by the thing that knows: the loader, which watches the table across one package's start. That
/// is enough because action ids are unique across the process: whatever appeared while a package was starting
/// appeared because of it.
///
/// Not part of <see cref="IControlPlane"/>: a plugin may add a verb, and a plugin must not be able to take one away.
/// </summary>
public interface IActionTableOwner
{
    /// <summary>Every action id the table holds right now — a snapshot, for taking a difference across a package start.</summary>
    IReadOnlySet<string> ActionIds { get; }

    /// <summary>Records that these verbs belong to this package.</summary>
    Result TrackPackage(string packageId, IReadOnlyList<string> actionIds);

    /// <summary>Takes back every verb the package registered. Says success when there was nothing to take back.</summary>
    Result RemovePackage(string packageId);
}

/// <summary>
/// The single execution point. Every front-end — script bindings and the HTTP API alike — reaches
/// actions through here, so authorization, audit and signals cannot be skipped by adding a new
/// transport. It holds no feature logic: handlers are registered by the composition root.
/// </summary>
public sealed class ControlPlane(IAuditSink audit, ISignalLog signalLog) : IControlPlane, IActionTableOwner
{
    private readonly Dictionary<string, Entry> _actions = new(StringComparer.Ordinal);
    /// <summary>Which package put each verb there. Absent means the host itself did, and the host does not go away.</summary>
    private readonly Dictionary<string, HashSet<string>> _owned = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public IReadOnlyList<ActionDescriptor> Catalog
    {
        get { lock (_gate) return _actions.Values.Select(e => e.Descriptor).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray(); }
    }

    public IReadOnlySet<string> ActionIds
    {
        get { lock (_gate) return _actions.Keys.ToHashSet(StringComparer.Ordinal); }
    }

    public Result TrackPackage(string packageId, IReadOnlyList<string> actionIds)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return Result.Failure(new(ErrorCode.Invalid, "A package id is required."));
        lock (_gate)
        {
            if (!_owned.TryGetValue(packageId, out var owned))
                _owned[packageId] = owned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actionId in actionIds ?? []) owned.Add(actionId);
        }
        return Result.Success();
    }

    public Result RemovePackage(string packageId)
    {
        lock (_gate)
        {
            if (!_owned.Remove(packageId, out var owned)) return Result.Success();
            foreach (var actionId in owned) _actions.Remove(actionId);
        }
        return Result.Success();
    }

    public Result Register(ActionDescriptor descriptor, ActionHandler handler)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Id) || string.IsNullOrWhiteSpace(descriptor.Capability))
            return Result.Failure(new(ErrorCode.Invalid, "Action requires an id and a capability."));
        if (handler is null) return Result.Failure(new(ErrorCode.Invalid, "Action requires a handler."));
        return Add(descriptor, new Entry(descriptor, handler, null));
    }

    public Result Register(ActionDescriptor descriptor, AuthorizedActionHandler handler)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Id) || string.IsNullOrWhiteSpace(descriptor.Capability))
            return Result.Failure(new(ErrorCode.Invalid, "Action requires an id and a capability."));
        if (handler is null) return Result.Failure(new(ErrorCode.Invalid, "Action requires a handler."));
        return Add(descriptor, new Entry(descriptor, null, handler));
    }

    private Result Add(ActionDescriptor descriptor, Entry entry)
    {
        // A verb that does not say how deep it is cannot be registered any more. Silence used to mean "full" — which is
        // how `coin.credit` and four rice verbs came to be the deepest thing in the process without anybody writing that
        // down. The depth is now either the family's (a capability in the table) or the verb's (MinLevel), and a module
        // that states neither is refused at start instead of inheriting a level nobody chose.
        if (descriptor.MinLevel is null && !AccessLevels.Known.Contains(descriptor.Capability))
            return Result.Failure(new(ErrorCode.Invalid,
                $"'{descriptor.Id}' names capability '{descriptor.Capability}', which is not in the access table, "
                + "and states no MinLevel: a verb has to say how deep it is. Register that capability in AccessLevels, "
                + "or give the descriptor a MinLevel."));
        lock (_gate)
        {
            if (!_actions.TryAdd(descriptor.Id, entry))
                return Result.Failure(new(ErrorCode.Conflict, $"Action is already registered: {descriptor.Id}"));
        }
        return Result.Success();
    }

    public async ValueTask<Result<JsonElement>> InvokeAsync(Actor actor, string action, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (actor is null) return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "Actor is required."));
        var actionId = action ?? "";
        Entry? entry;
        lock (_gate) _actions.TryGetValue(actionId, out entry);
        if (entry is null)
        {
            // Unknown actions are not an authorization problem: they simply do not exist.
            await RecordAsync(actor, actionId, "unknown", SubjectOf(null, arguments), null, cancellationToken).ConfigureAwait(false);
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, $"Unknown action: {actionId}"));
        }
        // Read before the call: a handler that fails may still have changed something, and the thing it was asked to
        // change is the half of the story that survives.
        var subject = SubjectOf(entry.Descriptor, arguments);
        // Three gates, and they answer three different questions: is this your kind of work (the grant), are you deep
        // enough (the verb's own required level), and was this yours to decide at all (identity). The third is the one
        // no level can buy: a model that minted its own coins would be funding itself, whatever level it was handed.
        if (entry.Descriptor.Only is { } only && !only.Contains(actor.Kind))
        {
            var notYours = $"Actor {actor.Id} is {actor.Kind}, and {actionId} is not something a {actor.Kind} does — "
                + $"it is limited to {string.Join(", ", only)}. This is about who is asking, not how deep they are: "
                + "a higher level does not reach it.";
            await audit.AppendAsync(new(DateTimeOffset.UtcNow, Guid.Empty, actor.Id,
                new Address("control", "action", actionId), actionId, "denied", Describe(subject, notYours)),
                cancellationToken).ConfigureAwait(false);
            await RecordAsync(actor, actionId, "denied", subject, notYours, cancellationToken).ConfigureAwait(false);
            return Result<JsonElement>.Failure(new(ErrorCode.Denied, notYours));
        }
        // One gate, answered by the descriptor: is this your kind of work (the grant), and are you deep enough (the
        // verb's own required level — `MinLevel` when it says one, the family's level otherwise). It used to also ask
        // <see cref="AccessLevels.Of"/> through <see cref="Actor.Allows"/>, which made the family's depth a second,
        // contradicting answer: a verb that stated a shallower level than its unregistered family was registered fine
        // and then refused at call time.
        if (!actor.IsGranted(entry.Descriptor.Capability) || actor.Level < entry.Descriptor.RequiredLevel)
        {
            // Two refusals that read differently, because a caller can act on exactly one of them: "not your kind of
            // work" is a wiring mistake or a role that has not been granted yet, while "not your depth" is a job for
            // somebody else. Flattening them into one message teaches the model to retry the wrong thing.
            var required = entry.Descriptor.RequiredLevel;
            var reason = actor.IsGranted(entry.Descriptor.Capability) && actor.Level < required
                ? $"Actor {actor.Id} is at {AccessLevels.Describe(actor.Level)}; {actionId} needs "
                  + $"{AccessLevels.Describe(required)}. Somebody at that level has to run this one."
                : $"Actor {actor.Id} lacks capability {entry.Descriptor.Capability}.";
            await audit.AppendAsync(new(DateTimeOffset.UtcNow, Guid.Empty, actor.Id,
                new Address("control", "action", actionId), actionId, "denied", Describe(subject, reason)),
                cancellationToken).ConfigureAwait(false);
            await RecordAsync(actor, actionId, "denied", subject, reason, cancellationToken).ConfigureAwait(false);
            return Result<JsonElement>.Failure(new(ErrorCode.Denied, reason));
        }

        try
        {
            // "You may delegate" must not become "you may promote yourself". A verb that hands out a level names the
            // argument carrying it, and this is the one place that compares it with the caller's own — a handler that
            // had to remember the rule would be a hole nobody could see from the outside.
            if (entry.Descriptor.AssignsLevel is { Length: > 0 } assigns
                && AssignedLevel(assigns, arguments) is { } handed && handed > actor.Level)
            {
                var overreach = $"Actor {actor.Id} is at {AccessLevels.Describe(actor.Level)} and cannot hand out "
                    + $"{AccessLevels.Describe(handed)}: a level may only be given away at or below your own.";
                await audit.AppendAsync(new(DateTimeOffset.UtcNow, Guid.Empty, actor.Id,
                    new Address("control", "action", actionId), actionId, "denied", Describe(subject, overreach)),
                    cancellationToken).ConfigureAwait(false);
                await RecordAsync(actor, actionId, "denied", subject, overreach, cancellationToken).ConfigureAwait(false);
                return Result<JsonElement>.Failure(new(ErrorCode.Denied, overreach));
            }

            var result = entry.Authorized is { } authorized
                ? await authorized(actor, arguments, cancellationToken).ConfigureAwait(false)
                : await entry.Handler!(arguments, cancellationToken).ConfigureAwait(false);
            await audit.AppendAsync(new(DateTimeOffset.UtcNow, Guid.Empty, actor.Id,
                new Address("control", "action", actionId), actionId, result.Ok ? "allowed" : "failed",
                Describe(subject, result.Ok ? null : result.Error?.Message)), cancellationToken).ConfigureAwait(false);
            await RecordAsync(actor, actionId, result.Ok ? "ok" : "failed", subject, result.Error?.Message, cancellationToken)
                .ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await audit.AppendAsync(new(DateTimeOffset.UtcNow, Guid.Empty, actor.Id,
                new Address("control", "action", actionId), actionId, "failed", Describe(subject, ex.Message)),
                cancellationToken).ConfigureAwait(false);
            await RecordAsync(actor, actionId, "failed", subject, ex.Message, cancellationToken).ConfigureAwait(false);
            return Result<JsonElement>.Failure(new(ErrorCode.Unavailable, $"Action failed: {actionId}", ex.Message));
        }
    }

    /// <summary>
    /// The level an argument asks to hand out, or null when it says nothing readable — absent and unreadable both mean
    /// "no opinion here", and the handler answers for its own arguments. Only a value above the caller's is this
    /// class's business.
    /// </summary>
    private static AccessLevel? AssignedLevel(string argument, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(argument, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) && Enum.IsDefined((AccessLevel)number)
                => (AccessLevel)number,
            JsonValueKind.String when Enum.TryParse<AccessLevel>(value.GetString(), ignoreCase: true, out var named)
                => named,
            _ => null
        };
    }

    /// <summary>
    /// The argument the action says names the thing it acts on, as text. An action that does not say which argument
    /// that is gets no subject rather than a guess: recording the wrong field is worse than recording none, because
    /// the record then reads like an answer.
    /// </summary>
    private static string? SubjectOf(ActionDescriptor? descriptor, JsonElement arguments)
    {
        if (descriptor?.Subject is not { Length: > 0 } name) return null;
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        if (!arguments.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when value.TryGetProperty("address", out var address) && address.ValueKind == JsonValueKind.String
                => address.GetString(),
            _ => null
        };
    }

    private static string? Describe(string? subject, string? message) => (subject, message) switch
    {
        (null, null) => null,
        (null, { } only) => only,
        ({ } who, null) => $"subject={who}",
        ({ } who, { } why) => $"subject={who}; {why}"
    };

    private ValueTask RecordAsync(Actor actor, string action, string outcome, string? subject, string? message,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string>? detail = null;
        if (subject is not null || message is not null)
        {
            detail = new Dictionary<string, string>(StringComparer.Ordinal);
            // The subject is what makes "who changed what" a question with an answer. The arguments themselves are
            // deliberately not recorded: one of them may be a credential, and a log is the last place that belongs.
            if (subject is not null) detail["subject"] = subject;
            if (message is not null) detail["message"] = message;
        }
        signalLog.Write(new()
        {
            Group = "control",
            Name = action,
            From = actor.Id,
            Mechanism = "invoke",
            Outcome = outcome,
            Level = outcome == "ok" ? SignalLevel.Info : SignalLevel.Warn,
            Detail = detail
        });
        return ValueTask.CompletedTask;
    }

    private sealed record Entry(ActionDescriptor Descriptor, ActionHandler? Handler, AuthorizedActionHandler? Authorized);
}
