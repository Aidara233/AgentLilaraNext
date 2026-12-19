using System.Globalization;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 从 AdapterSpec.Settings（不透明字符串字典）解析出来的官方 QQ 配置。
/// 凭据 AppId/AppSecret 由 operator 写在实例的 module.json 里，core 不读取也不校验。
/// </summary>
public sealed class QqOfficialConfig
{
    public string AppId { get; private init; } = "";
    public string AppSecret { get; private init; } = "";
    public long Intents { get; private init; } = 1L << 25;
    public int ShardIndex { get; private init; } = 0;
    public int ShardCount { get; private init; } = 1;
    public bool EnableC2C { get; private init; } = true;
    public bool EnableGroup { get; private init; } = true;
    public bool EnableGuild { get; private init; } = false;
    public int TokenRefreshAheadSeconds { get; private init; } = 120;
    public double HeartbeatJitter { get; private init; } = 0.1;
    public int MaxReconnectDelayMs { get; private init; } = 30000;
    public int MaxMsgSeq { get; private init; } = 5;
    /// <summary>单聊每条消息最多回复 4 次（官方 2026-11 口径）。</summary>
    public int C2CMaxMsgSeq { get; private init; } = 4;
    /// <summary>群聊每条消息最多回复 5 次；管理员可提到 50，用 maxGroupMsgSeq 覆盖。</summary>
    public int GroupMaxMsgSeq { get; private init; } = 5;
    public bool MapOpenIdToNumber { get; private init; } = false;

    public static QqOfficialConfig Parse(IReadOnlyDictionary<string, string>? settings)
    {
        var s = settings ?? new Dictionary<string, string>();
        string Get(string key, string fallback) => s.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;
        long GetLong(string key, long fallback) =>
            long.TryParse(Get(key, fallback.ToString(CultureInfo.InvariantCulture)), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var v) ? v : fallback;
        int GetInt(string key, int fallback) => (int)Math.Clamp(GetLong(key, fallback), int.MinValue, int.MaxValue);
        bool GetBool(string key, bool fallback) =>
            bool.TryParse(Get(key, fallback.ToString().ToLowerInvariant()), out var v) ? v : fallback;
        double GetDouble(string key, double fallback) =>
            double.TryParse(Get(key, fallback.ToString(CultureInfo.InvariantCulture)), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var v) ? v : fallback;

        return new QqOfficialConfig
        {
            AppId = Get("appId", ""),
            AppSecret = Get("appSecret", ""),
            Intents = GetLong("intents", 1L << 25),
            ShardIndex = GetInt("shardIndex", 0),
            ShardCount = Math.Max(1, GetInt("shardCount", 1)),
            EnableC2C = GetBool("enableC2C", true),
            EnableGroup = GetBool("enableGroup", true),
            EnableGuild = GetBool("enableGuild", false),
            TokenRefreshAheadSeconds = Math.Max(30, GetInt("tokenRefreshAheadSeconds", 120)),
            HeartbeatJitter = Math.Clamp(GetDouble("heartbeatJitter", 0.1), 0, 1),
            MaxReconnectDelayMs = Math.Max(1000, GetInt("maxReconnectDelayMs", 30000)),
            MaxMsgSeq = Math.Max(1, GetInt("maxMsgSeq", 5)),
            C2CMaxMsgSeq = Math.Max(1, GetInt("c2cMaxMsgSeq", 4)),
            GroupMaxMsgSeq = Math.Max(1, GetInt("groupMaxMsgSeq", 5)),
            MapOpenIdToNumber = GetBool("mapOpenIdToNumber", false)
        };
    }
}
