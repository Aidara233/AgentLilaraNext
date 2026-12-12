using System.Text.Json;
using ALN.Contracts;

namespace Aln.Trading;

/// <summary>
/// One price line: "tell me when AAPL is above 340". Armed by a model or a script, checked by whoever gets woken next.
///
/// <b>One shot.</b> There is no "fire every time it crosses": a line that kept firing would wake a Session every sweep,
/// and a price sitting exactly on the threshold would do it twice a minute. A model that wants to keep watching arms a
/// new line after the answer — which is also the moment it gets to reconsider what the line should be.
///
/// <paramref name="SessionId"/> is who armed it, so the wake-up goes to the conversation that asked rather than to the
/// newest one in the process. It is null when the line came from a script with no Session behind it: then nobody is
/// woken and the signal log is the only record.
/// </summary>
public sealed record PriceAlert(
    string Id,
    string Symbol,
    /// <summary><c>above</c> or <c>below</c>.</summary>
    string Op,
    decimal PriceUsd,
    /// <summary><c>armed</c> or <c>fired</c>.</summary>
    string State,
    DateTimeOffset CreatedAt,
    string? SessionId = null,
    string? CreatedBy = null,
    string? Note = null,
    DateTimeOffset? FiredAt = null,
    decimal? FiredPriceUsd = null)
{
    public const string Armed = "armed";
    public const string Fired = "fired";
    public const string Above = "above";
    public const string Below = "below";

    public bool IsArmed => string.Equals(State, Armed, StringComparison.Ordinal);

    public bool HasCrossed(decimal price) => string.Equals(Op, Above, StringComparison.Ordinal)
        ? price >= PriceUsd
        : price <= PriceUsd;

    /// <summary>How the line reads in one line, for a status answer or a message: "AAPL ≥ 340.00".</summary>
    public string Describe() =>
        $"{Symbol} {(string.Equals(Op, Above, StringComparison.Ordinal) ? "≥" : "≤")} {TradingDesk.Usd(PriceUsd)}";
}

/// <summary>The book of lines. One document, like the account: every write is one transaction.</summary>
public sealed record AlertBook(IReadOnlyList<PriceAlert> Alerts, int Revision = 0)
{
    /// <summary>
    /// How many lines a book holds. A hundred is far more than anybody watches, and it keeps the document — which is
    /// read on every check — small enough that reading it is not the expensive part of a check.
    /// </summary>
    public const int Capacity = 100;

    public static AlertBook Empty => new([]);

    public IReadOnlyList<PriceAlert> Armed => [.. Alerts.Where(alert => alert.IsArmed)];

    public PriceAlert? Find(string id) => Alerts.FirstOrDefault(alert => alert.Id == id);
}

public sealed class AlertStore(IStateStore store, IAtomicWork atomic)
{
    public const string Scope = "trading";
    public const string Key = "alerts";

    public async ValueTask<Result<AlertBook>> ReadAsync(CancellationToken cancellationToken)
    {
        var read = await store.ReadAsync(Scope, Key, cancellationToken).ConfigureAwait(false);
        if (read.Error is not null) return Result<AlertBook>.Failure(read.Error);
        if (string.IsNullOrWhiteSpace(read.Value)) return Result<AlertBook>.Success(AlertBook.Empty);
        try
        {
            var parsed = JsonSerializer.Deserialize<AlertBook>(read.Value, TradingState.Json);
            return parsed is null
                ? Result<AlertBook>.Failure(new(ErrorCode.Invalid, "价格线文档解析成了 null。"))
                : Result<AlertBook>.Success(parsed);
        }
        catch (JsonException ex)
        {
            return Result<AlertBook>.Failure(new(ErrorCode.Invalid,
                "价格线文档不是可读的 JSON：请人工检查 trading/alerts。", ex.Message));
        }
    }

    public async ValueTask<Result<AlertBook>> MutateAsync(Func<AlertBook, Result<AlertBook>> change,
        CancellationToken cancellationToken)
    {
        Result<AlertBook> written = Result<AlertBook>.Failure(new(ErrorCode.Internal, "事务没有运行。"));
        var outcome = await atomic.AtomicallyAsync(async token =>
        {
            var read = await ReadAsync(token).ConfigureAwait(false);
            if (!read.Ok || read.Value is null) return Result.Failure(read.Error!);

            var changed = change(read.Value);
            if (!changed.Ok || changed.Value is null) return Result.Failure(changed.Error!);

            var next = changed.Value with { Revision = read.Value.Revision + 1 };
            var saved = await store.WriteAsync(Scope, Key, JsonSerializer.Serialize(next, TradingState.Json), token)
                .ConfigureAwait(false);
            if (!saved.Ok) return saved;

            written = Result<AlertBook>.Success(next);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);

        return outcome.Ok ? written : Result<AlertBook>.Failure(outcome.Error!);
    }
}
