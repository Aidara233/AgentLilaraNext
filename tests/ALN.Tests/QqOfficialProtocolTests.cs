using System.Text.Json;
using ALN.Adapter.QqOfficial;

namespace ALN.Tests;

/// <summary>
/// 官方 QQ 适配器的纯函数规则，不碰 socket：URL 构造、时间戳 UTC 归一化、
/// @ 判定、正文清洗、SSRF 闸、payload 形状、配置默认值。
/// 这些决定「回给谁、内容对不对、会不会被诱导打到外部地址」，值得在连真实账号前钉死。
/// </summary>
public sealed class QqOfficialProtocolTests
{
    [Fact]
    public void Message_urls_use_the_official_api_base_and_escape_ids()
    {
        Assert.Equal("https://api.bot.qq.com/v2/groups/abc%2Fdef/messages",
            QqOfficialProtocol.GroupMessageUrl("abc/def"));
        Assert.Equal("https://api.bot.qq.com/v2/users/user-1/messages",
            QqOfficialProtocol.C2CMessageUrl("user-1"));
        Assert.Equal("https://api.bot.qq.com/v2/groups/g1/files",
            QqOfficialProtocol.GroupFileUploadUrl("g1"));
    }

    [Fact]
    public void Api_path_guard_rejects_absolute_and_protocol_relative_paths()
    {
        Assert.True(QqOfficialProtocol.TryApiPath("/v2/groups/x/info", out var ok));
        Assert.Equal("https://api.bot.qq.com/v2/groups/x/info", ok);

        Assert.False(QqOfficialProtocol.TryApiPath("https://evil.example/com", out _));
        Assert.False(QqOfficialProtocol.TryApiPath("//evil.example/com", out _));
        Assert.False(QqOfficialProtocol.TryApiPath("/v2\\..\\evil", out _));
    }

    [Fact]
    public void Unix_millisecond_timestamp_is_parsed_as_utc_not_local_wall_clock()
    {
        // 2024-01-01T00:00:00Z 的毫秒戳。无论宿主机时区如何，结果必须是 UTC 零点。
        var dto = QqOfficialProtocol.ParseTimestamp(JsonDocument.Parse("1704067200000").RootElement);
        Assert.Equal(TimeSpan.Zero, dto.Offset);
        Assert.Equal(2024, dto.UtcDateTime.Year);
        Assert.Equal(1, dto.UtcDateTime.Month);
        Assert.Equal(1, dto.UtcDateTime.Day);
        Assert.Equal(0, dto.UtcDateTime.Hour);
    }

    [Fact]
    public void Rfc3339_timestamp_is_also_normalized_to_utc()
    {
        var dto = QqOfficialProtocol.ParseTimestamp(JsonDocument.Parse("\"2024-01-01T08:00:00+08:00\"").RootElement);
        Assert.Equal(TimeSpan.Zero, dto.Offset);
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), dto);
    }

    [Fact]
    public void Mentions_bot_detects_is_you_and_scope_all()
    {
        Assert.True(QqOfficialProtocol.MentionsBot(JsonDocument.Parse("[{\"is_you\":true}]").RootElement));
        Assert.True(QqOfficialProtocol.MentionsBot(JsonDocument.Parse("[{\"scope\":\"all\"}]").RootElement));
        Assert.False(QqOfficialProtocol.MentionsBot(JsonDocument.Parse("[{\"user_openid\":\"x\"}]").RootElement));
        Assert.False(QqOfficialProtocol.MentionsBot(JsonDocument.Parse("null").RootElement));
    }

    [Fact]
    public void Clean_content_replaces_openid_mention_markers()
    {
        Assert.Equal("你好 @用户 在吗", QqOfficialProtocol.CleanContent("你好 <@123abc> 在吗"));
        Assert.Equal("纯文本", QqOfficialProtocol.CleanContent("纯文本"));
    }

    [Fact]
    public void Clean_content_maps_mentions_to_nicknames()
    {
        var mentions = JsonDocument.Parse("""
            [
              {"member_openid":"AAA","id":"U1","member_nickname":"烟雨任平生","is_you":false},
              {"member_openid":"BBB","id":"U2","username":"sectlying","is_you":true}
            ]
            """).RootElement;
        Assert.Equal("你好 @烟雨任平生 @sectlying 在吗",
            QqOfficialProtocol.CleanContent("你好 <@AAA> <@BBB> 在吗", mentions));
        Assert.Equal("@全体成员 集合",
            QqOfficialProtocol.CleanContent("<@all> 集合", mentions));
        Assert.Equal("你好 @烟雨任平生 @用户 在吗",
            QqOfficialProtocol.CleanContent("你好 <@aaa> <@UNKNOWN> 在吗", mentions));
    }

    [Fact]
    public void Format_outbound_at_tags_uses_official_markdown_syntax()
    {
        Assert.Equal("你好 <qqbot-at-user id=\"44A4C9258413A911FC17BB55A4595128\" /> 在吗",
            QqOfficialProtocol.FormatOutboundAtTags("你好 <@44A4C9258413A911FC17BB55A4595128> 在吗"));
        // 非十六进制 id 不转换，避免正文里的尖括号被当成 @ 注入
        Assert.Equal("不要 <@all> 或 <@script>",
            QqOfficialProtocol.FormatOutboundAtTags("不要 <@all> 或 <@script>"));
    }

    [Fact]
    public void Payloads_carry_message_reference_when_replying_to_a_quoted_message()
    {
        var text = QqOfficialProtocol.BuildTextPayload("收到", "msg-1", null, 2, "REFIDX_abc");
        Assert.Equal("REFIDX_abc", text["message_reference"]!["message_id"]!.GetValue<string>());
        Assert.Equal(0, text["msg_type"]!.GetValue<int>());

        var md = QqOfficialProtocol.BuildMarkdownPayload("<qqbot-at-user id=\"44A4C9258413A911FC17BB55A4595128\" />",
            "msg-1", null, 2, "REFIDX_abc");
        Assert.Equal(2, md["msg_type"]!.GetValue<int>());
        Assert.Contains("qqbot-at-user", md["markdown"]!["content"]!.GetValue<string>());
        Assert.Null(md["content"]); // 传了 markdown 后 content 必须为空
        Assert.Equal("REFIDX_abc", md["message_reference"]!["message_id"]!.GetValue<string>());

        Assert.Null(QqOfficialProtocol.BuildTextPayload("收到", null, null, 1)["message_reference"]);
    }

    [Fact]
    public void Scene_ext_and_quoted_message_are_parsed_into_inbound_text()
    {
        var d = JsonDocument.Parse("""
            {
              "message_scene": {"source": "default", "ext": ["msg_idx=REFIDX_cur==", "ref_msg_idx=REFIDX_old=="]},
              "msg_elements": [{"message_type": 103, "content": "原文 <@AAA> 你好"}],
              "mentions": [{"member_openid": "AAA", "member_nickname": "烟雨任平生"}]
            }
            """).RootElement;
        QqOfficialProtocol.ParseSceneExt(d, out var msgIdx, out var refIdx);
        Assert.Equal("REFIDX_cur==", msgIdx);
        Assert.Equal("REFIDX_old==", refIdx);

        var text = QqOfficialProtocol.ComposeInboundContent("我同意 <@AAA>",
            QqOfficialProtocol.Prop(d, "mentions"), d);
        Assert.Equal("[引用：原文 @烟雨任平生 你好]\n我同意 @烟雨任平生", text);
    }

    [Fact]
    public void Text_payload_carries_msg_id_seq_and_msg_type_zero()
    {
        var p = QqOfficialProtocol.BuildTextPayload("你好", "msg-1", "evt-1", 3);
        Assert.Equal(0, p["msg_type"]!.GetValue<int>());
        Assert.Equal("你好", p["content"]!.GetValue<string>());
        Assert.Equal(3, p["msg_seq"]!.GetValue<int>());
        Assert.Equal("msg-1", p["msg_id"]!.GetValue<string>());
        Assert.Null(p["event_id"]); // 有 msg_id 时不写 event_id
    }

    [Fact]
    public void Media_payload_uses_msg_type_seven_and_file_info()
    {
        var p = QqOfficialProtocol.BuildMediaPayload("file-info-xyz", null, "evt-2", 1);
        Assert.Equal(7, p["msg_type"]!.GetValue<int>());
        Assert.Equal("file-info-xyz", p["media"]!["file_info"]!.GetValue<string>());
        Assert.Equal("evt-2", p["event_id"]!.GetValue<string>());
    }

    [Fact]
    public void File_type_is_guessed_from_extension()
    {
        Assert.Equal(1, QqOfficialProtocol.GuessFileType("pic.png"));
        Assert.Equal(2, QqOfficialProtocol.GuessFileType("v.mp4"));
        Assert.Equal(3, QqOfficialProtocol.GuessFileType("v.mp3"));
        Assert.Equal(4, QqOfficialProtocol.GuessFileType("doc.pdf"));
    }

    [Fact]
    public void Config_parses_settings_with_safe_defaults()
    {
        var cfg = QqOfficialConfig.Parse(new Dictionary<string, string>
        {
            ["appId"] = " 1234567890 ",
            ["appSecret"] = "test-secret",
            ["intents"] = "33554432",
            ["enableGroup"] = "true",
            ["enableGuild"] = "false",
            ["maxMsgSeq"] = "7"
        });
        Assert.Equal("1234567890", cfg.AppId);
        Assert.Equal(33554432L, cfg.Intents);
        Assert.True(cfg.EnableGroup);
        Assert.False(cfg.EnableGuild);
        Assert.Equal(7, cfg.MaxMsgSeq);
        Assert.True(cfg.EnableC2C); // 默认
    }

    [Fact]
    public void Config_refuses_invalid_numbers_instead_of_crashing()
    {
        var cfg = QqOfficialConfig.Parse(new Dictionary<string, string> { ["maxMsgSeq"] = "nope" });
        Assert.Equal(5, cfg.MaxMsgSeq);
    }

    [Fact]
    public void C2c_and_group_reply_limits_are_separate_and_configurable()
    {
        var cfg = QqOfficialConfig.Parse(new Dictionary<string, string>());
        Assert.Equal(4, cfg.C2CMaxMsgSeq); // 单聊官方上限是 4，不是 5
        Assert.Equal(5, cfg.GroupMaxMsgSeq);

        var admin = QqOfficialConfig.Parse(new Dictionary<string, string> { ["groupMaxMsgSeq"] = "50" });
        Assert.Equal(50, admin.GroupMaxMsgSeq); // 管理员可提到 50
    }

    [Fact]
    public void Error_codes_are_classified_without_treating_audit_as_failure()
    {
        Assert.Equal(QqOfficialProtocol.ApiOutcome.Ok, QqOfficialProtocol.Classify(null));
        Assert.Equal(QqOfficialProtocol.ApiOutcome.Ok, QqOfficialProtocol.Classify(0));
        Assert.Equal(QqOfficialProtocol.ApiOutcome.PendingAudit,
            QqOfficialProtocol.Classify(QqOfficialProtocol.CodeProactiveAuditPending));
        Assert.Equal(QqOfficialProtocol.ApiOutcome.PassiveRejected,
            QqOfficialProtocol.Classify(QqOfficialProtocol.CodePassiveReplyRejected));
        Assert.Equal(QqOfficialProtocol.ApiOutcome.Duplicate,
            QqOfficialProtocol.Classify(QqOfficialProtocol.CodeDedup));
        Assert.Equal(QqOfficialProtocol.ApiOutcome.Failed, QqOfficialProtocol.Classify(99999));
    }

    [Fact]
    public void Read_code_accepts_both_err_code_and_code_shapes()
    {
        Assert.Equal(304023, QqOfficialProtocol.ReadCode(
            JsonDocument.Parse("{\"err_code\":304023}").RootElement));
        Assert.Equal(40034128, QqOfficialProtocol.ReadCode(
            JsonDocument.Parse("{\"code\":40034128}").RootElement));
        Assert.Null(QqOfficialProtocol.ReadCode(JsonDocument.Parse("{}").RootElement));
    }

    [Fact]
    public void TryInt32_accepts_number_and_numeric_string_without_throwing()
    {
        // 回归：官方 token 接口的 expires_in 曾返回字符串 "7200"，
        // 直接 TryGetInt32 会抛 InvalidOperationException。
        Assert.True(QqOfficialProtocol.TryInt32(
            JsonDocument.Parse("7200").RootElement, out var fromNumber));
        Assert.Equal(7200, fromNumber);

        Assert.True(QqOfficialProtocol.TryInt32(
            JsonDocument.Parse("\"7200\"").RootElement, out var fromString));
        Assert.Equal(7200, fromString);

        // 非数字类型绝不抛异常，只返回 false
        Assert.False(QqOfficialProtocol.TryInt32(
            JsonDocument.Parse("\"not-a-number\"").RootElement, out _));
        Assert.False(QqOfficialProtocol.TryInt32(
            JsonDocument.Parse("true").RootElement, out _));
    }

    [Fact]
    public void TryInt64_accepts_number_and_numeric_string()
    {
        Assert.True(QqOfficialProtocol.TryInt64(
            JsonDocument.Parse("\"123456789012\"").RootElement, out var s));
        Assert.Equal(123456789012L, s);
    }

    [Fact]
    public void Read_code_tolerates_string_error_codes()
    {
        // 官方个别接口把 err_code 作为字符串返回，不能因此抛异常或漏判。
        Assert.Equal(304023, QqOfficialProtocol.ReadCode(
            JsonDocument.Parse("{\"err_code\":\"304023\"}").RootElement));
        Assert.Equal(40034128, QqOfficialProtocol.ReadCode(
            JsonDocument.Parse("{\"code\":\"40034128\"}").RootElement));
    }

    [Fact]
    public void Proactive_rate_limiter_blocks_after_twenty_per_minute()
    {
        var limiter = new ProactiveRateLimiter();
        for (var i = 0; i < 20; i++)
            Assert.True(limiter.TryTake("c2c:user-1").Allowed);
        var blocked = limiter.TryTake("c2c:user-1");
        Assert.False(blocked.Allowed);
        Assert.Contains("分钟", blocked.Reason ?? "");
        // 不同目标互不干扰
        Assert.True(limiter.TryTake("group:g1").Allowed);
    }
}
