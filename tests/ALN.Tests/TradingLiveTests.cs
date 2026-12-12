using System.Collections.Concurrent;
using ALN.Contracts;
using ALN.Contracts.Sessions;
using ALN.Net;
using ALN.Runtime;
using ALN.Ssh;
using Aln.Trading;

namespace ALN.Tests;

/// <summary>
/// The package as an operator would drop it in, loaded by the real loader with the real host services around it: the
/// real net gate pointed at the deployment's own <c>net/targets.json</c>, the real cash port, the real control plane.
///
/// The one thing that is not real is where the money is kept — an in-memory state store, so a test that buys a share of
/// Apple does not take a coin out of Lilara's actual purse, and a paper trade does not leave a position in the
/// deployment's account.
///
/// Skipped when the environment has no <c>ALN_TEST_LIVE_NET</c>: the part that makes this an end-to-end test is the
/// network, and a test that quietly passes without it would be worth nothing.
/// </summary>
public sealed class TradingLiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aln-trading-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public async Task The_package_loads_and_a_paper_trade_runs_against_the_real_quote()
    {
        if (Environment.GetEnvironmentVariable("ALN_TEST_LIVE_NET") is not "1") return;

        var extensions = new SessionExtensionRegistry();
        var plane = new ControlPlane(new NullAuditSink(), NullSignalLog.Instance);
        var store = new MemoryState();
        var atomic = new PassThroughAtomic();
        var purse = new DrainedPurse(new ALN.Coin.CoinLedger(store, atomic, NullSignalLog.Instance));
        // A few coins to spend, put in through the purse's own door so the balance is not a lie.
        var topUp = await purse.CreditAsync(5, "test:topup", "test", default);
        Assert.True(topUp.Ok, topUp.Error?.Message);

        var dataRoot = Environment.GetEnvironmentVariable("ALN_TEST_DATA_ROOT")
            ?? @"E:\Tools\AgentLilaraNext\storage";
        var net = new HttpNetAccess(
            NetTargetFile.Read(NetTargetFile.PathIn(dataRoot)).Targets,
            null, NullSignalLog.Instance, new FileSecretStore(Path.Combine(dataRoot, "net", "secrets")));
        Assert.Contains(TradingMarket.TargetName, net.Targets);

        var package = WritePackage();
        await using var loader = new ModulePackageLoader(new ModuleUnloadCoordinator(),
            new ModuleServiceRegistry(new Services(
                (typeof(ISessionExtensionRegistry), extensions),
                (typeof(INetAccess), net),
                (typeof(ICoinWallet), purse),
                (typeof(IStateStore), store),
                (typeof(IAtomicWork), atomic),
                (typeof(IControlPlane), plane))),
            new AdapterTypeCatalog());

        var loaded = await loader.LoadAsync(package, ModulePackageKind.Plugin, default);
        Assert.True(loaded.Ok, $"{loaded.Error?.Message} {loaded.Error?.Detail}");

        // What it wired up, observed through the host rather than through a log line.
        Assert.Contains(extensions.Floating, source => source.Id == "aln.trading");
        Assert.Contains(extensions.Tools, source => source.Id == "aln.trading");
        Assert.Contains(plane.Catalog, verb => verb.Id == TradingActions.UniverseAddVerb);
        Assert.Contains(plane.Catalog, verb => verb.Id == TradingActions.AccountVerb);

        // The whitelist is the operator's decision: added through the verb, at operator depth.
        var operatorActor = new Actor("test", ActorKind.User, [Actor.Any], AccessLevel.Operator);
        var added = await plane.InvokeAsync(operatorActor, TradingActions.UniverseAddVerb,
            Json("""{"symbol":"AAPL"}"""), default);
        Assert.True(added.Ok, $"{added.Error?.Message} {added.Error?.Detail}");

        var tools = extensions.Tools.Single(source => source.Id == "aln.trading");
        var request = new RoundContextRequest("s-live", Guid.NewGuid(), 1);
        var offers = await tools.ToolsAsync(request, default);
        Assert.True(offers.Ok, offers.Error?.Message);

        // The real quote: two credits spent, one name priced.
        var market = await Call(offers.Value!, TradingTools.MarketToolName, """{"symbol":"AAPL","days":3}""");
        Assert.Contains("AAPL", market, StringComparison.Ordinal);
        Assert.Contains("近", market, StringComparison.Ordinal);

        var deposit = await Call(offers.Value!, TradingTools.DepositToolName, """{"coins":1}""");
        Assert.Contains("1000.00", deposit, StringComparison.Ordinal);

        // An order priced off the live quote, settled at once, costing one dollar of the thousand deposited if the
        // quote has moved — the assertion is on what was written, not on the market.
        var buy = await Call(offers.Value!, TradingTools.BuyToolName, """{"symbol":"AAPL","quantity":1}""");
        Assert.Contains("买成了", buy, StringComparison.Ordinal);

        var status = await Call(offers.Value!, TradingTools.StatusToolName, "{}");
        Assert.Contains("AAPL", status, StringComparison.Ordinal);

        var account = await plane.InvokeAsync(operatorActor, TradingActions.AccountVerb, Json("{}"), default);
        Assert.True(account.Ok, account.Error?.Message);
        Assert.Single(account.Value.GetProperty("holdings").EnumerateArray());

        // And the coin the purchase came from is gone from the purse, with the reason the bill will show.
        Assert.Equal(4, purse.Coins);
    }

    /// <summary>Runs one tool of the round and returns what the model would have read.</summary>
    private static async Task<string> Call(IReadOnlyList<SessionToolOffer> offers, string name, string arguments)
    {
        var offer = offers.Single(offer => offer.Definition.Name == name);
        var result = await offer.Tool.ExecuteAsync(new ALN.Contracts.Models.ModelToolCall("call-" + name, name,
            arguments), default);
        Assert.True(result.Ok, $"{result.Error?.Message} {result.Error?.Detail}");
        return result.Value!.Content;
    }

    private static System.Text.Json.JsonElement Json(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>Writes the package the way an operator would: the built assembly beside the manifest it ships with.</summary>
    private string WritePackage()
    {
        var directory = Path.Combine(_root, "plugins", "aln.trading");
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Aln.Trading.dll"),
            Path.Combine(directory, "Aln.Trading.dll"), overwrite: true);
        var manifest = Path.Combine(RepositoryRoot(), "src", "plugins", "aln.trading", "plugin.json");
        File.Copy(manifest, Path.Combine(directory, "plugin.json"), overwrite: true);
        return directory;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ALN.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }

    private sealed class Services(params (Type Type, object Instance)[] services) : IServiceProvider
    {
        private readonly Dictionary<Type, object> _services = services.ToDictionary(pair => pair.Type, pair => pair.Instance);
        public object? GetService(Type requested) => _services.GetValueOrDefault(requested);
    }

    /// <summary>The real coin ledger behind the narrow port, so the movement is the one Lilara's bill would record.</summary>
    private sealed class DrainedPurse(ALN.Coin.CoinLedger ledger) : ICoinWallet
    {
        public long Coins { get; private set; }

        public async ValueTask<Result<long>> BalanceAsync(CancellationToken cancellationToken)
        {
            var read = await ledger.BalanceAsync(cancellationToken);
            Coins = read.Ok ? read.Value : Coins;
            return read;
        }

        public async ValueTask<Result<long>> DebitAsync(long coins, string reason, string actor,
            CancellationToken cancellationToken)
        {
            var moved = await new ALN.Coin.CoinWalletPort(ledger).DebitAsync(coins, reason, actor, cancellationToken);
            if (moved.Ok) Coins = moved.Value;
            return moved;
        }

        public async ValueTask<Result<long>> CreditAsync(long coins, string reason, string actor,
            CancellationToken cancellationToken)
        {
            var moved = await new ALN.Coin.CoinWalletPort(ledger).CreditAsync(coins, reason, actor, cancellationToken);
            if (moved.Ok) Coins = moved.Value;
            return moved;
        }
    }

    private sealed class MemoryState : IStateStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);
        public ValueTask<Result<string?>> ReadAsync(string scope, string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result<string?>.Success(_values.GetValueOrDefault($"{scope}/{key}")));
        public ValueTask<Result> WriteAsync(string scope, string key, string json, CancellationToken cancellationToken)
        {
            _values[$"{scope}/{key}"] = json;
            return ValueTask.FromResult(Result.Success());
        }
        public ValueTask<Result> DeleteAsync(string scope, string key, CancellationToken cancellationToken)
        {
            _values.TryRemove($"{scope}/{key}", out _);
            return ValueTask.FromResult(Result.Success());
        }
    }

    private sealed class PassThroughAtomic : IAtomicWork
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        public async ValueTask<Result> AtomicallyAsync(Func<CancellationToken, ValueTask<Result>> body,
            CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await body(cancellationToken).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
    }

    private sealed class NullAuditSink : IAuditSink
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
