using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ALN.Contracts;

namespace ALN.Adapter.QqOfficial;

/// <summary>
/// 官方 QQ 机器人的连接层：AppID/Secret 换 token、GET /gateway、WSS 长连接、
/// Op10 Hello → Op2 Identify / Op6 Resume → 心跳 → Dispatch；断线保 session 走 Resume。
/// 与 OneBotConnection 的区别：这里有 token 生命周期、session 恢复、且没有 echo 请求-应答
/// （出站走 REST，不走这条 socket）。它只负责把 op0 dispatch 原样交给上层。
/// </summary>
internal sealed class QqOfficialConnection(QqOfficialConfig config, IModuleLogger log)
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)
    ];
    private const int MaxRecvBuffer = 1024 * 1024;

    private readonly HttpClient _http = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private ClientWebSocket? _socket;

    private string? _accessToken;
    private DateTime _tokenExpiresAt = DateTime.MinValue;
    private string? _sessionId;
    private long _lastSeq;
    private bool _identified;

    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public string? LastError { get; private set; }
    public string? BotUserId { get; private set; }

    /// <summary>让上层在计算 msg_seq 时读当前序号。</summary>
    public long LastSeq => _lastSeq;

    /// <summary>凭证变更（如重新 Identify）后清空会话状态。</summary>
    public void ResetSession()
    {
        _sessionId = null;
        _identified = false;
        _lastSeq = 0;
    }

    // ── 主循环 ──
    public async Task RunAsync(Func<JsonElement, Task> onDispatch, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
                var gateway = await GetGatewayAsync(cancellationToken).ConfigureAwait(false);
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri(gateway), cancellationToken).ConfigureAwait(false);
                _socket = socket;
                LastError = null;

                // Op10 Hello
                var hello = await ReceiveFrameAsync(socket, cancellationToken).ConfigureAwait(false);
                if (hello is null || Op(hello.Value) != QqOfficialProtocol.OpHello)
                    throw new InvalidOperationException($"期望 Op10 Hello，实际 op={SeqOf(hello, "op")}");
                var helloD = QqOfficialProtocol.Prop(hello.Value, "d");
                var interval = helloD.ValueKind == JsonValueKind.Object &&
                               helloD.TryGetProperty("heartbeat_interval", out var hi) && QqOfficialProtocol.TryInt32(hi, out var hv)
                    ? hv : 45000;

                await EnsureTokenAsync(cancellationToken).ConfigureAwait(false);
                if (_identified && !string.IsNullOrEmpty(_sessionId))
                    await SendFrameAsync(socket, QqOfficialProtocol.Resume(_accessToken!, _sessionId, _lastSeq), cancellationToken);
                else
                    await SendFrameAsync(socket, QqOfficialProtocol.Identify(
                        _accessToken!, config.Intents, config.ShardIndex, config.ShardCount), cancellationToken);

                attempt = 0;
                log.Info("官方QQ机器人已连接", new Dictionary<string, string> { ["gateway"] = gateway });

                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var heartbeat = RunHeartbeatAsync(socket, interval, heartbeatCts.Token);
                try
                {
                    await ReceiveLoopAsync(socket, onDispatch, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    heartbeatCts.Cancel();
                    try { await heartbeat.ConfigureAwait(false); } catch { /* 已取消 */ }
                }
                log.Warn("官方QQ机器人连接已关闭，准备重连", null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                log.Warn("官方QQ机器人连接失败", new Dictionary<string, string> { ["error"] = ex.ToString() });
            }
            finally
            {
                _socket = null;
            }

            if (cancellationToken.IsCancellationRequested) break;
            var delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
            var cap = (int)delay.TotalMilliseconds;
            if (cap > config.MaxReconnectDelayMs) delay = TimeSpan.FromMilliseconds(config.MaxReconnectDelayMs);
            attempt++;
            try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, Func<JsonElement, Task> onDispatch, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var payload = await ReceiveFrameAsync(socket, ct).ConfigureAwait(false);
            if (payload is null) break;
            var op = Op(payload.Value);
            switch (op)
            {
                case QqOfficialProtocol.OpHeartbeatAck:
                    break;
                case QqOfficialProtocol.OpReconnect:
                case QqOfficialProtocol.OpInvalidSession:
                    if (op == QqOfficialProtocol.OpInvalidSession) ResetSession();
                    return; // 交给外层重连
                case QqOfficialProtocol.OpHello:
                    break; // 重连时重复 Hello，忽略
                case QqOfficialProtocol.OpDispatch:
                    if (payload.Value.TryGetProperty("s", out var sEl) && sEl.ValueKind == JsonValueKind.Number &&
                        sEl.TryGetInt64(out var s))
                        _lastSeq = Math.Max(_lastSeq, s);
                    var t = QqOfficialProtocol.Str(payload.Value, "t") ?? "";
                    if (t == QqOfficialProtocol.EvtReady)
                    {
                        var d = QqOfficialProtocol.Prop(payload.Value, "d");
                        _sessionId = QqOfficialProtocol.Str(d, "session_id");
                        BotUserId = QqOfficialProtocol.Str(QqOfficialProtocol.Prop(d, "user"), "id");
                        _identified = true;
                        log.Info("官方QQ机器人鉴权成功", new Dictionary<string, string>
                        {
                            ["botId"] = BotUserId ?? "", ["session"] = _sessionId ?? ""
                        });
                    }
                    else if (t == QqOfficialProtocol.EvtResumed)
                    {
                        _identified = true;
                        log.Info("官方QQ机器人会话已恢复", new Dictionary<string, string> { ["seq"] = _lastSeq.ToString() });
                    }
                    // op0 dispatch 原样上交，上层按事件类型处理
                    await onDispatch(payload.Value).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task RunHeartbeatAsync(ClientWebSocket socket, int intervalMs, CancellationToken ct)
    {
        var jitter = Math.Clamp(config.HeartbeatJitter, 0, 1);
        var rand = new Random();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var jittered = (int)(intervalMs * (1 - jitter * rand.NextDouble()));
                await Task.Delay(Math.Max(1000, jittered), ct).ConfigureAwait(false);
                var seq = _lastSeq > 0 ? _lastSeq : (long?)null;
                await SendFrameAsync(socket, QqOfficialProtocol.Heartbeat(seq), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.Warn("官方QQ机器人心跳异常", new Dictionary<string, string> { ["error"] = ex.Message });
        }
    }

    // ── Token ──
    private async Task EnsureTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiresAt) return;
        var body = new JsonObject { ["appId"] = config.AppId, ["clientSecret"] = config.AppSecret };
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(QqOfficialProtocol.ApiBase + QqOfficialProtocol.TokenPath, content, ct)
            .ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"获取 access_token 失败 HTTP {(int)resp.StatusCode}: {Truncate(text)}");
        using var json = JsonDocument.Parse(text);
        var token = QqOfficialProtocol.Str(json.RootElement, "access_token");
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException("获取 access_token 响应缺少 access_token");
        // 官方 token 接口的 expires_in 可能是数字，也可能是字符串（不同环境返回不一致），
        // 用共享的安全解析器，两种形态都兼容，绝不因类型不符抛异常。
        var expiresIn = json.RootElement.TryGetProperty("expires_in", out var e) && QqOfficialProtocol.TryInt32(e, out var ei)
            ? ei : 7200;
        _accessToken = token;
        _tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(30, expiresIn - config.TokenRefreshAheadSeconds));
        log.Info("官方QQ机器人 token 已刷新", new Dictionary<string, string> { ["expiresIn"] = expiresIn.ToString() });
    }

    private async Task<string> GetGatewayAsync(CancellationToken ct)
    {
        await EnsureTokenAsync(ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, QqOfficialProtocol.ApiBase + QqOfficialProtocol.GatewayPath);
        req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + _accessToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"获取网关失败 HTTP {(int)resp.StatusCode}: {Truncate(text)}");
        using var json = JsonDocument.Parse(text);
        var url = QqOfficialProtocol.Str(json.RootElement, "url");
        return string.IsNullOrEmpty(url) ? QqOfficialProtocol.DefaultGateway : url;
    }

    /// <summary>供上层 REST 调用复用同一个 token 与 HttpClient（含提前刷新）。</summary>
    public async Task<string> TokenAsync(CancellationToken ct)
    {
        await EnsureTokenAsync(ct).ConfigureAwait(false);
        return _accessToken!;
    }

    public async Task<HttpResponseMessage> SendRestAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.TryAddWithoutValidation("Authorization", "QQBot " + await TokenAsync(ct).ConfigureAwait(false));
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    // ── WebSocket 帧 ──
    private static async Task<JsonElement?> ReceiveFrameAsync(ClientWebSocket socket, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return null;
        var buffer = new byte[MaxRecvBuffer];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SendFrameAsync(ClientWebSocket socket, JsonObject payload, CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static int Op(JsonElement el) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty("op", out var v) && QqOfficialProtocol.TryInt32(v, out var n) ? n : -1;

    private static string? SeqOf(JsonElement? el, string name) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(name, out var v)
            ? v.ToString() : null;

    private static string Truncate(string? text, int max = 300) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
