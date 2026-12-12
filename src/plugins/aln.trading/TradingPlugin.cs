using ALN.Contracts;
using ALN.Contracts.Sessions;

namespace Aln.Trading;

/// <summary>
/// A paper trading account for the model, paid into with Lilara's coins.
///
/// <b>Why a plugin.</b> The interesting parts run on top of two host services that exist for anyone who asks
/// (<see cref="INetAccess"/> for prices, <see cref="ICoinWallet"/> for the coins), and none of them needs a host restart
/// to change its mind about a fee or a rule: this is a game, and a game should be replaceable by
/// <c>packages.replace</c> when the rules turn out to be boring. A bundled module would also work; a plugin says
/// "this is not part of the framework, and you may take it away".
///
/// <b>Why the purse is asked, not reached into.</b> The plugin never sees <c>CoinLedger</c> — a plugin cannot reference
/// <c>ALN.Coin</c> at all. It sees one narrow port with two movements, each of which requires a reason and an actor, so
/// every dollar bill it hands over lands in Lilara's own bill with a line saying so.
/// </summary>
public sealed class TradingPlugin : IModulePlugin
{
    public const string PackageId = "aln.trading";

    /// <summary>Must match <c>plugin.json</c> field for field; the loader compares them and refuses a package that lies.</summary>
    public ModulePackageManifest Manifest { get; } = new(
        PackageId,
        "1.2.0",
        ModulePackageKind.Plugin,
        Provides: [],
        Dependencies: [],
        ReloadPolicy: ModuleReloadPolicy.Replace);

    public string ParticipantId => PackageId;

    private ISessionExtensionRegistry? _extensions;
    private TradingMarket? _market;

    public ValueTask<Result> StartAsync(IModulePluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Every one of these is required, and a missing one fails the package rather than the tool: a host without the
        // net gate would leave every quote answering "no price", which is the failure this project keeps paying for —
        // a capability that is quietly absent instead of loudly missing.
        var extensions = context.HostServices.GetService(typeof(ISessionExtensionRegistry)) as ISessionExtensionRegistry;
        if (extensions is null)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有会话扩展点，模拟盘的工具无处可挂。")));

        var net = context.HostServices.GetService(typeof(INetAccess)) as INetAccess;
        if (net is null)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有把网络闸门交出来（INetAccess），拿不到行情。")));

        var coins = context.HostServices.GetService(typeof(ICoinWallet)) as ICoinWallet;
        if (coins is null)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有把硬币的窄口交出来（ICoinWallet），入金和出金都做不了。")));

        var store = context.HostServices.GetService(typeof(IStateStore)) as IStateStore;
        if (store is null)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有状态存储，模拟盘账户没地方落盘。")));

        var atomic = context.HostServices.GetService(typeof(IAtomicWork)) as IAtomicWork;
        if (atomic is null)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有事务（IAtomicWork），买卖就不再是一个步子，宁可不开张。")));

        var signals = context.HostServices.GetService(typeof(ISignalLog)) as ISignalLog;

        // The numbers the desk runs on: a document, read once at start so a change from last time is already in effect,
        // and held in memory afterwards so a verb changes behaviour without a restart.
        var settingsStore = new SettingsStore(store);
        // Read synchronously: this is package start, the store is local, and a holder half-initialised would mean the first
        // round ran on defaults that are about to change. Nothing here is blocking work that somebody else waits on.
        var loaded = settingsStore.ReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        // An unreadable config does not stop a package: it falls back to the defaults and says so, because refusing to
        // open because a config file has a comma wrong is how a feature ends up disabled for a week.
        if (!loaded.Ok) signals?.Write(new SignalRecord
        {
            Group = "trading",
            Name = "config.unreadable",
            From = "aln.trading",
            To = new Address("trading", "config", "state").ToString(),
            Mechanism = "trading",
            Outcome = "fallback",
            Level = SignalLevel.Warn,
            Detail = new Dictionary<string, string> { ["error"] = loaded.Error?.Message ?? "unknown" }
        });
        var settings = new TradeSettingsHolder(loaded.Ok && loaded.Value is not null ? loaded.Value : TradeSettings.Default);

        _market = new TradingMarket(net, settings);
        var ledger = new TradingLedger(store, atomic, signals);
        var universe = new UniverseStore(store, atomic);
        var alerts = new AlertStore(store, atomic);
        var desk = new TradingDesk(ledger, universe, _market, coins, alerts, settings);

        // The wake-up needs the Session manager; without it the lines still fire and are still recorded, they just
        // cannot tell anybody (a host without Sessions is a host with no conversations to wake).
        var sessions = context.HostServices.GetService(typeof(ISessionManager)) as ISessionManager;
        WakeSession? wake = sessions is null
            ? null
            : async (sessionId, schedule, payload, token) =>
            {
                var woken = await sessions.ActivateAsync(sessionId, ActivationReason.ScheduleDue,
                    DateTimeOffset.UtcNow, token, schedule, payload).ConfigureAwait(false);
                return woken.Ok ? Result.Success() : Result.Failure(woken.Error!);
            };
        var watcher = new AlertWatcher(wake, signals);

        // The quote target must exist and be the one this package was written against. Saying so at start is the
        // difference between "the operator has not configured it" and "every quote call fails mysteriously later".
        if (!_market.CanReach())
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                $"net/targets.json 里没有名为 '{TradingMarket.TargetName}' 的目标，行情无从下手。"
                + $"（现有：{string.Join("、", net.Targets)}）")));

        // The starting list, written once. "Never written" is Revision 0 — not "empty", because an operator who clears
        // the list has made a decision, and a default that keeps coming back is a policy nobody asked for. A document
        // that cannot be read is left alone here: the desk reports that on every call, and seeding over a corrupt file
        // would destroy the evidence of what went wrong.
        var pool = universe.ReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        if (pool.Ok && pool.Value is { IsUntouched: true })
        {
            var seeded = universe.MutateAsync(current => Result<TradingUniverse>.Success(
                current with { Whitelist = [.. TradingUniverse.SeedNames] }), cancellationToken)
                .AsTask().GetAwaiter().GetResult();
            signals?.Write(new SignalRecord
            {
                Group = "trading",
                Name = "universe.seed",
                From = PackageId,
                To = new Address("trading", "universe", "state").ToString(),
                Mechanism = "trading",
                Outcome = seeded.Ok ? "seeded" : "failed",
                Level = seeded.Ok ? SignalLevel.Info : SignalLevel.Warn,
                Detail = new Dictionary<string, string>
                {
                    ["count"] = TradingUniverse.SeedNames.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["symbols"] = string.Join("、", TradingUniverse.SeedNames)
                }
            });
        }

        // One source for tools, one for the per-round line. Both are registered under this package's id so a replace
        // takes them back in one call (docs/18 §6).
        var tools = extensions.Register(new TradingTools(desk, ledger, universe, _market, alerts, watcher));
        if (!tools.Ok) return ValueTask.FromResult(tools);

        var line = extensions.Register(new TradingContextSource(desk, universe, ledger));
        if (!line.Ok)
        {
            extensions.Unregister(TradingTools.SourceId);
            return ValueTask.FromResult(line);
        }

        // The verbs: looking is an agent's, deciding what may be traded is an operator's.
        var plane = context.HostServices.GetService(typeof(IControlPlane)) as IControlPlane;
        if (plane is null)
        {
            extensions.Unregister(TradingTools.SourceId);
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable,
                "这个宿主没有控制面，模拟盘的动词没处注册。")));
        }

        var verbs = TradingActions.Register(plane, desk, ledger, universe, _market, alerts, watcher, settings, settingsStore);
        if (!verbs.Ok)
        {
            extensions.Unregister(TradingTools.SourceId);
            return ValueTask.FromResult(verbs);
        }

        _extensions = extensions;
        return ValueTask.FromResult(Result.Success());
    }

    /// <summary>Nothing is queued: an order settles inside its own call, so there is no work in flight to drain.</summary>
    public ValueTask<Result<ModuleUnloadReadiness>> PrepareUnloadAsync(ModuleUnloadPreparation preparation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Result<ModuleUnloadReadiness>.Success(new(true)));
    }

    public ValueTask<Result> DisconnectAsync(bool forced, CancellationToken cancellationToken)
    {
        // Prices are memory, not data: a replaced package that kept them would price the next account with the last
        // version's cache, and there is nothing to save here that the provider cannot tell us again.
        _market?.ClearCache();
        _extensions?.Unregister(TradingTools.SourceId);
        // The verbs are taken back by the loader (it owns the table entry per package), so nothing to undo here.
        _extensions = null;
        return ValueTask.FromResult(Result.Success());
    }
}
