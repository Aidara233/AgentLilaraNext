using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>One tradable name, as the provider's reference list describes it.</summary>
public sealed record UniverseSymbol(string Symbol, string Name, string Exchange, string Type);

/// <summary>
/// What the account may trade, and what the search box has to search.
///
/// <b>The whitelist is the whole safety story.</b> The model does not decide what is tradable — an operator does, from
/// a list this plugin pulled itself. A model that could name any ticker could put the account into something nobody
/// vetted (a penny stock on an OTC desk, a leveraged note whose symbol looks like an ordinary one), and the failure
/// would look like a bad trading decision rather than what it is: a missing decision by the person who owns the money.
///
/// <b>Why there is no cap on the count.</b> The cost of a list is not its length — a list costs nothing to hold, and
/// what costs credits is <em>looking</em>: one pull is one call but <c>N</c> credits against a free tier of 8 a minute.
/// So the ceiling belongs to the pull, not to the list (<see cref="TradeSettings.MaxSymbolsPerPull"/> slices it and says
/// which names it did not reach), and how many names a person wants to be able to trade is their call: "I follow twelve
/// names but only price them a few at a time" is a legitimate, cheap setup. A list that is long is a list that gets read
/// in slices — it is not a list that is wrong.
/// </summary>
public sealed record TradingUniverse(
    IReadOnlyList<UniverseSymbol> Candidates,
    IReadOnlyList<string> Whitelist,
    DateTimeOffset? RefreshedAt = null,
    int Revision = 0)
{
    /// <summary>How many candidates a refresh keeps. A search over more names than this is a search nobody reads.</summary>
    public const int MaxCandidates = 400;

    /// <summary>
    /// What a fresh account may trade before anybody has decided anything.
    ///
    /// <b>Why a starting list at all.</b> An account that opens empty is an account where the model can buy nothing, and
    /// "the tools are all there but every order is refused" reads as a broken package rather than as an instruction
    /// nobody gave. The list is written <b>once</b>, at start, and only into a document that has never been written
    /// (<see cref="Revision"/> 0) — so an operator who empties it later keeps it empty, and this is a default rather than
    /// a policy.
    ///
    /// <b>Why these twelve.</b> Chosen for the shapes they teach, not for the money: two index ETFs so "how is the
    /// market" has an answer, the megacaps everybody already has an opinion about, and three non-tech sectors so that
    /// "everything went up today" stays visibly false. All twelve are verified on the free plan and all cost less than
    /// two coins a share, so one deposit buys something whole.
    /// </summary>
    public static IReadOnlyList<string> SeedNames { get; } =
    [
        "SPY", "QQQ",                       // 大盘
        "AAPL", "MSFT", "NVDA", "AMZN", "GOOGL", "META", "TSLA",   // 巨头
        "JPM", "XOM", "KO"                  // 金融、能源、防御
    ];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static TradingUniverse Empty => new([], [], null);

    public TradingUniverse Canonical() => this with
    {
        Whitelist = [.. Whitelist.Select(Normalise).Where(symbol => symbol.Length > 0).Distinct(StringComparer.Ordinal)]
    };

    /// <summary>Tickers are upper case everywhere: "aapl" and "AAPL" are one name, and the provider only knows one.</summary>
    public static string Normalise(string symbol) => symbol.Trim().ToUpperInvariant();

    /// <summary>
    /// Never written, as opposed to written and left empty. <see cref="Revision"/> is bumped by every write, so this is
    /// the only state the starting list (<see cref="SeedNames"/>) may be written into — otherwise an operator who clears
    /// the list would find it repopulated at the next start.
    /// </summary>
    public bool IsUntouched => Revision == 0 && Whitelist.Count == 0 && Candidates.Count == 0;

    public bool Allows(string symbol) => Whitelist.Contains(Normalise(symbol), StringComparer.Ordinal);
}

/// <summary>
/// The universe document. Same transaction discipline as the account: an operator adding a name while a refresh runs
/// must not lose one of them, and this document is edited from two directions (the management verbs and the pull).
/// </summary>
public sealed class UniverseStore(IStateStore store, IAtomicWork atomic)
{
    public const string Scope = "trading";
    public const string Key = "universe";

    public async ValueTask<Result<TradingUniverse>> ReadAsync(CancellationToken cancellationToken)
    {
        var read = await store.ReadAsync(Scope, Key, cancellationToken).ConfigureAwait(false);
        if (read.Error is not null) return Result<TradingUniverse>.Failure(read.Error);
        if (string.IsNullOrWhiteSpace(read.Value)) return Result<TradingUniverse>.Success(TradingUniverse.Empty);
        try
        {
            var parsed = JsonSerializer.Deserialize<TradingUniverse>(read.Value, TradingUniverse.Json);
            return parsed is null
                ? Result<TradingUniverse>.Failure(new(ErrorCode.Invalid, "股票池文档解析成了 null。"))
                : Result<TradingUniverse>.Success(parsed);
        }
        catch (JsonException ex)
        {
            return Result<TradingUniverse>.Failure(new(ErrorCode.Invalid,
                "股票池文档不是可读的 JSON：请人工检查 trading/universe。", ex.Message));
        }
    }

    public async ValueTask<Result<TradingUniverse>> MutateAsync(Func<TradingUniverse, Result<TradingUniverse>> change,
        CancellationToken cancellationToken)
    {
        Result<TradingUniverse> written = Result<TradingUniverse>.Failure(new(ErrorCode.Internal, "事务没有运行。"));
        var outcome = await atomic.AtomicallyAsync(async token =>
        {
            var read = await ReadAsync(token).ConfigureAwait(false);
            if (!read.Ok || read.Value is null) return Result.Failure(read.Error!);

            var changed = change(read.Value);
            if (!changed.Ok || changed.Value is null) return Result.Failure(changed.Error!);

            var next = changed.Value.Canonical() with { Revision = read.Value.Revision + 1 };
            var saved = await store.WriteAsync(Scope, Key, JsonSerializer.Serialize(next, TradingUniverse.Json), token)
                .ConfigureAwait(false);
            if (!saved.Ok) return saved;

            written = Result<TradingUniverse>.Success(next);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);

        return outcome.Ok ? written : Result<TradingUniverse>.Failure(outcome.Error!);
    }
}
