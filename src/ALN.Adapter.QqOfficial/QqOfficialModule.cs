using ALN.Contracts;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 官方 QQ 机器人适配器的运行时包入口：注册一个 adapter.qq-official 工厂，然后让开。
/// 每个实例由 AdapterManager 从存储的规格创建；平台动作通过 IRawAdapter.RawAsync 暴露，
/// 由宿主既有的 adapters.raw 动作门路由（无需在此重复注册动词）。
/// </summary>
public sealed class QqOfficialModule : IModulePlugin
{
    public const string PackageId = "aln.adapter.qq-official";
    public const string TypeId = "adapter.qq-official";

    private static readonly ModulePackageManifest PackageManifest = new(
        PackageId,
        "1.0.0",
        ModulePackageKind.Plugin,
        [new ModuleTypeProvision(TypeId, "adapter")],
        [new ModuleDependency("aln.bundled.runtime", "*")],
        ModuleReloadPolicy.Replace);

    private IAdapterFactoryRegistry? _factories;
    private IAdapterManager? _adapters;
    private bool _started;

    public string ParticipantId => PackageId;
    public ModulePackageManifest Manifest => PackageManifest;

    public ValueTask<Result> StartAsync(IModulePluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var events = GetHostService<IEventSink>(context);
        var loggers = GetHostService<IModuleLoggerFactory>(context);
        var logger = loggers.For(PackageId);
        _adapters = GetHostService<IAdapterManager>(context);
        _factories = GetHostService<IAdapterFactoryRegistry>(context);
        var files = context.HostServices.GetService(typeof(IBinaryFileAccess)) as IBinaryFileAccess;

        var registered = _factories.Register(PackageId, new QqOfficialFactory(events, logger, files));
        if (!registered.Ok) return ValueTask.FromResult(registered);
        _started = true;
        logger.Info("官方QQ适配器包已加载", null);
        return ValueTask.FromResult(Result.Success());
    }

    public ValueTask<Result<ModuleUnloadReadiness>> PrepareUnloadAsync(ModuleUnloadPreparation preparation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_started || _factories is null)
            return ValueTask.FromResult(Result<ModuleUnloadReadiness>.Success(new(true)));
        var draining = _factories.BeginDrain(PackageId);
        return ValueTask.FromResult(draining.Ok
            ? Result<ModuleUnloadReadiness>.Success(new(true))
            : Result<ModuleUnloadReadiness>.Failure(draining.Error!));
    }

    public ValueTask<Result> ResumeAfterUnloadCancelledAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(!_started || _factories is null ? Result.Success() : _factories.Resume(PackageId));
    }

    public async ValueTask<Result> DisconnectAsync(bool forced, CancellationToken cancellationToken)
    {
        if (!_started) return Result.Success();
        var destroyed = forced
            ? await _adapters!.ForceDestroyByTypeAsync(TypeId, cancellationToken).ConfigureAwait(false)
            : await _adapters!.DestroyByTypeAsync(TypeId, cancellationToken).ConfigureAwait(false);
        if (!destroyed.Ok) return destroyed;
        var removed = _factories!.RemovePackage(PackageId);
        if (removed.Ok) _started = false;
        return removed;
    }

    private static T GetHostService<T>(IModulePluginContext context) where T : class
    {
        var service = context.HostServices.GetService(typeof(T));
        return service as T ?? throw new InvalidOperationException($"Required host service missing: {typeof(T).FullName}");
    }

    private sealed class QqOfficialFactory(IEventSink events, IModuleLogger logger, IBinaryFileAccess? files)
        : IAdapterFactory
    {
        public string TypeId => QqOfficialModule.TypeId;
        public IChatAdapter Create(AdapterSpec spec) => new QqOfficialAdapter(spec, events, logger, files);
    }
}
