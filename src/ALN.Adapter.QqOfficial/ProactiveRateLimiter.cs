using System.Collections.Concurrent;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 主动消息本地频控：单关系 20 条/分钟 + 1000 条/天（官方单聊/群聊口径一致）。
/// 被动回复不占这个额度，所以只对显式 send_proactive 动作计数。
/// 进程内记账即可——重启后额度由平台侧兜底校验，本地只是提前拦住明显超额的调用。
/// </summary>
public sealed class ProactiveRateLimiter
{
    private const int PerMinute = 20;
    private const int PerDay = 1000;

    private sealed class Bucket
    {
        public DateTime MinuteStart = DateTime.UtcNow;
        public int MinuteCount;
        public DateTime DayStart = DateTime.UtcNow.Date;
        public int DayCount;
    }

    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    /// <summary>尝试为 target 记一次主动发送；超额返回 false 并给出原因。</summary>
    public (bool Allowed, string? Reason) TryTake(string target)
    {
        var bucket = _buckets.GetOrAdd(target, _ => new Bucket());
        lock (bucket)
        {
            var now = DateTime.UtcNow;
            if (now - bucket.MinuteStart >= TimeSpan.FromMinutes(1))
            {
                bucket.MinuteStart = now;
                bucket.MinuteCount = 0;
            }
            var today = now.Date;
            if (bucket.DayStart != today)
            {
                bucket.DayStart = today;
                bucket.DayCount = 0;
            }
            if (bucket.MinuteCount >= PerMinute)
                return (false, $"主动消息超过单关系 {PerMinute} 条/分钟 的频控");
            if (bucket.DayCount >= PerDay)
                return (false, $"主动消息超过单关系 {PerDay} 条/天 的频控");
            bucket.MinuteCount++;
            bucket.DayCount++;
            return (true, null);
        }
    }
}
