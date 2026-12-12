namespace ALN.Contracts;

/// <summary>
/// One place this process is allowed to reach, <b>named</b>.
///
/// The name is the whole interface. A caller never holds a URL: it says "use <c>docs</c> and fetch <c>/release-notes</c>",
/// and which host that is stays a fact about configuration. That is the same trade <see cref="IFileSystemAccess"/> makes
/// with scopes and <see cref="ISshAccess"/> makes with <see cref="SshTarget"/> — and it is the reason there is no
/// parameter anywhere in this file that could carry <c>https://example.com</c>.
///
/// A caller that could name a host could reach a host; a caller that can only name a target reaches exactly what a
/// person wrote down. Whatever is reached, the audit line says the target's name, so "who fetched what" stays readable
/// without keeping a copy of the URL (which is where credentials like to hide — see <see cref="SecretRef"/>).
/// </summary>
/// <param name="Base">Scheme, host and port. <b>Never carries user information</b> (<c>https://user:pw@host/</c> is
/// refused when the configuration is read): the credential belongs in <paramref name="SecretRef"/>, where it can be
/// kept out of logs, out of audits and out of anything that displays a target.</param>
/// <param name="SecretRef">
/// The name of a secret in <see cref="ISecretStore"/>, injected by the implementation at the moment of the request.
/// Nothing in this contract returns it, and no response echoes it: a caller that has the target's name still cannot
/// read the key that target uses.
/// </param>
/// <param name="SecretScheme">
/// How that credential is presented — see <see cref="NetSecretScheme"/>. It changes nothing about where the call goes:
/// the scheme is a shape of the header, not a second destination.
/// </param>
public sealed record NetTarget(string Name, Uri Base, NetPolicy Policy, string? SecretRef = null,
    NetSecretScheme SecretScheme = NetSecretScheme.Bearer)
{
    public override string ToString() => Name;
}

/// <summary>
/// How a stored credential is presented on the wire.
///
/// This exists because <see cref="NetTarget.SecretRef"/> used to have exactly one answer — <c>Authorization: Bearer</c>
/// — and a whole family of key-based APIs does not take that: Twelve Data, and many of its neighbours, read
/// <c>Authorization: apikey &lt;key&gt;</c>. Without a second shape the only way to reach them was to put the key in the
/// query string, which is where this surface refuses to send credentials (the path is what the audit line keeps).
///
/// A closed set, not a free-form header: "write any header you like" is the generic HTTP client this file is not.
/// A third value is one row here plus one case at the injection point, and it is added when somebody actually needs it.
/// </summary>
public enum NetSecretScheme
{
    /// <summary><c>Authorization: Bearer &lt;secret&gt;</c> — the default, and what the port did before this choice
    /// existed, so every target somebody wrote earlier keeps working unchanged.</summary>
    Bearer = 0,

    /// <summary><c>Authorization: apikey &lt;secret&gt;</c> — a key presented as the authorization scheme itself.</summary>
    ApiKey,
}

/// <summary>
/// The two spellings of <see cref="NetSecretScheme"/>: one for a file and an answer (<c>bearer</c>, <c>apikey</c>),
/// one for the header. Kept in the contracts because three places have to agree — the file parser, the verb that edits
/// it, and the port that sends it — and a second copy of this rule is how one of them quietly starts lying.
/// </summary>
public static class NetSecretSchemes
{
    public const string BearerWireName = "bearer";
    public const string ApiKeyWireName = "apikey";

    /// <summary>The values a person may write in <c>secretScheme</c>, in the order an answer lists them.</summary>
    public static IReadOnlyList<string> WireNames { get; } = [BearerWireName, ApiKeyWireName];

    public static string WireName(NetSecretScheme scheme) =>
        scheme == NetSecretScheme.ApiKey ? ApiKeyWireName : BearerWireName;

    /// <summary>
    /// Case-insensitive on purpose: an enumerated value read by a person is not a place to be strict about capital
    /// letters, and the difference between <c>Bearer</c> and <c>bearer</c> is not a decision anybody meant to make.
    /// </summary>
    public static bool TryParse(string? text, out NetSecretScheme scheme)
    {
        scheme = NetSecretScheme.Bearer;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;
        if (string.Equals(trimmed, BearerWireName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(trimmed, ApiKeyWireName, StringComparison.OrdinalIgnoreCase)) return false;
        scheme = NetSecretScheme.ApiKey;
        return true;
    }

    /// <summary>
    /// The header value one secret becomes. <c>Bearer</c> keeps its capital letter: the scheme name is
    /// case-insensitive by RFC 7235, but a header that changes case for no reason is a change somebody has to debug.
    /// </summary>
    public static string AuthorizationValue(NetSecretScheme scheme, string secret) =>
        (scheme == NetSecretScheme.ApiKey ? ApiKeyWireName : "Bearer") + " " + secret;
}

/// <summary>
/// What one target may be used for. Every field defaults to the narrow answer, because the only thing a target is
/// asked to prove is that a person meant it.
///
/// These are per-target rather than global on purpose: a documentation mirror and a status endpoint need different
/// ceilings, and a shared number would end up sized for the loosest caller.
/// </summary>
public sealed record NetPolicy
{
    /// <summary>Methods allowed by name. Anything not listed is refused with the list in the answer.</summary>
    public IReadOnlyList<string> Methods { get; init; } = ["GET", "HEAD"];

    /// <summary>
    /// Path prefixes, matched on a segment boundary (<c>/api</c> does not allow <c>/apifoo</c>). Empty means "any path
    /// on this target" — the target itself is already the narrowing, and a path list is for when it is not enough.
    /// </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>
    /// Request headers a caller may set. <b>Empty means any</b> — the same rule <see cref="Paths"/> follows, because
    /// two lists that both mean "narrow it down" should not disagree about what an empty one means. <c>Host</c>,
    /// <c>Authorization</c>, <c>Cookie</c>, <c>Content-Length</c>, <c>Transfer-Encoding</c> and <c>Connection</c> are
    /// refused even when listed: the first three are how a caller would talk to a different server than the one this
    /// target names, and the last three let a caller reshape the framing a proxy will see.
    /// </summary>
    public IReadOnlyList<string> Headers { get; init; } = [];

    /// <summary>
    /// Largest response this target will hand back whole. Beyond it the answer is marked truncated (or refused, when
    /// the caller asked for the complete body) — never silently short, because a short document and a complete one
    /// look the same once they are text.
    /// </summary>
    public int MaxResponseBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Total time for the call, DNS and connect and body included. Not a socket read timeout: "the request took a
    /// minute in twelve pieces" is still a request that took a minute.
    /// </summary>
    public int TimeoutSeconds { get; init; } = 15;

    /// <summary>
    /// Redirects are not followed by default. A redirect is the classic way around an allowlist: the permitted host
    /// answers <c>302 https://elsewhere</c>, and a client that follows it has just visited an address nobody approved.
    /// </summary>
    public bool FollowRedirects { get; init; }

    public int MaxRedirects { get; init; }

    /// <summary>Calls per minute, counted over a sliding window across every caller of this target.</summary>
    public int CallsPerMinute { get; init; } = 30;

    /// <summary>Requests allowed in flight at once for this target.</summary>
    public int MaxConcurrent { get; init; } = 2;

    /// <summary>
    /// Whether this target may resolve to a loopback, private or link-local address.
    ///
    /// Off by default, and deliberately so: an allowlist says <i>which name</i>, not <i>which address that name
    /// resolves to</i>. A permitted host that starts answering <c>127.0.0.1</c> (or a hostname an attacker controls
    /// that answers <c>169.254.169.254</c>) would otherwise turn this port into a scanner for everything the machine
    /// can reach. A person who really does mean "the model server on this box" says so, per target.
    /// </summary>
    public bool AllowPrivate { get; init; }
}

/// <summary>
/// One request, described relative to a target. There is no URL field and no absolute path field — by construction,
/// not by validation.
/// </summary>
/// <param name="Target">The target's name, as it appears in configuration. Unknown names are refused, and the refusal
/// does not echo what was asked for.</param>
/// <param name="Path">Path and query, relative to the target's base (<c>/v1/items?page=2</c>). Must start with
/// <c>/</c>; must not be absolute, must not contain a scheme, and must not try to climb out with <c>..</c>.</param>
/// <param name="Body">Bytes for the methods that take one. Empty for <c>GET</c>/<c>HEAD</c>.</param>
/// <param name="MaxBytes">A ceiling below the target's own, when one call wants less. Never above it.</param>
/// <param name="Caller">
/// Who to write into the audit line — a Session id, a module id, a script instance. Null means "somebody who did not
/// say", which is recorded as such: the audit answers "who fetched this", and an answer of "unknown" is a fact worth
/// having rather than a hole filled with a guess.
/// </param>
public sealed record NetRequest(
    string Target,
    string Method,
    string Path,
    IReadOnlyDictionary<string, string>? Headers = null,
    ReadOnlyMemory<byte>? Body = null,
    int? MaxBytes = null,
    int? TimeoutSeconds = null,
    string? Caller = null);

/// <summary>
/// What came back. A 404 or a 500 is a success here: the far side answered, which is the only question this surface
/// settles. Whether that answer is an error belongs to whoever asked.
/// </summary>
/// <param name="Bytes">Bytes actually handed back, after any truncation.</param>
/// <param name="Truncated">Set by whoever applied the limit, never inferred from a short body.</param>
/// <param name="FinalUri">Where the answer actually came from — differs from the request only when redirects were
/// allowed, and is reported so a caller can see that it was moved.</param>
/// <param name="Headers">
/// The response headers, flattened. Present because a raw caller needs them and a page reader ignores them: "what did
/// the server say about itself" is a different question from "what did the page say", and only one of them is content.
/// </param>
public sealed record NetResponse(
    int Status,
    string? ContentType,
    string Text,
    long Bytes,
    bool Truncated,
    Uri FinalUri,
    TimeSpan Elapsed,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// Why a call did not reach an answer, in the kinds a caller can act on differently.
///
/// Folded into one "failed", every one of these is the same sentence — "the network didn't work" — and a person
/// cannot fix anything from it. <see cref="NoSuchTarget"/> and <see cref="NotAllowed"/> are configuration,
/// <see cref="PrivateAddress"/> is a decision somebody has to make, <see cref="Unreachable"/> and
/// <see cref="Timeout"/> are the far side, <see cref="TooLarge"/> is the answer being the wrong shape for this
/// surface, and <see cref="Throttled"/> is this process protecting itself.
/// </summary>
public enum NetErrorKind
{
    None = 0,
    NoSuchTarget,
    NotAllowed,
    Invalid,
    PrivateAddress,
    Unreachable,
    Timeout,
    TooLarge,
    Throttled,
}

/// <summary>
/// A refusal that still says which kind it is. <see cref="Error"/> has one free-text field, so the kind is carried
/// here and spelled into <c>Detail</c> on the way out — a caller that only has the <see cref="Result"/> can still tell
/// "this target does not exist" from "this target timed out" by reading one word.
/// </summary>
public sealed record NetFailure(NetErrorKind Kind, string Message, string? Detail = null, bool Retryable = false)
{
    public Error ToError() => new(CodeOf(Kind), Message, Detail is null ? Kind.ToString() : $"{Kind}: {Detail}", Retryable);

    /// <summary>How each kind maps onto the error codes the rest of the system already speaks.</summary>
    public static ErrorCode CodeOf(NetErrorKind kind) => kind switch
    {
        NetErrorKind.NoSuchTarget or NetErrorKind.NotAllowed or NetErrorKind.PrivateAddress => ErrorCode.Denied,
        NetErrorKind.Invalid => ErrorCode.Invalid,
        NetErrorKind.Timeout => ErrorCode.Timeout,
        NetErrorKind.Unreachable => ErrorCode.Unavailable,
        NetErrorKind.TooLarge => ErrorCode.Invalid,
        NetErrorKind.Throttled => ErrorCode.Conflict,
        _ => ErrorCode.Internal,
    };
}

/// <summary>
/// The only thing in this process that speaks HTTP to the outside world, and therefore the only thing that needs a
/// client. (SSH keeps its own port: a different protocol with a different threat model, and merging them would give
/// both the union of their permissions.)
///
/// It takes a name and a relative path, applies the target's policy, records one audit line and returns text. Nothing
/// here accepts an address, and nothing here is generic: this is a fetch surface, not an HTTP client with a policy
/// bolted on. Code that wants the latter should be code that was reviewed for it.
/// </summary>
public interface INetAccess
{
    /// <summary>The targets this process knows, by name only. A name never reveals where it points.</summary>
    IReadOnlyList<string> Targets { get; }

    /// <summary>
    /// One target's configuration, for whoever displays or edits it. Null when there is no such target — indistinguishable
    /// on purpose from "not allowed to ask", which is decided above this port.
    /// </summary>
    NetTarget? Describe(string target);

    /// <summary>
    /// Performs one call. Bounded by the target's policy, recorded whether it succeeds or not.
    /// </summary>
    ValueTask<Result<NetResponse>> SendAsync(NetRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Changing the allowlist while the process runs.
///
/// Separate from <see cref="INetAccess"/> on purpose: everything that fetches holds the read-only port, and only the
/// control plane and the parameter surface get this one. A single interface with both halves would mean every caller
/// that can read a page can also repoint it — and repointing a target is exactly the move that turns "the model may
/// read the docs site" into "the model may read anything".
/// </summary>
public interface INetTargetEditing
{
    /// <summary>
    /// Adds a target or replaces the one with that name, including where it points. False when there was no such
    /// target and <paramref name="allowCreate"/> was not given — creating is a decision, so it is asked for.
    /// </summary>
    Result Replace(NetTarget target, bool allowCreate = false);

    /// <summary>Forgets a target. Calls already in flight finish; the name stops resolving for new ones.</summary>
    Result Remove(string name);
}

/// <summary>
/// One request to an address that was never written down: the shape a page fetch or a raw HTTP call takes.
///
/// It exists because "read the page at this URL" is a real thing to ask for and cannot be expressed as a name. What it
/// is <b>not</b> is a second, looser <see cref="INetAccess"/>: the same gates run (method, origin, resolved address,
/// ceiling, rate, deadline), and the only step skipped is "is this name in the file a person wrote".
/// </summary>
/// <param name="Address">Absolute http(s), no user name in it. The origin becomes the target for the duration of the
/// call, and it is what a redirect is held to.</param>
/// <param name="Caller">Who to write into the audit line — the port cannot know, and a guess is worse than a fact.</param>
public sealed record AdHocRequest(
    Uri Address,
    string Method = "GET",
    IReadOnlyDictionary<string, string>? Headers = null,
    ReadOnlyMemory<byte>? Body = null,
    int? MaxBytes = null,
    int? TimeoutSeconds = null,
    string? Caller = null);

/// <summary>
/// The door for an address somebody handed over, rather than one written in configuration.
///
/// A separate interface, and injected by constructor into the one provider that needs it, for the same reason
/// <see cref="INetTargetEditing"/> is separate: a caller that can fetch any address should not be the same object as
/// every caller that can fetch an approved one. Holding it is the privilege; not holding it is the constraint.
///
/// The policy travels with the call because there is no target to carry it: who may reach what is decided by whoever
/// holds this interface, per call, and a policy that allows private addresses is a decision that has to be visible in
/// the code that made it.
/// </summary>
public interface IAdHocNetAccess
{
    ValueTask<Result<NetResponse>> SendAsync(AdHocRequest request, NetPolicy policy, CancellationToken cancellationToken);
}
