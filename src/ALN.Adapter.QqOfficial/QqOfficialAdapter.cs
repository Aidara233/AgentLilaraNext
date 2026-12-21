using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALN.Contracts;
using ALN.Contracts.Adapters;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 官方 QQ 机器人（q.qq.com）ADAPTER，按 ALN 接口重写。
/// 入站：C2C / 群@ / 群全量 / 频道@ → <see cref="AdapterEnvelope"/> → EventSink。
/// 出站：POST /v2/{users|groups}/.../messages，被动回复带 msg_id + msg_seq；富媒体先上传取 file_info。
/// 平台动作：通过 <see cref="IRawAdapter"/> 暴露 16 个语义动作 + qq_api 通用 REST（强制官方域名）。
/// </summary>
public sealed class QqOfficialAdapter : AdapterBase, IAdapterHealth, IAdapterIdentity, IRawAdapter
{
    private readonly QqOfficialConfig _config;
    private readonly QqOfficialConnection _connection;
    private readonly IEventSink _sink;
    private readonly IModuleLogger _log;
    private readonly IBinaryFileAccess? _files;
    private readonly HttpClient _mediaHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly ProactiveRateLimiter _proactiveLimiter = new();

    private CancellationTokenSource? _run;
    private Task? _loop;
    private volatile string? _detail;
    private long _messagesSent;
    private long _messagesReceived;

    private sealed class ReplyContext
    {
        public required string MsgId;
        public required string EventId;
        public required string RawOpenId;
        /// <summary>入站 message_scene.ext 的 msg_idx，用于出站 message_reference 引用回复。</summary>
        public string? RefIdx;
        public int Seq;
        public DateTime At;
    }
    private readonly ConcurrentDictionary<string, ReplyContext> _replies = new(StringComparer.Ordinal);
    private const int MaxReplyContexts = 500;
    private readonly ConcurrentDictionary<string, DateTime> _recentGroupMsgIds = new(StringComparer.Ordinal);

    public QqOfficialAdapter(AdapterSpec spec, IEventSink sink, IModuleLogger log, IBinaryFileAccess? files = null)
        : base(spec.Address, spec.Descriptor)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _files = files;
        _config = QqOfficialConfig.Parse(spec.Settings);
        if (string.IsNullOrWhiteSpace(_config.AppId) || string.IsNullOrWhiteSpace(_config.AppSecret))
            throw new ArgumentException("官方QQ适配器设置必须包含 appId 与 appSecret。", nameof(spec));
        _connection = new QqOfficialConnection(_config, log);
        _detail = "未连接";
    }

    public bool Connected => _connection.IsConnected;
    public string? AccountId => _connection.BotUserId;
    public string? DisplayName => null;
    public string? HealthDetail => _connection.IsConnected
        ? $"已连接官方QQ（{AccountId ?? "?"}）"
        : _detail ?? _connection.LastError;

    public override async ValueTask<Result> StartAsync(CancellationToken cancellationToken)
    {
        if (IsRunning && _loop is not null) return Result.Success();
        var started = await base.StartAsync(cancellationToken).ConfigureAwait(false);
        if (!started.Ok) return started;
        _run = new CancellationTokenSource();
        _loop = Task.Run(() => _connection.RunAsync(HandleDispatchAsync, _run.Token), CancellationToken.None);
        return Result.Success();
    }

    public override async ValueTask<Result> StopAsync(CancellationToken cancellationToken)
    {
        if (_run is { } run)
        {
            await run.CancelAsync().ConfigureAwait(false);
            if (_loop is { } loop)
            {
                try { await loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
                catch (TimeoutException) { _log.Warn("官方QQ适配器重连循环停止超时", null); }
                catch (OperationCanceledException) { }
            }
            run.Dispose();
            _run = null;
            _loop = null;
            _detail = "已停止";
        }
        _log.Info("官方QQ适配器已停止", null);
        return await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    // ── 入站 ──
    private async Task HandleDispatchAsync(JsonElement payload)
    {
        var t = QqOfficialProtocol.Str(payload, "t") ?? "";
        try
        {
            switch (t)
            {
                case QqOfficialProtocol.EvtC2CMessageCreate when _config.EnableC2C:
                    await HandleC2CAsync(payload).ConfigureAwait(false);
                    break;
                case QqOfficialProtocol.EvtGroupAtMessageCreate when _config.EnableGroup:
                    await HandleGroupAsync(payload, fromAtEvent: true).ConfigureAwait(false);
                    break;
                case QqOfficialProtocol.EvtGroupMessageCreate when _config.EnableGroup:
                    await HandleGroupAsync(payload, fromAtEvent: false).ConfigureAwait(false);
                    break;
                case QqOfficialProtocol.EvtAtMessageCreate when _config.EnableGuild:
                    await HandleGuildAsync(payload).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Warn("官方QQ入站处理异常", new Dictionary<string, string> { ["event"] = t, ["error"] = ex.Message });
        }
    }

    private async ValueTask HandleC2CAsync(JsonElement payload)
    {
        var d = QqOfficialProtocol.Prop(payload, "d");
        var openId = QqOfficialProtocol.Str(QqOfficialProtocol.Prop(d, "author"), "user_openid");
        if (string.IsNullOrEmpty(openId)) return;

        var msgId = QqOfficialProtocol.Str(d, "id") ?? "";
        var eventId = QqOfficialProtocol.Str(payload, "id") ?? "";
        var conversationId = QqOfficialProtocol.PrivatePrefix + NormalizeId(openId);
        var mentions = QqOfficialProtocol.Prop(d, "mentions");
        var content = QqOfficialProtocol.ComposeInboundContent(QqOfficialProtocol.Str(d, "content"), mentions, d);
        if (string.IsNullOrWhiteSpace(content) && !HasAttachments(d)) return;

        QqOfficialProtocol.ParseSceneExt(d, out var msgIdx, out _);
        TrackReply(conversationId, msgId, eventId, openId, msgIdx);
        Interlocked.Increment(ref _messagesReceived);
        var attachments = await ParseAttachmentsAsync(d).ConfigureAwait(false);
        await PublishAsync(conversationId, msgId, content,
            QqOfficialProtocol.ParseTimestamp(QqOfficialProtocol.Prop(d, "timestamp")),
            NormalizeId(openId), mentionsSelf: true,
            senderName: ShortId(openId), attachments: attachments).ConfigureAwait(false);
    }

    private async ValueTask HandleGroupAsync(JsonElement payload, bool fromAtEvent)
    {
        var d = QqOfficialProtocol.Prop(payload, "d");
        var groupOpenId = QqOfficialProtocol.Str(d, "group_openid");
        var author = QqOfficialProtocol.Prop(d, "author");
        var memberOpenId = QqOfficialProtocol.Str(author, "member_openid");
        if (string.IsNullOrEmpty(groupOpenId) || string.IsNullOrEmpty(memberOpenId)) return;
        // 全量模式下机器人自己/其他机器人的消息不回，避免死循环
        if (QqOfficialProtocol.Bool(author, "bot")) return;

        var msgId = QqOfficialProtocol.Str(d, "id") ?? "";
        if (!string.IsNullOrEmpty(msgId) && !_recentGroupMsgIds.TryAdd(msgId, DateTime.UtcNow)) return;
        TrimRecent();

        var eventId = QqOfficialProtocol.Str(payload, "id") ?? "";
        var conversationId = QqOfficialProtocol.GroupPrefix + NormalizeId(groupOpenId);
        var mentions = QqOfficialProtocol.Prop(d, "mentions");
        var content = QqOfficialProtocol.ComposeInboundContent(QqOfficialProtocol.Str(d, "content"), mentions, d);
        if (string.IsNullOrWhiteSpace(content) && !HasAttachments(d)) return;

        var mentionsBot = fromAtEvent || QqOfficialProtocol.MentionsBot(mentions);
        QqOfficialProtocol.ParseSceneExt(d, out var msgIdx, out _);
        TrackReply(conversationId, msgId, eventId, groupOpenId, msgIdx);
        Interlocked.Increment(ref _messagesReceived);
        var attachments = await ParseAttachmentsAsync(d).ConfigureAwait(false);
        var nickname = QqOfficialProtocol.Str(author, "member_nickname") ?? QqOfficialProtocol.Str(author, "username");
        await PublishAsync(conversationId, msgId, content,
            QqOfficialProtocol.ParseTimestamp(QqOfficialProtocol.Prop(d, "timestamp")),
            NormalizeId(memberOpenId), mentionsSelf: mentionsBot,
            senderName: string.IsNullOrWhiteSpace(nickname) ? ShortId(memberOpenId) : nickname,
            attachments: attachments).ConfigureAwait(false);
    }

    private ValueTask HandleGuildAsync(JsonElement payload)
    {
        var d = QqOfficialProtocol.Prop(payload, "d");
        var authorId = QqOfficialProtocol.Str(QqOfficialProtocol.Prop(d, "author"), "id");
        var channelIdRaw = QqOfficialProtocol.Str(d, "channel_id");
        if (string.IsNullOrEmpty(authorId) || string.IsNullOrEmpty(channelIdRaw)) return ValueTask.CompletedTask;
        var msgId = QqOfficialProtocol.Str(d, "id") ?? "";
        var eventId = QqOfficialProtocol.Str(payload, "id") ?? "";
        var conversationId = QqOfficialProtocol.GuildPrefix + channelIdRaw;
        var content = QqOfficialProtocol.ComposeInboundContent(QqOfficialProtocol.Str(d, "content"),
            QqOfficialProtocol.Prop(d, "mentions"), d);
        if (string.IsNullOrWhiteSpace(content)) return ValueTask.CompletedTask;

        QqOfficialProtocol.ParseSceneExt(d, out var msgIdx, out _);
        TrackReply(conversationId, msgId, eventId, channelIdRaw, msgIdx);
        Interlocked.Increment(ref _messagesReceived);
        var name = QqOfficialProtocol.Str(QqOfficialProtocol.Prop(d, "author"), "username");
        return PublishAsync(conversationId, msgId, content,
            QqOfficialProtocol.ParseTimestamp(QqOfficialProtocol.Prop(d, "timestamp")),
            authorId, mentionsSelf: true, senderName: name ?? ShortId(authorId));
    }

    private async ValueTask PublishAsync(string conversationId, string? msgId, string text, DateTimeOffset at,
        string senderId, bool mentionsSelf, string? senderName,
        IReadOnlyList<InboundAttachment>? attachments = null)
    {
        var envelope = new AdapterEnvelope(Address, Descriptor.PlatformId, conversationId, msgId, text, at,
            senderId, mentionsSelf, senderName, null, attachments);
        var published = await _sink.PublishAsync(new RoutedEvent(EventNames.AdapterEnvelope, Address,
            envelope.EventId, JsonSerializer.Serialize(envelope, JsonOptions)), CancellationToken.None).ConfigureAwait(false);
        if (!published.Ok)
            _log.Warn("官方QQ入站消息未能入队", new Dictionary<string, string>
            {
                ["conversation"] = conversationId, ["error"] = published.Error?.Message ?? ""
            });
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // ── 出站 ──
    public override async ValueTask<Result<SendResult>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        if (!IsRunning) return Result<SendResult>.Failure(new Error(ErrorCode.Unavailable, "官方QQ适配器未运行。"));
        if (!TryResolveUrl(message.PlatformConversationId, out var url, out var channelId))
            return Result<SendResult>.Failure(new Error(ErrorCode.Invalid,
                $"无法识别的会话 id（应为 group_/private_/guild_ 前缀）：{message.PlatformConversationId}"));

        var blocks = message.Blocks ?? [];
        var isGroup = message.PlatformConversationId.StartsWith(QqOfficialProtocol.GroupPrefix, StringComparison.Ordinal);
        var hasMention = blocks.Any(b => b is MentionBlock);
        // 图片/文件块：先上传取 file_info，一次只发一个媒体；失败降级为文字并说明
        var media = blocks.OfType<ImageBlock>().FirstOrDefault()?.Picture
                    ?? blocks.OfType<FileBlock>().FirstOrDefault()?.File;
        var text = blocks.Count > 0 ? BuildOutgoingText(blocks, plainMention: isGroup && media is not null) : message.Text;
        var note = string.Empty;

        // 被动回复窗口 60 分钟（官方 2026-11-17 由 5 分钟延长）；过期不自动降级为主动消息，
        // 而是明确失败——让调用方知道这条回复发不出去，而不是悄悄变成一次主动打扰。
        var replyWindow = TimeSpan.FromMinutes(60);
        _replies.TryGetValue(channelId, out var ctx);
        // 引用回复由模型显式决定：speak 的 quote=true 传 "REFIDX" 表示引用本条入站，
        // 也可直接指定 REFIDX_...；ReplyTo 平时是被动回复的 msg_id，不自动变成引用。
        var referenceId = message.ReplyTo == "REFIDX" ? ctx?.RefIdx
            : message.ReplyTo is { } rto && rto.StartsWith("REFIDX_", StringComparison.Ordinal) ? rto
            : null;
        if (ctx is not null && DateTime.UtcNow - ctx.At > replyWindow)
            return Result<SendResult>.Failure(new Error(ErrorCode.Unavailable,
                $"频道 {channelId} 的被动回复窗口（60 分钟）已过期，请以主动消息动作显式发送"));

        // 单聊每条最多 4 次、群聊 5 次（管理员可配到 50），绝非统一 5：
        // 单聊第 5 次会撞官方 40034128。按会话前缀取对应上限。
        var seqLimit = channelId.StartsWith(QqOfficialProtocol.PrivatePrefix, StringComparison.Ordinal)
            ? _config.C2CMaxMsgSeq
            : _config.GroupMaxMsgSeq;
        var msgSeq = ctx is not null ? Interlocked.Increment(ref ctx.Seq) : 1;
        if (msgSeq > seqLimit)
        {
            var scene = channelId.StartsWith(QqOfficialProtocol.PrivatePrefix, StringComparison.Ordinal) ? "单聊" : "群聊";
            return Result<SendResult>.Failure(new Error(ErrorCode.Unavailable,
                $"频道 {channelId} 被动回复序号超过上限 {seqLimit}（{scene}）；如需继续请用主动消息动作"));
        }
        var eventIdForReply = string.IsNullOrEmpty(ctx?.MsgId) ? ctx?.EventId : null;

        JsonObject payload;
        if (media is not null)
        {
            var fileInfo = await UploadMediaAsync(media, url, cancellationToken).ConfigureAwait(false);
            if (fileInfo is not null)
                payload = QqOfficialProtocol.BuildMediaPayload(fileInfo, ctx?.MsgId, eventIdForReply, msgSeq, referenceId);
            else
            {
                note = "附件上传失败，改为文字发送";
                payload = QqOfficialProtocol.BuildTextPayload(string.IsNullOrWhiteSpace(text) ? "[附件]" : text,
                    ctx?.MsgId, eventIdForReply, msgSeq, referenceId);
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(text))
                return Result<SendResult>.Failure(new Error(ErrorCode.Invalid, "出站文本不能为空。"));
            // 群聊 @ 用户官方只支持 markdown 消息 + <qqbot-at-user id="..." />
            payload = isGroup && hasMention
                ? QqOfficialProtocol.BuildMarkdownPayload(QqOfficialProtocol.FormatOutboundAtTags(text),
                    ctx?.MsgId, eventIdForReply, msgSeq, referenceId)
                : QqOfficialProtocol.BuildTextPayload(text, ctx?.MsgId, eventIdForReply, msgSeq, referenceId);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var resp = await _connection.SendRestAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return Result<SendResult>.Failure(new Error(ErrorCode.Unavailable,
                $"发送失败 HTTP {(int)resp.StatusCode}: {Truncate(body)}"));
        var (ok, err, platformId, outcome) = ReadApiResult(body);
        if (outcome == QqOfficialProtocol.ApiOutcome.PendingAudit)
            return Result<SendResult>.Success(new SendResult(true, platformId ?? message.PlatformConversationId,
                "主动消息已进入官方审核（304023），平台尚未投递；这不是失败", PlatformMessageId: platformId));
        if (!ok)
            return Result<SendResult>.Failure(new Error(ErrorCode.Unavailable, err ?? "发送失败"));

        Interlocked.Increment(ref _messagesSent);
        return Result<SendResult>.Success(new SendResult(true, platformId ?? message.PlatformConversationId,
            string.IsNullOrEmpty(note) ? null : note, PlatformMessageId: platformId));
    }

    private static string BuildOutgoingText(IReadOnlyList<MessageBlock> blocks, bool plainMention = false)
    {
        var sb = new StringBuilder();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock t: sb.Append(t.Text); break;
                case MentionBlock m: sb.Append(plainMention ? "@" + m.Id : "<@" + m.Id + ">"); break;
                case ImageBlock: sb.Append("[图片]"); break;
                case FileBlock f: sb.Append("[文件：").Append(f.SuggestedName).Append(']'); break;
                case FaceBlock: break;
            }
        }
        return sb.ToString().Trim();
    }

    private bool TryResolveUrl(string conversationId, out string url, out string channelId)
    {
        url = string.Empty;
        channelId = conversationId;
        if (conversationId.StartsWith(QqOfficialProtocol.GroupPrefix, StringComparison.Ordinal))
        {
            url = QqOfficialProtocol.GroupMessageUrl(RestoreId(conversationId, QqOfficialProtocol.GroupPrefix));
            return true;
        }
        if (conversationId.StartsWith(QqOfficialProtocol.PrivatePrefix, StringComparison.Ordinal))
        {
            url = QqOfficialProtocol.C2CMessageUrl(RestoreId(conversationId, QqOfficialProtocol.PrivatePrefix));
            return true;
        }
        if (conversationId.StartsWith(QqOfficialProtocol.GuildPrefix, StringComparison.Ordinal))
        {
            url = QqOfficialProtocol.ChannelMessageUrl(conversationId[QqOfficialProtocol.GuildPrefix.Length..]);
            return true;
        }
        return false;
    }

    // ── 平台动作（adapters.raw）──
    public async ValueTask<Result<JsonElement>> RawAsync(string action, JsonElement parameters, CancellationToken cancellationToken)
    {
        try
        {
            return (action.ToLowerInvariant()) switch
            {
                "recall" => await DoRecallAsync(parameters, cancellationToken).ConfigureAwait(false),
                "get_group_info" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.GroupInfoUrl(g), "群信息", cancellationToken).ConfigureAwait(false),
                "get_bot_state" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.GroupBotStateUrl(g), "机器人群内状态", cancellationToken).ConfigureAwait(false),
                "get_announces" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.GroupAnnouncesUrl(g), "群公告", cancellationToken).ConfigureAwait(false),
                "get_user_info" => await DoSimpleGetAsync(parameters, "user_openid", QqOfficialProtocol.UserInfoUrl, "用户信息", cancellationToken).ConfigureAwait(false),
                "get_restrict" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.RestrictChatUrl(g), "群禁言状态", cancellationToken).ConfigureAwait(false),
                "set_restrict" => await DoGroupPostJsonAsync(parameters, "members_json", g => QqOfficialProtocol.RestrictChatUrl(g), "members", "设置群禁言", cancellationToken).ConfigureAwait(false),
                "get_join_requests" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.JoinRequestListUrl(g), "入群申请列表", cancellationToken).ConfigureAwait(false),
                "approve_join" => await DoApproveJoinAsync(parameters, cancellationToken).ConfigureAwait(false),
                "list_join_strategies" => await DoRawRequestAsync(HttpMethod.Get, QqOfficialProtocol.JoinApprovalStrategyUrl(), null, "入群审批策略", cancellationToken).ConfigureAwait(false),
                "get_members" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.GroupMembersUrl(g), "群成员列表", cancellationToken).ConfigureAwait(false),
                "get_member" => await DoGroupGetAsync(parameters, g => QqOfficialProtocol.GroupMembersUrl(g, Param(parameters, "member_openid") ?? ""), "群成员信息", cancellationToken).ConfigureAwait(false),
                "remove_members" => await DoGroupPostJsonAsync(parameters, "member_openids_json", g => QqOfficialProtocol.BatchRemoveMembersUrl(g), "member_openids", "移出群成员", cancellationToken).ConfigureAwait(false),
                "blacklist" => await DoBlacklistAsync(parameters, cancellationToken).ConfigureAwait(false),
                "get_bot_self" => await DoRawRequestAsync(HttpMethod.Get, QqOfficialProtocol.BotSelfUrl(), null, "机器人详情", cancellationToken).ConfigureAwait(false),
                "get_bot_guilds" => await DoRawRequestAsync(HttpMethod.Get, QqOfficialProtocol.BotGuildsUrl(), null, "机器人频道列表", cancellationToken).ConfigureAwait(false),
                "send_proactive" => await DoSendProactiveAsync(parameters, cancellationToken).ConfigureAwait(false),
                "qq_api" => await DoQqApiAsync(parameters, cancellationToken).ConfigureAwait(false),
                _ => Result<JsonElement>.Failure(new Error(ErrorCode.Invalid, $"官方QQ机器人不支持动作: {action}"))
            };
        }
        catch (Exception ex)
        {
            _log.Warn("官方QQ动作执行异常", new Dictionary<string, string> { ["action"] = action, ["error"] = ex.Message });
            return Result<JsonElement>.Failure(new Error(ErrorCode.Internal, ex.Message));
        }
    }

    private string? Param(JsonElement p, string key) => QqOfficialProtocol.Str(p, key)?.Trim();

    private string? ResolveGroupChannel(JsonElement parameters)
    {
        var channel = Param(parameters, "channel_id");
        if (!string.IsNullOrEmpty(channel) && channel.StartsWith(QqOfficialProtocol.GroupPrefix, StringComparison.Ordinal))
            return channel;
        return _replies.Keys.FirstOrDefault(k => k.StartsWith(QqOfficialProtocol.GroupPrefix, StringComparison.Ordinal));
    }

    private ValueTask<Result<JsonElement>> DoGroupGetAsync(JsonElement p, Func<string, string> url, string label, CancellationToken ct)
    {
        var channel = ResolveGroupChannel(p);
        if (channel is null) return ValueTask.FromResult(NoGroup());
        return DoRawRequestAsync(HttpMethod.Get, url(RestoreId(channel, QqOfficialProtocol.GroupPrefix)), null, label, ct);
    }

    private ValueTask<Result<JsonElement>> DoSimpleGetAsync(JsonElement p, string key, Func<string, string> url, string label, CancellationToken ct)
    {
        var id = Param(p, key);
        if (string.IsNullOrEmpty(id)) return ValueTask.FromResult(Missing(key));
        return DoRawRequestAsync(HttpMethod.Get, url(id), null, label, ct);
    }

    private async ValueTask<Result<JsonElement>> DoGroupPostJsonAsync(JsonElement p, string jsonKey, Func<string, string> url, string wrapKey, string label, CancellationToken ct)
    {
        var raw = Param(p, jsonKey);
        if (string.IsNullOrEmpty(raw)) return Missing(jsonKey);
        var channel = ResolveGroupChannel(p);
        if (channel is null) return NoGroup();
        var body = new JsonObject { [wrapKey] = JsonNode.Parse(raw) };
        return await DoRawRequestAsync(HttpMethod.Post, url(RestoreId(channel, QqOfficialProtocol.GroupPrefix)), body, label, ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<JsonElement>> DoApproveJoinAsync(JsonElement p, CancellationToken ct)
    {
        var member = Param(p, "member_openid");
        if (string.IsNullOrEmpty(member)) return Missing("member_openid");
        var op = Param(p, "op");
        if (string.IsNullOrEmpty(op)) return Missing("op");
        var channel = ResolveGroupChannel(p);
        if (channel is null) return NoGroup();
        var body = new JsonObject { ["op"] = op };
        if (Param(p, "join_request_id") is { } jrid) body["join_request_id"] = jrid;
        if (Param(p, "reject_reason") is { } reason) body["reject_reason"] = reason;
        var url = QqOfficialProtocol.ApprovalJoinRequestUrl(RestoreId(channel, QqOfficialProtocol.GroupPrefix), member);
        return await DoRawRequestAsync(HttpMethod.Post, url, body, "入群申请审批", ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<JsonElement>> DoBlacklistAsync(JsonElement p, CancellationToken ct)
    {
        var channel = ResolveGroupChannel(p);
        if (channel is null) return NoGroup();
        var url = QqOfficialProtocol.MemberBlacklistUrl(RestoreId(channel, QqOfficialProtocol.GroupPrefix));
        var op = Param(p, "op");
        if (string.IsNullOrWhiteSpace(op))
            return await DoRawRequestAsync(HttpMethod.Get, url, null, "群黑名单", ct).ConfigureAwait(false);
        var ids = Param(p, "member_openids_json");
        if (string.IsNullOrEmpty(ids)) return Missing("member_openids_json");
        var body = new JsonObject { ["op"] = op, ["member_openids"] = JsonNode.Parse(ids) };
        return await DoRawRequestAsync(HttpMethod.Post, url, body, "群黑名单操作", ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<JsonElement>> DoRecallAsync(JsonElement p, CancellationToken ct)
    {
        var msgId = Param(p, "message_id");
        if (string.IsNullOrEmpty(msgId)) return Missing("message_id");
        var channel = Param(p, "channel_id") ?? _replies.Keys.FirstOrDefault();
        if (channel is null) return Fail("无法确定频道，请传 channel_id");
        string url;
        if (channel.StartsWith(QqOfficialProtocol.GroupPrefix, StringComparison.Ordinal))
            url = QqOfficialProtocol.GroupRecallUrl(RestoreId(channel, QqOfficialProtocol.GroupPrefix), msgId);
        else if (channel.StartsWith(QqOfficialProtocol.PrivatePrefix, StringComparison.Ordinal))
            url = QqOfficialProtocol.C2CRecallUrl(RestoreId(channel, QqOfficialProtocol.PrivatePrefix), msgId);
        else
            return Fail("频道前缀不匹配（撤回仅支持群/单聊）");
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        using var resp = await _connection.SendRestAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return Fail($"撤回失败 HTTP {(int)resp.StatusCode}: {Truncate(body)}");
        return JsonSuccess(body);
    }

    /// <summary>
    /// 显式主动消息动作 send_proactive：不携带 msg_id / event_id / msg_seq（官方据此判为主动消息）。
    /// 参数：target_type=c2c|group、target_openid、content、可选 is_wakeup（C2C 互动召回）、
    /// msg_type（默认 0 文本）、markdown（msg_type=2 时）。被动回复过期后由调用方显式调用本动作，
    /// 适配器绝不自动降级。发送前做本地频控（20/qpm + 1000/天/目标）。
    /// </summary>
    private async ValueTask<Result<JsonElement>> DoSendProactiveAsync(JsonElement p, CancellationToken ct)
    {
        var targetType = (Param(p, "target_type") ?? "").Trim().ToLowerInvariant();
        var openId = Param(p, "target_openid");
        if (string.IsNullOrEmpty(openId)) return Missing("target_openid");

        string url;
        switch (targetType)
        {
            case "c2c" or "user" or "private":
                url = QqOfficialProtocol.C2CMessageUrl(openId);
                break;
            case "group":
                url = QqOfficialProtocol.GroupMessageUrl(openId);
                break;
            default:
                return Fail("target_type 必须是 c2c 或 group");
        }

        var (allowed, reason) = _proactiveLimiter.TryTake($"{targetType}:{openId}");
        if (!allowed) return Fail(reason ?? "主动消息频控超额");

        var msgType = 0;
        if (Param(p, "msg_type") is { } mt && int.TryParse(mt, out var parsed)) msgType = parsed;
        var payload = new JsonObject { ["msg_type"] = msgType };
        if (msgType == 2)
        {
            var markdown = Param(p, "markdown");
            if (string.IsNullOrEmpty(markdown)) return Missing("markdown");
            payload["markdown"] = JsonNode.Parse(markdown);
        }
        else
        {
            var content = Param(p, "content");
            if (string.IsNullOrEmpty(content)) return Missing("content");
            payload["content"] = QqOfficialProtocol.Truncate(content, 4500);
        }
        // 互动召回：仅 C2C，用户主动对话后 30 天内每周期一条
        if (targetType is "c2c" or "user" or "private" &&
            Param(p, "is_wakeup") is { } wakeup && bool.TryParse(wakeup, out var w) && w)
            payload["is_wakeup"] = true;

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var resp = await _connection.SendRestAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return Fail($"主动消息发送失败 HTTP {(int)resp.StatusCode}: {Truncate(text)}");
        var (ok, err, _, outcome) = ReadApiResult(text);
        if (outcome == QqOfficialProtocol.ApiOutcome.PendingAudit)
            return JsonSuccess("{\"status\":\"pending_audit\",\"note\":\"主动消息已进入官方审核（304023），平台尚未投递\"}");
        if (!ok) return Fail(err ?? "主动消息发送失败");
        Interlocked.Increment(ref _messagesSent);
        return JsonSuccess(text);
    }

    private async ValueTask<Result<JsonElement>> DoQqApiAsync(JsonElement p, CancellationToken ct)
    {
        var methodRaw = Param(p, "method");
        if (string.IsNullOrEmpty(methodRaw)) return Missing("method");
        var path = Param(p, "path");
        if (string.IsNullOrEmpty(path)) return Missing("path");
        if (!QqOfficialProtocol.TryApiPath(path, out var url))
            return Fail("path 必须是官方域名下的相对路径");
        JsonObject? body = null;
        if (Param(p, "body_json") is { } raw && !string.IsNullOrWhiteSpace(raw))
            body = JsonNode.Parse(raw) as JsonObject;
        var method = new HttpMethod(methodRaw.ToUpperInvariant());
        return await DoRawRequestAsync(method, url, body, "通用官方API", ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<JsonElement>> DoRawRequestAsync(HttpMethod method, string url, JsonObject? body, string label, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _connection.SendRestAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return Fail($"{label}失败 HTTP {(int)resp.StatusCode}: {Truncate(text)}");
        var (ok, err, _, _) = ReadApiResult(text);
        if (!ok) return Fail(err ?? $"{label}失败");
        return JsonSuccess(text);
    }

    private static (bool Ok, string? Error, string? Id, QqOfficialProtocol.ApiOutcome Outcome) ReadApiResult(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (true, null, null, QqOfficialProtocol.ApiOutcome.Ok);
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (true, null, null, QqOfficialProtocol.ApiOutcome.Ok);
            var code = QqOfficialProtocol.ReadCode(root);
            var outcome = QqOfficialProtocol.Classify(code);
            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (outcome == QqOfficialProtocol.ApiOutcome.PendingAudit)
                return (true, null, id, outcome);
            if (outcome != QqOfficialProtocol.ApiOutcome.Ok)
            {
                var hint = outcome switch
                {
                    QqOfficialProtocol.ApiOutcome.PassiveRejected => "被动回复被拒（超时或超次数），请改用主动消息动作",
                    QqOfficialProtocol.ApiOutcome.Duplicate => "相同 msg_id+msg_seq 重复，已去重",
                    _ => $"返回错误码 {code}"
                };
                return (false, $"{hint}: {Truncate(text)}", id, outcome);
            }
            return (true, null, id, outcome);
        }
        catch (JsonException) { return (true, null, null, QqOfficialProtocol.ApiOutcome.Ok); }
    }

    private static Result<JsonElement> JsonSuccess(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Result<JsonElement>.Success(JsonDocument.Parse("{}").RootElement.Clone());
        try { return Result<JsonElement>.Success(JsonDocument.Parse(text).RootElement.Clone()); }
        catch (JsonException) { return Result<JsonElement>.Success(JsonDocument.Parse("{\"raw\":" + JsonSerializer.Serialize(text) + "}").RootElement.Clone()); }
    }
    private static Result<JsonElement> Fail(string message) =>
        Result<JsonElement>.Failure(new Error(ErrorCode.Invalid, message));
    private static Result<JsonElement> Missing(string key) => Fail($"缺少参数 {key}");
    private static Result<JsonElement> NoGroup() => Fail("无法确定群频道，请传 channel_id");

    private async ValueTask<string?> UploadMediaAsync(MediaRef media, string messageUrl, CancellationToken ct)
    {
        try
        {
            if (_files is null) return null;
            var opened = await _files.OpenReadAsync(media.Scope, media.Path, ct).ConfigureAwait(false);
            if (!opened.Ok || opened.Value is null) return null;
            byte[] bytes;
            using (var stream = opened.Value)
            using (var ms = new MemoryStream())
            {
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                bytes = ms.ToArray();
            }
            if (bytes.Length > 5 * 1024 * 1024) return null;
            var uploadUrl = messageUrl.EndsWith("/messages", StringComparison.Ordinal)
                ? messageUrl[..^"/messages".Length] + "/files" : null;
            if (uploadUrl is null) return null;
            var body = new JsonObject
            {
                ["file_type"] = QqOfficialProtocol.GuessFileType(media.Path),
                ["file_name"] = Path.GetFileName(media.Path),
                ["file_data"] = Convert.ToBase64String(bytes),
                ["srv_send_msg"] = false
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            using var resp = await _connection.SendRestAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(text);
            return QqOfficialProtocol.Str(json.RootElement, "file_info");
        }
        catch (Exception ex)
        {
            _log.Warn("官方QQ媒体上传异常", new Dictionary<string, string> { ["error"] = ex.Message });
            return null;
        }
    }

    // ── 工具 ──
    private string NormalizeId(string openId) =>
        _config.MapOpenIdToNumber ? QqOfficialProtocol.OpenIdToNumber(openId).ToString() : openId;

    private string RestoreId(string channelId, string prefix)
    {
        var id = channelId[prefix.Length..];
        if (!_config.MapOpenIdToNumber) return id;
        return _replies.TryGetValue(channelId, out var ctx) && !string.IsNullOrEmpty(ctx.RawOpenId) ? ctx.RawOpenId : id;
    }

    private static string ShortId(string id) => string.IsNullOrEmpty(id) ? "" : id.Length <= 8 ? id : id[..8];

    private void TrackReply(string channelId, string msgId, string eventId, string rawOpenId, string? refIdx = null)
    {
        if (string.IsNullOrEmpty(msgId) && string.IsNullOrEmpty(eventId)) return;
        if (_replies.Count >= MaxReplyContexts)
            foreach (var old in _replies.OrderBy(kv => kv.Value.At).Take(50))
                _replies.TryRemove(old.Key, out _);
        _replies[channelId] = new ReplyContext
        {
            MsgId = msgId, EventId = eventId, RawOpenId = rawOpenId, RefIdx = refIdx, At = DateTime.UtcNow
        };
    }

    private void TrimRecent()
    {
        if (_recentGroupMsgIds.Count < 512) return;
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        foreach (var kv in _recentGroupMsgIds)
            if (kv.Value < cutoff) _recentGroupMsgIds.TryRemove(kv.Key, out _);
    }

    private static bool HasAttachments(JsonElement d)
    {
        var a = QqOfficialProtocol.Prop(d, "attachments");
        return a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0;
    }

    private const int MaxInlineImageBytes = 8 * 1024 * 1024;

    private async Task<List<InboundAttachment>?> ParseAttachmentsAsync(JsonElement d)
    {
        var arr = QqOfficialProtocol.Prop(d, "attachments");
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0) return null;
        var result = new List<InboundAttachment>();
        foreach (var a in arr.EnumerateArray())
        {
            var url = QqOfficialProtocol.Str(a, "url");
            if (string.IsNullOrEmpty(url)) continue;
            var mediaType = GuessMediaType(url);
            try
            {
                // 官方事件给的是临时下载 URL（qpic.cn），不需要 QQBot token；用一个独立、
                // 有超时和大小上限的 HttpClient 取真实字节。下载失败不能丢掉消息正文：
                // 跳过这张图、留一条日志，让文字照常投递（docs/28 的"回执而非失败"）。
                using var resp = await _mediaHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    _log.Warn("官方QQ图片下载失败", new Dictionary<string, string>
                    { ["status"] = ((int)resp.StatusCode).ToString(), ["url"] = Truncate(url, 160) });
                    continue;
                }
                var declared = resp.Content.Headers.ContentLength;
                if (declared is > MaxInlineImageBytes)
                {
                    _log.Warn("官方QQ图片过大，跳过", new Dictionary<string, string>
                    { ["bytes"] = declared?.ToString() ?? "?", ["url"] = Truncate(url, 160) });
                    continue;
                }
                using var buffer = new MemoryStream();
                using var imgStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var chunk = new byte[16 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await imgStream.ReadAsync(chunk.AsMemory()).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > MaxInlineImageBytes)
                    {
                        _log.Warn("官方QQ图片下载超过上限，跳过", new Dictionary<string, string>
                        { ["url"] = Truncate(url, 160) });
                        buffer.SetLength(0);
                        break;
                    }
                    buffer.Write(chunk, 0, read);
                }
                if (buffer.Length == 0) continue;
                // Content-Type 比 URL 后缀可靠：qpic 的图片 URL 常常没有扩展名。
                var ct = resp.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(ct) && ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    mediaType = ct!;
                result.Add(new InboundAttachment(MediaKind.Image, mediaType, buffer.ToArray()));
            }
            catch (Exception ex)
            {
                _log.Warn("官方QQ图片下载异常", new Dictionary<string, string>
                { ["error"] = ex.Message, ["url"] = Truncate(url, 160) });
            }
        }
        return result.Count == 0 ? null : result;
    }

    private static string GuessMediaType(string url)
    {
        var ext = Path.GetExtension(url.Split('?')[0]).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "application/octet-stream"
        };
    }

    private static string Truncate(string? text, int max = 300) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
