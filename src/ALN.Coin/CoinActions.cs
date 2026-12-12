using System.Text.Json;
using ALN.Contracts;

namespace ALN.Coin;

/// <summary>
/// The two verbs a script uses to move Lilara's money, and nothing else uses them.
///
/// Their capability is <c>coin.control</c>, which <b>is not in <see cref="AccessLevels"/></b> — so it answers
/// <see cref="AccessLevel.Full"/>, which is exactly the intended depth: a script may move money when it could already
/// do anything else. A model cannot (it is <c>agent</c>), and neither can a person in a group chat, because a card at
/// <c>full</c> can only be written by hand.
///
/// This is also why buying something and getting richer is allowed: the goods script credits the purse through this
/// same door, and the audit shows two entries (the debit and the credit) rather than one net number.
/// </summary>
public static class CoinActions
{
    public const string Credit = "coin.credit";
    public const string Debit = "coin.debit";
    public const string Control = "coin.control";

    /// <summary>
    /// The other half of the money: <b>looking is not moving.</b> Reads sit at <see cref="AccessLevel.Agent"/> (the
    /// capability is in <c>AccessLevels</c>), because "how many coins are there, and where did they go" is a question an
    /// assistant answers rather than a decision a person makes. Writing stays at <see cref="CoinActions.Control"/>,
    /// which is deliberately absent from the table and therefore <c>full</c>.
    /// </summary>
    public const string Read = "coin.read";

    /// <summary>How many coins there are. The internal interface: scripts and host modules answer "how much is left"
    /// with it instead of reading the purse document themselves.</summary>
    public const string Balance = "coin.balance";

    /// <summary>The bill: what moved, why, and what was left after each movement.</summary>
    public const string Bill = "coin.bill";

    private const string ParamsJson = """
        {"type":"object","properties":{
          "amount":{"type":"integer","description":"多少枚，必须大于 0"},
          "reason":{"type":"string","description":"一句话说明为什么动这笔钱，会进审计"}
        },"required":["amount","reason"]}
        """;

    private const string BalanceParamsJson = """
        {"type":"object","properties":{
          "includeBag":{"type":"boolean","description":"连背包一起看一眼。可选，默认 false（只要数字）"}
        },"additionalProperties":false}
        """;

    private const string BillParamsJson = """
        {"type":"object","properties":{
          "limit":{"type":"integer","description":"最多几条，1..200，默认 20"},
          "since":{"type":"string","description":"只看这个时刻之后的，ISO8601，例如 2026-11-16T00:00:00+08:00。可选"}
        },"additionalProperties":false}
        """;

    public static Result Register(IControlPlane plane, CoinLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(plane);
        ArgumentNullException.ThrowIfNull(ledger);

        // Reading first, and inside the same table as the rest: a script asking "do I have enough" and a script moving
        // money are the same conversation, and a read that lived outside the action table would be a second way in.
        var balance = plane.Register(
            new ActionDescriptor(Balance,
                "看钱包里有多少枚硬币（顺手可以带上背包）。只读、免费。脚本与其它模块用它回答\"还剩多少\"，"
                + "不必自己去读钱包那份文档。", Read, Mutating: false,
                ParamsJson: BalanceParamsJson),
            async (arguments, cancellationToken) =>
            {
                var read = await ledger.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!read.Ok || read.Value is null)
                    return Result<JsonElement>.Failure(read.Error ?? new(ErrorCode.Unavailable, "读不到钱包。"));
                var state = read.Value;
                var bag = arguments.ValueKind == JsonValueKind.Object &&
                          arguments.TryGetProperty("includeBag", out var flag) && flag.ValueKind == JsonValueKind.True;
                return Result<JsonElement>.Success(JsonSerializer.SerializeToElement(new
                {
                    balance = state.Balance,
                    revision = state.Revision,
                    bag = bag
                        ? state.Bag.Select(stack => new { item = stack.Item, count = stack.Count }).ToArray()
                        : null,
                    bagUsed = state.Bag.Sum(stack => stack.Count)
                }));
            });
        if (!balance.Ok) return balance;

        var bill = plane.Register(
            new ActionDescriptor(Bill,
                "收支账单：最近进出了多少钱、为什么、之后余额多少（零 delta 的行是结算，比如买入后东西进背包）。"
                + "只保留最近 200 条，更早的看审计/信号日志。只读、免费。", Read, Mutating: false,
                ParamsJson: BillParamsJson),
            async (arguments, cancellationToken) =>
            {
                var limit = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("limit", out var many) &&
                            many.TryGetInt32(out var parsed)
                    ? parsed
                    : 20;
                DateTimeOffset? since = null;
                if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("since", out var from) &&
                    from.ValueKind == JsonValueKind.String)
                {
                    if (!DateTimeOffset.TryParse(from.GetString(), out var when))
                        return Result<JsonElement>.Failure(new(ErrorCode.Invalid,
                            "since 要写成带时区的 ISO8601，例如 2026-11-16T00:00:00+08:00。"));
                    since = when;
                }

                var entries = await ledger.BillAsync(limit, since, cancellationToken).ConfigureAwait(false);
                if (!entries.Ok || entries.Value is null) return Result<JsonElement>.Failure(entries.Error!);
                return Result<JsonElement>.Success(JsonSerializer.SerializeToElement(new
                {
                    count = entries.Value.Count,
                    entries = entries.Value.Select(entry => new
                    {
                        at = entry.At,
                        delta = entry.Delta,
                        balance = entry.Balance,
                        revision = entry.Revision,
                        reason = entry.Reason,
                        actor = entry.Actor
                    })
                }));
            });
        if (!bill.Ok) return bill;

        var credit = plane.Register(
            new ActionDescriptor(Credit, "给钱包加钱（脚本的备用资金走这里；**模型任何等级都不能调**）", Control, Mutating: true,
                ParamsJson: ParamsJson, Subject: "amount",
                // 身份，不是深度：把钱加进钱包是"某个人决定把一枚递过来"或"框架自己结算"，永远不是模型的决定。
                // 把等级抬得再高也不能让它变成模型的——那样它就是给自己筹钱，而这正是等级存在的理由。
                Only: [ActorKind.User, ActorKind.Script, ActorKind.System]),
            async (actor, arguments, cancellationToken) =>
            {
                var (amount, reason, error) = ReadAmount(arguments);
                if (error is not null) return Result<JsonElement>.Failure(error);
                var credited = await ledger.CreditAsync(amount, $"script:{reason}", actor.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (!credited.Ok || credited.Value is null) return Result<JsonElement>.Failure(credited.Error!);
                return Result<JsonElement>.Success(JsonSerializer.SerializeToElement(
                    new { balance = credited.Value.Balance, revision = credited.Value.Revision }));
            });
        if (!credit.Ok) return credit;

        var debit = plane.Register(
            new ActionDescriptor(Debit, "从钱包扣钱（要 framework；模型不能调：花钱要有花的地方，扣钱是结算的事）", Control, Mutating: true,
                ParamsJson: ParamsJson, Subject: "amount",
                Only: [ActorKind.User, ActorKind.Script, ActorKind.System]),
            async (actor, arguments, cancellationToken) =>
            {
                var (amount, reason, error) = ReadAmount(arguments);
                if (error is not null) return Result<JsonElement>.Failure(error);
                var debited = await ledger.DebitAsync(amount, $"script:{reason}", actor.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (!debited.Ok || debited.Value is null) return Result<JsonElement>.Failure(debited.Error!);
                return Result<JsonElement>.Success(JsonSerializer.SerializeToElement(
                    new { balance = debited.Value.Balance, revision = debited.Value.Revision }));
            });
        if (!debit.Ok) return debit;
        return Result.Success();
    }

    private static (long Amount, string Reason, Error? Error) ReadAmount(JsonElement arguments)
    {
        var amount = arguments.TryGetProperty("amount", out var amountJson) ? amountJson.GetInt64() : 0;
        var reason = arguments.TryGetProperty("reason", out var reasonJson) ? reasonJson.GetString() : null;
        if (amount <= 0) return (0, string.Empty, new(ErrorCode.Invalid, "amount 必须是大于 0 的整数。"));
        if (string.IsNullOrWhiteSpace(reason)) return (0, string.Empty, new(ErrorCode.Invalid, "reason 不能为空：钱动了就要有理由。"));
        if (reason!.Length > 120) return (0, string.Empty, new(ErrorCode.Invalid, "reason 太长（上限 120 字）。"));
        return (amount, reason, null);
    }
}
