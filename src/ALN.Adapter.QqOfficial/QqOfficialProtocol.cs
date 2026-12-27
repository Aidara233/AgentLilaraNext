using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 官方 QQ 机器人网关常量与 payload 构造，依据 bot.q.qq.com 官方文档 api-v2。
/// 这里只做纯函数：常量、URL、payload 形状、字段解析；任何 IO 都不在这里。
/// </summary>
public static class QqOfficialProtocol
{
    public const string ApiBase = "https://api.bot.qq.com";
    public const string TokenPath = "/app/getAppAccessToken";
    public const string GatewayPath = "/gateway";
    public const string DefaultGateway = "wss://api.bot.qq.com/websocket/";

    // OpCode
    public const int OpDispatch = 0;
    public const int OpHeartbeat = 1;
    public const int OpIdentify = 2;
    public const int OpResume = 6;
    public const int OpReconnect = 7;
    public const int OpInvalidSession = 9;
    public const int OpHello = 10;
    public const int OpHeartbeatAck = 11;

    // 事件类型
    public const string EvtReady = "READY";
    public const string EvtResumed = "RESUMED";
    public const string EvtC2CMessageCreate = "C2C_MESSAGE_CREATE";
    public const string EvtGroupAtMessageCreate = "GROUP_AT_MESSAGE_CREATE";
    public const string EvtGroupMessageCreate = "GROUP_MESSAGE_CREATE";
    public const string EvtAtMessageCreate = "AT_MESSAGE_CREATE";
    public const string EvtDirectMessageCreate = "DIRECT_MESSAGE_CREATE";

    // 会话 id 前缀（把官方 openid 命名空间映射到 ALN 的 conversation id）
    public const string GroupPrefix = "group_";
    public const string PrivatePrefix = "private_";
    public const string GuildPrefix = "guild_";

    // 官方业务错误码（HTTP 仍 200，靠 err_code / code 区分）
    public const int CodePassiveReplyRejected = 40034128; // 被动回复超时/超次数
    public const int CodeDedup = 40054005;                 // 相同 msg_id + msg_seq 重复
    public const int CodeProactiveAuditPending = 304023;   // 主动消息审核中，非失败

    /// <summary>把官方错误码归类，供调用方决定失败 / 待审 / 可重试。</summary>
    public enum ApiOutcome { Ok, PendingAudit, PassiveRejected, Duplicate, Failed }

    public static ApiOutcome Classify(int? code) => code switch
    {
        null or 0 => ApiOutcome.Ok,
        CodeProactiveAuditPending => ApiOutcome.PendingAudit,
        CodePassiveReplyRejected => ApiOutcome.PassiveRejected,
        CodeDedup => ApiOutcome.Duplicate,
        _ => ApiOutcome.Failed
    };

    /// <summary>
    /// 安全读取整数：官方接口同一字段在不同环境可能返回 JSON 数字或数字字符串，
    /// System.Text.Json 的 TryGetInt32 遇到 String 会直接抛 InvalidOperationException，
    /// 因此这里先判 ValueKind，两种形态都兼容，绝不抛异常。
    /// </summary>
    public static bool TryInt32(JsonElement el, out int value)
    {
        value = 0;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetInt32(out value);
        if (el.ValueKind == JsonValueKind.String) return int.TryParse(el.GetString(), out value);
        return false;
    }

    public static bool TryInt64(JsonElement el, out long value)
    {
        value = 0;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetInt64(out value);
        if (el.ValueKind == JsonValueKind.String) return long.TryParse(el.GetString(), out value);
        return false;
    }

    public static int? ReadCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("err_code", out var ec) && TryInt32(ec, out var e)) return e;
        if (root.TryGetProperty("code", out var c) && TryInt32(c, out var cc)) return cc;
        return null;
    }

    public static JsonObject Heartbeat(long? seq) => new()
    {
        ["op"] = OpHeartbeat,
        ["d"] = seq.HasValue ? JsonValue.Create(seq.Value) : null
    };

    public static JsonObject Identify(string accessToken, long intents, int shardIndex, int shardCount) => new()
    {
        ["op"] = OpIdentify,
        ["d"] = new JsonObject
        {
            ["token"] = "QQBot " + accessToken,
            ["intents"] = intents,
            ["shard"] = new JsonArray(shardIndex, shardCount),
            ["properties"] = new JsonObject
            {
                ["$os"] = "linux",
                ["$browser"] = "aln",
                ["$device"] = "aln"
            }
        }
    };

    public static JsonObject Resume(string accessToken, string sessionId, long seq) => new()
    {
        ["op"] = OpResume,
        ["d"] = new JsonObject
        {
            ["token"] = "QQBot " + accessToken,
            ["session_id"] = sessionId,
            ["seq"] = seq
        }
    };

    // ── URL 构造 ──
    public static string GroupMessageUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/messages";

    public static string C2CMessageUrl(string openId) =>
        $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/messages";

    public static string ChannelMessageUrl(string channelId) =>
        $"{ApiBase}/channels/{Uri.EscapeDataString(channelId)}/messages";

    public static string GroupRecallUrl(string groupOpenId, string messageId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/messages/{Uri.EscapeDataString(messageId)}";

    public static string C2CRecallUrl(string openId, string messageId) =>
        $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/messages/{Uri.EscapeDataString(messageId)}";

    public static string GroupFileUploadUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/files";

    public static string C2CFileUploadUrl(string openId) =>
        $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/files";

    public static string GroupInfoUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/info";

    public static string GroupBotStateUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/bot_state";

    public static string UserInfoUrl(string openId) =>
        $"{ApiBase}/v2/users/{Uri.EscapeDataString(openId)}/info";

    public static string RestrictChatUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/restrict_chat_setting";

    public static string GroupAnnouncesUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/announces";

    public static string JoinRequestListUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/join_request_list";

    public static string ApprovalJoinRequestUrl(string groupOpenId, string memberOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/approval_join_request/{Uri.EscapeDataString(memberOpenId)}";

    public static string GroupMembersUrl(string groupOpenId, string? memberOpenId = null) =>
        memberOpenId is null
            ? $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/members"
            : $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/members/{Uri.EscapeDataString(memberOpenId)}";

    public static string BatchRemoveMembersUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/batch_remove_members";

    public static string MemberBlacklistUrl(string groupOpenId) =>
        $"{ApiBase}/v2/groups/{Uri.EscapeDataString(groupOpenId)}/member_blacklist";

    public static string JoinApprovalStrategyUrl(string? strategyId = null, string? suffix = null)
    {
        var s = $"{ApiBase}/v2/groups/join_approval_strategy";
        if (!string.IsNullOrEmpty(strategyId)) s += "/" + Uri.EscapeDataString(strategyId);
        if (!string.IsNullOrEmpty(suffix)) s += "/" + suffix;
        return s;
    }

    public static string BotSelfUrl() => $"{ApiBase}/users/@me";
    public static string BotGuildsUrl() => $"{ApiBase}/users/@me/guilds";
    public static string MenuUrl() => $"{ApiBase}/v2/menu";

    public static string PanelsUrl(string? panelId = null, bool target = false)
    {
        var s = $"{ApiBase}/v2/panels";
        if (!string.IsNullOrEmpty(panelId)) s += "/" + Uri.EscapeDataString(panelId);
        if (target) s += "/target";
        return s;
    }

    public static string GenerateUrlLinkUrl() => $"{ApiBase}/v2/generate_url_link";

    /// <summary>通用 REST：只接受官方域名下的相对路径，防止被诱导请求外部地址（SSRF）。</summary>
    public static bool TryApiPath(string path, out string url)
    {
        if (!path.StartsWith('/')) path = "/" + path;
        // 拒绝 scheme、协议相对 URL、反斜线，确保是纯相对路径
        if (path.StartsWith("//") || path.Contains('\\') || path.Contains("://"))
        {
            url = string.Empty;
            return false;
        }
        url = ApiBase + path;
        return true;
    }

    // ── 出站 payload ──
    public static JsonObject BuildTextPayload(string content, string? msgId, string? eventId, int msgSeq,
        string? referenceId = null)
    {
        var p = new JsonObject
        {
            ["msg_type"] = 0,
            ["content"] = Truncate(content, 4500),
            ["msg_seq"] = Math.Max(1, msgSeq)
        };
        // msg_id / event_id 二选一：优先 msg_id，无 msg_id 才退化到 event_id（官方要求）。
        if (!string.IsNullOrEmpty(msgId)) p["msg_id"] = msgId;
        else if (!string.IsNullOrEmpty(eventId)) p["event_id"] = eventId;
        if (!string.IsNullOrEmpty(referenceId)) p["message_reference"] = new JsonObject { ["message_id"] = referenceId };
        return p;
    }

    /// <summary>群聊 @ 用户只支持 markdown 消息 + &lt;qqbot-at-user id="member_openid" /&gt;。</summary>
    public static JsonObject BuildMarkdownPayload(string markdown, string? msgId, string? eventId, int msgSeq,
        string? referenceId = null)
    {
        var p = new JsonObject
        {
            ["msg_type"] = 2,
            ["markdown"] = new JsonObject { ["content"] = Truncate(markdown, 4500) },
            ["msg_seq"] = Math.Max(1, msgSeq)
        };
        if (!string.IsNullOrEmpty(msgId)) p["msg_id"] = msgId;
        else if (!string.IsNullOrEmpty(eventId)) p["event_id"] = eventId;
        if (!string.IsNullOrEmpty(referenceId)) p["message_reference"] = new JsonObject { ["message_id"] = referenceId };
        return p;
    }

    public static JsonObject BuildMediaPayload(string fileInfo, string? msgId, string? eventId, int msgSeq,
        string? referenceId = null)
    {
        var p = new JsonObject
        {
            ["msg_type"] = 7,
            ["media"] = new JsonObject { ["file_info"] = fileInfo },
            ["msg_seq"] = Math.Max(1, msgSeq)
        };
        if (!string.IsNullOrEmpty(msgId)) p["msg_id"] = msgId;
        else if (!string.IsNullOrEmpty(eventId)) p["event_id"] = eventId;
        if (!string.IsNullOrEmpty(referenceId)) p["message_reference"] = new JsonObject { ["message_id"] = referenceId };
        return p;
    }

    public static int GuessFileType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp") return 1;
        if (ext is ".mp4") return 2;
        if (ext is ".silk" or ".mp3" or ".wav" or ".ogg" or ".flac") return 3;
        return 4;
    }

    public static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max] + "\n…（已截断）";
    }

    /// <summary>把 openid 稳定映射为正整数（数字映射模式用），SHA256 前 7 字节避免溢出。</summary>
    public static long OpenIdToNumber(string openId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(openId));
        ulong v = 0;
        for (var i = 0; i < 7; i++) v = (v << 8) | hash[i];
        return (long)(v & 0x7FFFFFFFFFFFFFFFUL);
    }

    // ── 入站字段解析（JsonElement）──
    public static bool MentionsBot(JsonElement mentions)
    {
        if (mentions.ValueKind != JsonValueKind.Array) return false;
        foreach (var m in mentions.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            if (m.TryGetProperty("is_you", out var you) && you.ValueKind == JsonValueKind.True) return true;
            if (m.TryGetProperty("scope", out var scope) &&
                string.Equals(scope.GetString(), "all", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static List<string> ParseMentions(JsonElement mentions)
    {
        var result = new List<string>();
        if (mentions.ValueKind != JsonValueKind.Array) return result;
        foreach (var m in mentions.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            var id = Str(m, "user_openid") ?? Str(m, "member_openid") ?? Str(m, "id");
            if (!string.IsNullOrEmpty(id)) result.Add(id);
        }
        return result;
    }

    public static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public static JsonElement Prop(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? v : default;

    public static bool Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>
    /// content 里的 &lt;@openid&gt; 提及标记转成可读文本。
    /// 官方 mentions[] 带 member_openid / id 与 member_nickname / username，按 id 映射成 @昵称；
    /// &lt;@all&gt; 映射成 @全体成员；找不到名字时退回 @用户，不把 openid 原文暴露给下游。
    /// </summary>
    public static string CleanContent(string? content, JsonElement mentions = default)
    {
        if (string.IsNullOrEmpty(content)) return "";
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (mentions.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in mentions.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var name = Str(m, "member_nickname") ?? Str(m, "username") ?? Str(m, "nickname");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var label = "@" + name.Trim();
                foreach (var key in new[] { "member_openid", "user_openid", "id" })
                {
                    var id = Str(m, key);
                    if (!string.IsNullOrEmpty(id)) names[id] = label;
                }
            }
        }

        var text = content;
        var start = 0;
        while (true)
        {
            var open = text.IndexOf("<@", start, StringComparison.Ordinal);
            if (open < 0) break;
            var close = text.IndexOf('>', open + 2);
            if (close < 0) break;
            var id = text.Substring(open + 2, close - open - 2);
            var label = id == "all" ? "@全体成员"
                : names.TryGetValue(id, out var n) ? n
                : "@用户";
            text = text.Remove(open, close - open + 1).Insert(open, label);
            start = open + label.Length;
        }
        return text.Trim();
    }

    /// <summary>
    /// 把出站正文里的 &lt;@id&gt; 转成官方群聊 markdown 的 @ 标签。
    /// 只接受十六进制 openid，避免正文里的任意尖括号内容被当成 @ 注入。
    /// </summary>
    public static string FormatOutboundAtTags(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder();
        var start = 0;
        while (true)
        {
            var open = text.IndexOf("<@", start, StringComparison.Ordinal);
            if (open < 0) break;
            var close = text.IndexOf('>', open + 2);
            if (close < 0) break;
            var id = text.Substring(open + 2, close - open - 2);
            if (IsHexOpenId(id))
            {
                sb.Append(text, start, open - start);
                sb.Append("<qqbot-at-user id=\"").Append(id).Append("\" />");
            }
            else
            {
                sb.Append(text, start, close + 1 - start);
            }
            start = close + 1;
        }
        sb.Append(text, start, text.Length - start);
        return sb.ToString();
    }

    private static bool IsHexOpenId(string s) =>
        s.Length is >= 16 and <= 64 && s.All(Uri.IsHexDigit);

    /// <summary>从 message_scene.ext 读取 msg_idx（当前消息引用索引）与 ref_msg_idx（被引用消息索引）。</summary>
    public static void ParseSceneExt(JsonElement d, out string? msgIdx, out string? refMsgIdx)
    {
        msgIdx = null;
        refMsgIdx = null;
        var ext = Prop(Prop(d, "message_scene"), "ext");
        if (ext.ValueKind != JsonValueKind.Array) return;
        foreach (var item in ext.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var s = item.GetString();
            if (string.IsNullOrEmpty(s)) continue;
            var eq = s.IndexOf('=');
            if (eq <= 0) continue;
            var key = s[..eq];
            var value = s[(eq + 1)..];
            if (key == "msg_idx" && string.IsNullOrEmpty(msgIdx)) msgIdx = value;
            else if (key == "ref_msg_idx" && string.IsNullOrEmpty(refMsgIdx)) refMsgIdx = value;
        }
    }

    /// <summary>从 msg_elements 中提取 message_type=103 的被引用消息原文，并做同样的 @ 清洗。</summary>
    public static string? ExtractQuotedText(JsonElement d, JsonElement mentions) =>
        FindQuote(Prop(d, "msg_elements"), mentions);

    private static string? FindQuote(JsonElement elements, JsonElement mentions)
    {
        if (elements.ValueKind != JsonValueKind.Array) return null;
        foreach (var el in elements.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (TryInt32(Prop(el, "message_type"), out var t) && t == 103)
            {
                var content = Str(el, "content");
                if (!string.IsNullOrWhiteSpace(content))
                    return Truncate(CleanContent(content, mentions), 300);
            }
            var nested = FindQuote(Prop(el, "msg_elements"), mentions);
            if (nested is not null) return nested;
        }
        return null;
    }

    /// <summary>把被引用消息原文拼在正文前，让机器人看得见用户引用了哪条消息。</summary>
    public static string ComposeInboundContent(string? content, JsonElement mentions, JsonElement d)
    {
        var text = CleanContent(content, mentions);
        var quote = ExtractQuotedText(d, mentions);
        return string.IsNullOrEmpty(quote) ? text : "[引用：" + quote + "]\n" + text;
    }

    /// <summary>
    /// 官方时间戳解析为明确的 UTC DateTimeOffset（毫秒戳按 UTC）。
    /// 全链路「存储 UTC / 展示转本地」，绝不能落成本地墙钟导致快 8 小时。
    /// </summary>
    public static DateTimeOffset ParseTimestamp(JsonElement token)
    {
        if (token.ValueKind == JsonValueKind.Number && token.TryGetInt64(out var ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        if (token.ValueKind == JsonValueKind.String)
        {
            var s = token.GetString();
            if (!string.IsNullOrWhiteSpace(s) &&
                DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dto))
                return dto;
            if (long.TryParse(s, out var sm) && sm > 0)
                return DateTimeOffset.FromUnixTimeMilliseconds(sm);
        }
        return DateTimeOffset.UtcNow;
    }
}
