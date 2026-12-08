using System.Text.Json;
using ALN.Contracts;

namespace ALN.Runtime;

/// <summary>
/// The adapter verbs, declared by the manager that implements them.
///
/// Same reason as the Channel's: the host used to implement every verb in the system, so it had to know how an adapter
/// spec is validated, what a direction typo should do, and which type tree decides whether a type can be built at all.
/// The manager already knew all three.
/// </summary>
public sealed partial class AdapterManager
{
    public const string ToolHint = "Create one instance with adapters.create (not modules.load: that one loads an "
        + "existing directory into the graph).";

    /// <summary>Registers this module's actions. Called once, by whoever built the manager.</summary>
    public Result RegisterActions(IControlPlane plane)
    {
        if (plane is null) return Result.Failure(new(ErrorCode.Invalid, "A control plane is required."));
        var registrations = new (ActionDescriptor Descriptor, ActionHandler Handler)[]
        {
            (new(AdapterActions.List, "List adapters without credentials: what each one claims to be, and — when the "
                    + "adapter can tell — who it actually is and whether the connection is up.", Capabilities.AdaptersRead, false,
                ParamsJson: """{"type":"object","properties":{},"additionalProperties":false}"""),
                (_, _) => ValueTask.FromResult(Result<JsonElement>.Success(ActionArgs.JsonOf(List().Select(a => new
                {
                    address = a.Address.ToString(),
                    platform = a.Descriptor.PlatformId,
                    // The declared label, and — when the adapter can learn it — who it actually is.
                    account = Identity(a.Address)?.AccountId ?? a.Descriptor.AccountId,
                    declaredAccount = a.Descriptor.AccountId,
                    displayName = Identity(a.Address)?.DisplayName,
                    direction = a.Descriptor.Direction.ToString(),
                    state = a.State.ToString(),
                    // Whether the connection behind the state is actually up. Null when the adapter type has no opinion,
                    // so "false" never means "unknown".
                    connected = Health(a.Address)?.Connected,
                    detail = Health(a.Address)?.HealthDetail
                }))))),

            (new(AdapterActions.Start, "Start one adapter.", Capabilities.AdaptersControl, true,
                ParamsJson: AddressArgs("The adapter to start."), Subject: "address"),
                (arguments, ct) => ChangeRunningAsync(arguments, ct, running: true)),
            (new(AdapterActions.Stop, "Stop one adapter.", Capabilities.AdaptersControl, true,
                ParamsJson: AddressArgs("The adapter to stop."), Subject: "address"),
                (arguments, ct) => ChangeRunningAsync(arguments, ct, running: false)),

            (new(AdapterActions.Destroy, "Destroy one adapter instance and forget its spec. Its mailbox directory stays on "
                    + "disk: the mail in it is not the manager's to throw away.", Capabilities.AdaptersControl, true,
                ParamsJson: AddressArgs("The adapter to destroy."), Subject: "address"), DestroyAdapterAsync)
        };

        foreach (var (descriptor, handler) in registrations)
        {
            var registered = plane.Register(descriptor, handler);
            if (!registered.Ok) return registered;
        }

        // Creating an instance is a model's own work; writing down the depth of the raw door inside it is not.
        //
        // rawActions / rawAccess decide which of the platform's own verbs a model may call at all, and that is a
        // deployment's decision — the kind that gets written into a file somebody reads (docs/07 §9, I-30). Until
        // 2026-11-16 an agent-level caller could name them itself while creating, which made the door exactly as deep as
        // the caller wanted it: "which verbs a model may call" was answered by the model. A ceremony that the same
        // caller can lower for itself is not a ceremony.
        //
        // So this verb takes the actor, and below operator the two fields are refused rather than quietly replaced by
        // defaults: a spec that does not say what it does is worse than a refusal that says why. An adapter created
        // without them keeps the door at full with no exceptions, which is the strict reading — it runs, and its raw
        // path stays a person's.
        var created = plane.Register(
            new(AdapterActions.Create, "Create one adapter instance from its own arguments. " + ToolHint
                    + " The instance is named by the caller, or after its type with a fresh suffix.",
                Capabilities.AdaptersControl, true,
                ParamsJson: """
                {"type":"object","properties":{
                  "type":{"type":"string","description":"A concrete adapter type, e.g. adapter.file or adapter.qq."},
                  "instance":{"type":"string","description":"The instance name. Default: a fresh suffix."},
                  "platform":{"type":"string","description":"Platform id. Default: the type's own name (\"file\")."},
                  "account":{"type":"string","description":"Account id on that platform. Default: the instance name."},
                  "direction":{"type":"string","enum":["inbound","outbound","both"],"description":"Which half may be used. Default both."},
                  "settings":{"type":"object","description":"Flat string map owned by the adapter type. Optional."},
                  "rawActions":{"type":"object","description":"Operator (L1) and above only. The platform's own verbs this instance will pass through, and the level each may be called at: {\"get_group_list\":\"agent\",\"set_group_ban\":\"operator\"}. Omitted = the door's level below applies. Optional."},
                  "rawAccess":{"type":"string","enum":["agent","operator","full"],"description":"Operator (L1) and above only. The level every verb rawActions does not name sits at. Default full — the strictest reading of silence. Optional."}},
                 "required":["type"],"additionalProperties":false}
                """, Subject: "instance"),
            CreateAdapterAsync);
        if (!created.Ok) return created;

        // The platform's own verbs. Its level is decided per verb from the instance's own rawActions, which is why this one
        // takes the actor: the plane's gate can only compare against a number fixed in code, and the number here is a
        // person's line in a file.
        return plane.Register(
            new(AdapterActions.Raw,
                "One of the platform's own operations, passed through verbatim — the ones we never wrapped: get_group_list, "
                + "set_group_ban, get_stranger_info, and whatever else the bridge on the other end offers. Only the verbs an "
                + "instance lists under rawActions are reachable this way, each at the level written there (default: an "
                + "operator's). The answer is the platform's own data; nothing here translates, filters or retries.",
                Capabilities.AdaptersRaw, true,
                ParamsJson: """
                {"type":"object","properties":{
                  "address":{"type":"string","description":"The adapter instance, e.g. adapter.qq#qq-1."},
                  "action":{"type":"string","description":"The platform's own verb, e.g. get_group_list. Passed as-is."},
                  "params":{"type":"object","description":"That verb's own parameters, passed as-is. Optional."}},
                 "required":["address","action"],"additionalProperties":false}
                """, Subject: "action"),
            RawAsync);
    }

    /// <summary>
    /// One platform operation, with the caller checked against the verb's own level.
    ///
    /// The level of a verb is data, so this is the only place it can be enforced: the plane compares the caller against
    /// one number fixed in code, and there is no such number here. A verb the instance never listed is an operator's,
    /// which is the safe reading of silence — and it is said out loud, with the line that would open it, because a
    /// refusal a caller cannot act on is a refusal that gets bypassed.
    /// </summary>
    private async ValueTask<Result<JsonElement>> RawAsync(Actor actor, JsonElement arguments, CancellationToken ct)
    {
        if (!arguments.TryReadText("address", out var addressText) || addressText.Trim().Length == 0)
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "adapters.raw requires 'address'."));
        if (!arguments.TryReadText("action", out var action) || action.Trim().Length == 0)
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "adapters.raw requires 'action'."));
        if (!Address.TryParse(addressText.Trim(), out var address))
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, $"Not an address: {addressText}"));

        LiveAdapter? live;
        lock (_gate) _adapters.TryGetValue(IdOf(address), out live);
        if (live is null)
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, $"No adapter answers to {address}."));

        var verb = action.Trim();
        // Named verbs win; everything else sits at the door's level, which is Full unless the instance lowered it. This is
        // the convenience door, so its default is the deepest level and the only direction a configuration can move is down.
        var needed = live.Spec.RawActions is { } listed && listed.TryGetValue(verb, out var level)
            ? level
            : live.Spec.RawAccess;
        if (actor.Level < needed)
            return Result<JsonElement>.Failure(new(ErrorCode.Denied,
                $"{verb} on {address} is {AccessLevels.Describe(needed)}; you are {AccessLevels.Describe(actor.Level)}. "
                + $"Two ways down: the instance's \"rawAccess\" for the whole door, or \"rawActions\": {{ \"{verb}\": \"agent\" }} "
                + "for this verb alone.", null, false));

        if (live.Adapter is not IRawAdapter raw)
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                $"{address} ({live.TypeId}) does not pass raw operations through: only adapters whose platform has verbs we "
                + "do not model implement that."));

        var parameters = arguments.TryGetProperty("params", out var given) && given.ValueKind == JsonValueKind.Object
            ? given
            : JsonSerializer.SerializeToElement(new { });
        return await raw.RawAsync(verb, parameters, ct).ConfigureAwait(false);
    }

    private static string AddressArgs(string description) =>
        """{"type":"object","properties":{"address":{"type":"string","description":"DESCRIPTION"}},"required":["address"],"additionalProperties":false}"""
            .Replace("DESCRIPTION", description, StringComparison.Ordinal);

    private async ValueTask<Result<JsonElement>> ChangeRunningAsync(JsonElement arguments, CancellationToken ct, bool running)
    {
        var target = arguments.ReadAddress("address");
        if (!target.Ok) return Result<JsonElement>.Failure(target.Error!);
        var changed = running
            ? await StartAsync(target.Value, ct).ConfigureAwait(false)
            : await StopAsync(target.Value, ct).ConfigureAwait(false);
        return changed.Ok
            ? Result<JsonElement>.Success(ActionArgs.JsonOf(new { address = target.Value.ToString(), state = running ? "running" : "stopped" }))
            : Result<JsonElement>.Failure(changed.Error!);
    }

    /// <summary>
    /// Whether the arguments name how deep the raw door sits. A key that is present but says nothing — <c>{}</c>, null —
    /// is not a name, so the caller is not refused for having sent it; a client that always sends the field is normal.
    /// </summary>
    private static bool NamesTheDoor(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        if (arguments.TryGetProperty("rawAccess", out var access) &&
            access.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            return true;
        return arguments.TryGetProperty("rawActions", out var actions) &&
               actions.ValueKind == JsonValueKind.Object &&
               actions.EnumerateObject().Any();
    }

    /// <summary>
    /// Creates one adapter from a form's worth of arguments.
    ///
    /// The address is built from the type and the instance name, never from an argument that spells it out (see
    /// <see cref="ActionArgs.BuildAddress"/>). The type is checked against the type tree here rather than only in the
    /// action, so a create from anywhere is judged the same way.
    /// </summary>
    private async ValueTask<Result<JsonElement>> CreateAdapterAsync(Actor actor, JsonElement arguments, CancellationToken ct)
    {
        if (!arguments.TryReadText("type", out var typeId) || typeId.Trim().Length == 0)
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, "adapters.create requires 'type'."));
        var type = typeId.Trim();
        if (!_types.IsAssignableTo(type, "adapter"))
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, $"Not an adapter type: {type}"));
        if (!_types.IsConcrete(type))
            return Result<JsonElement>.Failure(new(ErrorCode.Invalid, $"Adapter type is not registered in this process: {type}"));

        // C-01: an instance is named when it is created and never renamed. A caller may name it; if it does not, the name
        // is the type's own prefix plus a fresh suffix — readable to a person, never parsed by the code.
        var instanceName = arguments.TryReadText("instance", out var asked) && asked.Trim().Length > 0
            ? asked.Trim()
            : ModuleId.NewSuffix();
        var address = ActionArgs.BuildAddress(type, instanceName);
        if (!address.Ok) return Result<JsonElement>.Failure(address.Error!);

        var platform = arguments.TryReadText("platform", out var platformText) && platformText.Trim().Length > 0
            ? platformText.Trim()
            : address.Value.Kind!;
        var account = arguments.TryReadText("account", out var accountText) && accountText.Trim().Length > 0
            ? accountText.Trim()
            : instanceName;
        // Direction decides which half of IChatAdapter anyone may call, so a typo must be refused rather than defaulted:
        // "inboud" quietly becoming Both turns an inbound-only account into a sender.
        var direction = AdapterDirection.Both;
        if (arguments.TryReadText("direction", out var directionText) && directionText.Trim().Length > 0)
        {
            if (!Enum.TryParse<AdapterDirection>(directionText.Trim(), ignoreCase: true, out direction) || !Enum.IsDefined(direction))
                return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                    $"adapters.create 'direction' must be inbound, outbound or both, not '{directionText}'."));
        }

        var settings = arguments.ReadTextMap("settings", out var settingsError);
        if (settingsError is not null) return Result<JsonElement>.Failure(settingsError);

        // The door's depth, when the caller named one. This is the one part of a create that is not the caller's own
        // work: it answers "which of the platform's verbs may a model reach here", and a caller that can answer that for
        // itself can open the door a person closed (docs/07 §9.1, I-30). Refused rather than clamped — an instance whose
        // spec silently says something other than what the call said is a spec nobody can reason about later.
        //
        // A field that is present but says nothing ("rawActions": {} or null) is not a decision, and is not refused:
        // a client that always sends the key should not be made to strip it to create an instance.
        if (actor.Level < AccessLevel.Operator && NamesTheDoor(arguments))
            return Result<JsonElement>.Failure(new(ErrorCode.Denied,
                $"{AccessLevels.Describe(actor.Level)} may create an adapter, but not name its raw door: rawAccess and "
                + $"rawActions are {AccessLevels.Describe(AccessLevel.Operator)} work, because they decide which of the "
                + "platform's own verbs a model may call. Leave both out and the door stays at full (no verb reachable "
                + "at your level); a person can open it afterwards by writing those two fields into the instance's spec.",
                null, false));

        // The platform verbs this instance will pass through, and how deep each sits. Written here rather than derived:
        // which of OneBot's actions a model may call is a decision, and a decision belongs in a file somebody reads.
        var rawActions = new Dictionary<string, AccessLevel>(StringComparer.Ordinal);
        if (arguments.TryGetProperty("rawActions", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in raw.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<AccessLevel>(entry.Value.GetString(), ignoreCase: true, out var verbLevel) ||
                    !Enum.IsDefined(verbLevel))
                    return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                        $"rawActions.{entry.Name} must be agent, operator or full, not '{entry.Value}'."));
                rawActions[entry.Name] = verbLevel;
            }
        }

        // The door's level for this instance. Full unless asked otherwise: the raw path is a convenience, so its default is
        // the deepest level, and a configuration can only lower it.
        var rawAccess = AccessLevel.Full;
        if (arguments.TryReadText("rawAccess", out var rawAccessText) && rawAccessText.Trim().Length > 0)
        {
            if (!Enum.TryParse<AccessLevel>(rawAccessText.Trim(), ignoreCase: true, out rawAccess) ||
                !Enum.IsDefined(rawAccess))
                return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                    $"adapters.create 'rawAccess' must be agent, operator or full, not '{rawAccessText}'."));
        }

        var spec = new AdapterSpec(address.Value, new AdapterDescriptor(platform, account, direction), type, settings,
            rawActions.Count > 0 ? rawActions : null, rawAccess);
        var created = await CreateAsync(spec, ct).ConfigureAwait(false);
        if (!created.Ok || created.Value is null)
            return Result<JsonElement>.Failure(created.Error ?? new(ErrorCode.Unavailable, "Adapter could not be created."));
        return Result<JsonElement>.Success(ActionArgs.JsonOf(new
        {
            address = address.Value.ToString(),
            type,
            platform,
            account,
            direction = direction.ToString().ToLowerInvariant(),
            // An adapter is created stopped and has to be started to do anything; saying so here is the difference
            // between "your adapter is broken" and "your adapter is waiting".
            note = "created stopped: call adapters.start to connect it"
        }));
    }

    private async ValueTask<Result<JsonElement>> DestroyAdapterAsync(JsonElement arguments, CancellationToken ct)
    {
        var target = arguments.ReadAddress("address");
        if (!target.Ok) return Result<JsonElement>.Failure(target.Error!);
        var destroyed = await DestroyAsync(target.Value, ct).ConfigureAwait(false);
        return destroyed.Ok
            ? Result<JsonElement>.Success(ActionArgs.JsonOf(new { address = target.Value.ToString(), destroyed = true }))
            : Result<JsonElement>.Failure(destroyed.Error!);
    }

    private IAdapterIdentity? Identity(Address address)
    {
        var found = Get(address);
        return found.Ok ? found.Value as IAdapterIdentity : null;
    }

    /// <summary>The optional health half: the state says whether somebody asked it to run, this says whether it is up.</summary>
    private IAdapterHealth? Health(Address address)
    {
        var found = Get(address);
        return found.Ok ? found.Value as IAdapterHealth : null;
    }
}
