using System.Text.Json;
using ALN.Adapter.File;
using ALN.Contracts;
using ALN.Graph;
using ALN.Graph.Contracts;
using ALN.Runtime;
using ALN.Runtime.Hosting;
using ALN.Scripting.Jint;
using ALN.Storage.Sqlite;

namespace ALN.Tests;

public sealed class SignalLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aln-signal-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task MinLevel_filters_records_from_memory_and_file()
    {
        var directory = Path.Combine(_root, "logs");
        var log = SignalLog.Open(directory, new SignalLogOptions(SignalLevel.Warn));
        log.Write(new() { Group = "dispatch", Name = "debug-edge", Level = SignalLevel.Debug });
        log.Write(new() { Group = "dispatch", Name = "info-edge", Level = SignalLevel.Info });
        log.Write(new() { Group = "dispatch", Name = "warn-edge", Level = SignalLevel.Warn, Outcome = "failed" });
        await log.DisposeAsync();

        var record = Assert.Single(log.Snapshot());
        Assert.Equal("warn-edge", record.Name);
        var lines = File.ReadAllLines(Path.Combine(directory, $"signals-{DateOnly.FromDateTime(DateTime.UtcNow):yyyyMMdd}.jsonl"));
        var written = Assert.Single(lines);
        Assert.Contains("warn-edge", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writes_never_block_or_throw_and_memory_stays_bounded()
    {
        var log = SignalLog.Open(null, new SignalLogOptions(SignalLevel.Debug, Capacity: 64, MemoryWindow: 8));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < 20_000; i++)
            log.Write(new() { Group = "dispatch", Name = $"edge-{i}", Level = SignalLevel.Debug });
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        Assert.Equal(0, log.FaultCount);
        Assert.True(log.Snapshot().Count <= 8);
        // A bounded queue with a live writer absorbs a burst; recording must never become back-pressure.
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"20k writes took {elapsed}.");

        await log.DisposeAsync();
        // Writing after shutdown is a no-op, not an exception thrown into the caller's dispatch.
        log.Write(new() { Group = "dispatch", Name = "after-dispose", Level = SignalLevel.Debug });
        Assert.Equal(0, log.FaultCount);
    }

    [Fact]
    public async Task Maximum_level_never_suppresses_an_audit_entry()
    {
        var signals = SignalLog.Open(null, new SignalLogOptions(SignalLevel.Error));
        using var audit = new SqliteStore(Path.Combine(_root, "aln.db"));
        var types = new AdapterTypeCatalog();
        Assert.True(types.RegisterPackageTypes("test.adapter.file", [new("adapter.file", "adapter")]).Ok);
        var bindings = new GraphBindingProxy();
        var adapters = new AdapterManager(types, bindings);
        var events = new EventQueue(8);
        var clock = new ALN.Clock.ClockSource(events);
        // Channel manager is not reachable on this path; denial happens before any resource is touched.
        var channelCatalog = new ModuleCatalog();
        channelCatalog.Attach(adapters);
        var channels = new ALN.Channel.ChannelManager(events, bindings, channelCatalog);
        var graph = new GraphManager(ModuleWiring.With(adapters, channels, clock), types, new JintScriptExecutor(), audit, signals);
        bindings.Bind(graph);

        // Declares no capabilities but calls one: RequireCapabilityAsync must deny.
        var undeclared = new ScriptPackage(
            new("adapter.denied-intake", 1, "adapter", MountMode.Default, [EventNames.AdapterEnvelope], "onEvent", [],
                TrustDomain.Builtin),
            "async function onEvent(event, ctx) { await ctx.self.adapter.send({ platformConversationId: event.platformConversationId, text: 'x' }); }");
        Assert.True((await graph.LoadAsync([undeclared], default)).Ok);

        var adapterAddress = new Address("adapter", "file", "denied-1");
        var mailbox = new FileMailbox(Path.Combine(_root, "adapters", "denied-1"));
        var adapter = new FileAdapter(new(adapterAddress, new("file", "denied-account", AdapterDirection.Both), "adapter.file"), mailbox, events)
        {
            PollInterval = TimeSpan.FromHours(1)
        };
        Assert.True((await adapters.CreateAsync(new(adapterAddress, adapter.Descriptor, "adapter.file"), _ => adapter, default)).Ok);

        var envelope = new AdapterEnvelope(adapterAddress, "file", "chat-1", "m-1", "hello", DateTimeOffset.UtcNow);
        var dispatched = await graph.DispatchAsync(new(EventNames.AdapterEnvelope, adapterAddress,
            envelope.EventId, JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web))), default);

        Assert.False(dispatched.Ok);
        // A point record at Info would be filtered out by a log set to Error — but a denial is not narration, and
        // it now also closes the span that was opened for the call. The two ends of a span are never filtered apart:
        // dropping the close would leave the open one looking stuck forever (SignalLog.Write).
        Assert.DoesNotContain(signals.Snapshot(), r => r.Outcome == "denied" && r.Type == SignalTypes.Point);
        Assert.Contains(signals.Snapshot(), r => r.Outcome == "denied" && r.Type == SignalTypes.Close);
        // ...while the audit trail keeps the accountability record.
        var auditEntries = audit.ReadAudit();
        Assert.Contains(auditEntries, entry => entry.Outcome == "denied");
        await signals.DisposeAsync();
    }

    /// <summary>
    /// The index that makes "stuck" visible has to survive the two things that would otherwise erase it: the window
    /// rotating, and the level gate. Both are silent by nature, which is why they are asserted here rather than
    /// believed.
    /// </summary>
    [Fact]
    public async Task An_open_record_outlives_the_window_and_the_level_gate_until_its_close_arrives()
    {
        // 1. The gate. A point at Info is dropped by a log set to Error; an opening at Info is not, because without
        //    it there is nothing to notice is stuck.
        var gated = SignalLog.Open(null, new SignalLogOptions(SignalLevel.Error, MemoryWindow: 4));
        var gatedOpening = Guid.NewGuid();
        gated.Write(new SignalRecord
        {
            Id = gatedOpening, Type = SignalTypes.Open, Group = "session", Name = "s-gated",
            Outcome = SignalTypes.InFlight, Level = SignalLevel.Info
        });
        gated.Write(new SignalRecord { Group = "module", Name = "noise", Level = SignalLevel.Info });
        Assert.DoesNotContain(gated.Snapshot(), record => record.Type == SignalTypes.Point);
        Assert.Contains(gated.Snapshot(), record => record.Id == gatedOpening);
        await gated.DisposeAsync();

        // 2. The window. Two slots rotate the opening out of the window; the index still has it, because the one
        //    record somebody needs is precisely the one that has been pushed out by newer traffic.
        var rotating = SignalLog.Open(null, new SignalLogOptions(SignalLevel.Info, MemoryWindow: 2));
        var opening = Guid.NewGuid();
        rotating.Write(new SignalRecord
        {
            Id = opening, Type = SignalTypes.Open, Group = "session", Name = "s-1",
            Outcome = SignalTypes.InFlight, Level = SignalLevel.Info
        });
        for (var index = 0; index < 4; index++)
            rotating.Write(new SignalRecord { Group = "module", Name = $"noise-{index}", Level = SignalLevel.Info });

        Assert.DoesNotContain(rotating.Snapshot(), record => record.Id == opening);
        Assert.Contains(rotating.OpenSpans(), record => record.Id == opening);

        rotating.Write(new SignalRecord
        {
            ParentId = opening, Type = SignalTypes.Close, Group = "session", Name = "s-1",
            Outcome = "ok", Level = SignalLevel.Info, DurationMs = 10
        });
        Assert.Empty(rotating.OpenSpans());
        // The close is in the window although it carries the same Info level the gate above was dropping.
        Assert.Contains(rotating.Snapshot(), record => record.Type == SignalTypes.Close);
        await rotating.DisposeAsync();
    }

    [Fact]
    public async Task The_index_admits_when_it_is_full_instead_of_quietly_forgetting_spans()
    {
        var signals = SignalLog.Open(null, new SignalLogOptions(SignalLevel.Info, MemoryWindow: 8));
        for (var index = 0; index < 513; index++)
            signals.Write(new SignalRecord
            {
                Type = SignalTypes.Open, Group = "session", Name = $"s-{index}", Level = SignalLevel.Info
            });

        // Five hundred and twelve is the ceiling, and the five hundred and thirteenth is not silently dropped:
        // the log says once that some stuck work will no longer be reported.
        Assert.Equal(512, signals.OpenSpans().Count);
        Assert.Equal(1, signals.Snapshot().Count(record => record.Name == "open.index.full"));
        await signals.DisposeAsync();
    }

    private sealed class GraphBindingProxy : IInstanceBindings
    {
        private IInstanceBindings? _inner;
        public void Bind(IInstanceBindings inner) => _inner = inner;
        public ValueTask<Result> AttachAsync(Address target, CancellationToken ct) => _inner!.AttachAsync(target, ct);
        public ValueTask<Result> DetachAsync(Address target, CancellationToken ct) => _inner!.DetachAsync(target, ct);
    }
}
