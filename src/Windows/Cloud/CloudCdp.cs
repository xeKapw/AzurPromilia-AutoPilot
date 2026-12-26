using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Apap.Windows;

// /json/list 返回的一个调试目标。WebSocketUrl 为空表示该目标没有可连接的页面会话（部分 worker/扩展目标如此）。
public sealed record CloudCdpTarget(string Id, string Type, string Title, string Url, string WebSocketUrl);

// CDP 协议级错误（响应里的 error 对象），或本客户端判定的协议异常。
public sealed class CloudCdpException : Exception
{
    public int Code { get; }
    public string? Detail { get; }

    public CloudCdpException(int code, string message, string? detail = null) : base($"CDP {code}: {message}")
    {
        Code = code;
        Detail = detail;
    }
}

// 精简 CDP 客户端：一条 WebSocket、JSON-RPC 请求/响应、事件回调，只用 BCL（ClientWebSocket + System.Text.Json + HttpClient）。
// 发送方向用信号量串行化（ClientWebSocket 不允许并发 SendAsync），接收方向单循环按 id 唤醒等待中的 TaskCompletionSource。
// Event 回调在接收循环线程上执行：不要在回调里阻塞或同步等待 SendAsync 的结果（SendAsync(...).GetAwaiter().GetResult() 会死锁），
// 需要发命令时 fire-and-forget 或丢给队列。
public sealed class CloudCdp : IDisposable, IAsyncDisposable, ICloudPage
{
    // 只访问 127.0.0.1，不走系统代理；超时由各方法自己的取消令牌控制。
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // 单条 CDP 消息上限：截图 base64 可达数 MB，留足余量，同时挡住异常页面把内存吃光。
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    private readonly ClientWebSocket _socket;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _receiveLoop;
    private int _nextId;
    private int _disposed;

    // 页面事件（Runtime.consoleAPICalled、Page.loadEventFired、Inspector.targetCrashed 等）。params 已 Clone，可带出回调使用；
    // 无参数的事件传进来的是 ValueKind=Undefined 的默认 JsonElement。
    public event Action<string, JsonElement>? Event;

    // 接收循环结束时完成（浏览器退出、连接断开或已释放）；CloseReason 为断开原因，正常关闭时为 null。
    public Task Closed => _closed.Task;
    public Exception? CloseReason { get; private set; }

    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && _socket.State == WebSocketState.Open;

    private CloudCdp(ClientWebSocket socket)
    {
        _socket = socket;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    // 读取 http://127.0.0.1:<port>/json/list，返回浏览器当前全部可调试目标。
    public static async Task<IReadOnlyList<CloudCdpTarget>> ListTargetsAsync(int port, int timeoutMs = 3000, CancellationToken cancel = default)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeoutMs);
        using var response = await Http.GetAsync(new Uri($"http://127.0.0.1:{port}/json/list"), cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: cts.Token).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("DevTools /json/list did not return an array");
        var list = new List<CloudCdpTarget>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(new CloudCdpTarget(
                Text(item, "id"), Text(item, "type"), Text(item, "title"), Text(item, "url"),
                item.TryGetProperty("webSocketDebuggerUrl", out var ws) && ws.ValueKind == JsonValueKind.String ? ws.GetString() ?? "" : ""));
        }
        return list;
    }

    // 找到 type=page 的目标；match 非空时只接受 url 含该子串（不区分大小写）的页面。只试一次，轮询由调用方负责。
    public static async Task<CloudCdpTarget> FindPageAsync(int port, string? match = null, int timeoutMs = 3000, CancellationToken cancel = default)
    {
        var targets = await ListTargetsAsync(port, timeoutMs, cancel).ConfigureAwait(false);
        var page = targets.FirstOrDefault(t => t.Type == "page" && t.WebSocketUrl.Length > 0 &&
            (string.IsNullOrEmpty(match) || t.Url.Contains(match, StringComparison.OrdinalIgnoreCase)));
        return page ?? throw new InvalidOperationException(
            $"No matching page target on port {port}: {string.Join(", ", targets.Select(t => $"{t.Type} {t.Url}"))}");
    }

    // 按端口发现页面并连接。
    public static async Task<CloudCdp> ConnectAsync(int port, string? match = null, int timeoutMs = 5000, CancellationToken cancel = default)
    {
        var page = await FindPageAsync(port, match, timeoutMs, cancel).ConfigureAwait(false);
        return await ConnectAsync(page.WebSocketUrl, timeoutMs, cancel).ConfigureAwait(false);
    }

    // 连接 ws://127.0.0.1:<port>/devtools/page/<id>。
    public static async Task<CloudCdp> ConnectAsync(string webSocketUrl, int timeoutMs = 5000, CancellationToken cancel = default)
    {
        var socket = new ClientWebSocket();
        // 关掉 WebSocket 心跳：.NET 默认每 30s 发 ping，且 .NET 9 起 ping 超时（默认 30s）未回 pong 会直接中止连接；
        // 页面渲染繁忙时回 pong 可能滞后，本地回环没必要靠它判活，断线由接收循环的 close 帧/异常发现。
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeoutMs);
        try
        {
            await socket.ConnectAsync(new Uri(webSocketUrl), cts.Token).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        return new CloudCdp(socket);
    }

    // 发一条 CDP 命令并等对应 id 的响应。协议 error 抛 CloudCdpException（带 Code/Detail），
    // 超时抛 TimeoutException，调用方取消抛 OperationCanceledException，连接断开抛 WebSocketException。
    // parameters 可以是匿名对象、Dictionary 或 JsonElement；序列化按 camelCase、忽略 null 属性。
    public async Task<JsonElement?> SendAsync(string method, object? parameters = null, int timeoutMs = 10000, CancellationToken cancel = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrEmpty(method)) throw new ArgumentException("method must not be empty", nameof(method));
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));

        int id = Interlocked.Increment(ref _nextId);
        // 单连接生命周期内不可能到 2^31 条。
        if (id <= 0) throw new InvalidOperationException("CDP request id wrapped");
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeoutMs);
            try
            {
                await SendFrameAsync(id, method, parameters, limit.Token).ConfigureAwait(false);
                return await tcs.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException($"CDP {method} timed out after {timeoutMs}ms");
            }
        }
        finally
        {
            // 超时/取消/失败后迟到的响应会被接收循环丢弃。
            _pending.TryRemove(id, out _);
        }
    }

    // Runtime.evaluate 便捷封装：returnByValue=true、awaitPromise=true，返回 result.value；页面脚本抛错转为 CloudCdpException。
    // 表达式结果不是 JSON 值（undefined、函数、DOM 节点等）时返回 null。
    public async Task<JsonElement?> EvaluateAsync(string expression, int timeoutMs = 10000, CancellationToken cancel = default)
    {
        if (string.IsNullOrEmpty(expression)) throw new ArgumentException("expression must not be empty", nameof(expression));
        var parameters = new Dictionary<string, object?>
        {
            ["expression"] = expression,
            ["returnByValue"] = true,
            ["awaitPromise"] = true,
        };
        var reply = await SendAsync("Runtime.evaluate", parameters, timeoutMs, cancel).ConfigureAwait(false);
        if (reply is not { } result) return null;
        if (result.TryGetProperty("exceptionDetails", out var exception))
        {
            string text = Text(exception, "text");
            string? description = exception.TryGetProperty("exception", out var detail) ? detail.TryGetProperty("description", out var d) ? d.GetString() : null : null;
            throw new CloudCdpException(-32000, text.Length > 0 ? text : "page script threw", description ?? exception.GetRawText());
        }
        return result.TryGetProperty("result", out var remote) && remote.TryGetProperty("value", out var value) ? value.Clone() : null;
    }

    // Page.captureScreenshot 便捷封装：jpeg + 质量 quality，返回截图 base64（未解码的 data 字段）。
    public async Task<string> CaptureScreenshotAsync(int quality = 80, int timeoutMs = 15000,
        CloudSurface? surface = null, CancellationToken cancel = default)
    {
        if (quality is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(quality));
        var parameters = new Dictionary<string, object?>
        {
            ["format"] = "jpeg",
            ["quality"] = quality,
            ["fromSurface"] = true,
        };
        if (surface is not null)
        {
            parameters["clip"] = new Dictionary<string, object?>
            {
                ["x"] = surface.X,
                ["y"] = surface.Y,
                ["width"] = surface.Width,
                ["height"] = surface.Height,
                ["scale"] = 1,
            };
            parameters["captureBeyondViewport"] = false;
        }
        var reply = await SendAsync("Page.captureScreenshot", parameters, timeoutMs, cancel).ConfigureAwait(false);
        string? data = reply is { } result && result.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return string.IsNullOrEmpty(data) ? throw new CloudCdpException(-32001, "Page.captureScreenshot returned no data") : data;
    }

    // 同步释放：直接中止连接，不等关闭握手，可在 UI 线程/急停路径调用。
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _life.Cancel();
        try { _socket.Abort(); } catch (ObjectDisposedException) { }
        try { _socket.Dispose(); } catch (ObjectDisposedException) { }
        // 接收循环会因 Abort 立刻退出并清空等待中的请求；_life/_sendLock 不在这里 Dispose，避免和仍在退出的发送方抢对象。
    }

    // 异步释放：先发 close 帧，等接收循环收尾（最多 1s），再释放底层资源。可重复调用。
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool sendLocked = false;
        try
        {
            try
            {
                sendLocked = await _sendLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { _socket.Abort(); } catch (ObjectDisposedException) { }
                await _sendLock.WaitAsync().ConfigureAwait(false);
                sendLocked = true;
            }
            if (_socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(1000);
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "dispose", close.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            if (sendLocked) _sendLock.Release();
            _life.Cancel();
            try { await _receiveLoop.WaitAsync(TimeSpan.FromMilliseconds(1000)).ConfigureAwait(false); }
            catch (TimeoutException) { try { _socket.Abort(); } catch (ObjectDisposedException) { } }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            try { _socket.Dispose(); } catch (ObjectDisposedException) { }
            if (_receiveLoop.IsCompleted)
            {
                _sendLock.Dispose();
                _life.Dispose();
            }
        }
    }

    // 写方向唯一入口：序列化 + 串行发送。
    private async Task SendFrameAsync(int id, string method, object? parameters, CancellationToken cancel)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            if (parameters is not null)
            {
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, parameters.GetType(), Json);
            }
            writer.WriteEndObject();
        }
        await _sendLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, cancel).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // 接收循环：一条 WebSocket 消息可能分多帧到达，拼完整后再解析；某次响应永久失败只影响对应 id，不中断循环。
    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        Exception? failure = null;
        try
        {
            while (!_life.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                bool closed = false;
                while (true)
                {
                    var result = await _socket.ReceiveAsync(buffer.AsMemory(), _life.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) { closed = true; break; }
                    if (message.Length + result.Count > MaxMessageBytes) throw new InvalidDataException("CDP message exceeds size limit");
                    if (result.Count > 0) message.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage) break;
                    if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("CDP received a non-text message");
                }
                if (closed)
                {
                    // 对端发起关闭（页面关闭/浏览器退出）：按协议回 close 帧，尽力而为。
                    try
                    {
                        using var close = new CancellationTokenSource(1000);
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", close.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
                    break;
                }
                if (message.Length == 0) continue;
                Dispatch(new ReadOnlyMemory<byte>(message.GetBuffer(), 0, (int)message.Length));
            }
        }
        catch (Exception ex)
        {
            // 含 Abort 引起的 OperationCanceledException/ObjectDisposedException；统一在下面登记并通知等待方。
            failure = ex;
        }
        finally
        {
            CloseReason = failure;
            foreach (var pair in _pending)
                if (_pending.TryRemove(pair.Key, out var tcs))
                    tcs.TrySetException(new WebSocketException($"CDP connection closed: {failure?.Message ?? "peer closed"}", failure));
            _closed.TrySetResult();
        }
    }

    // 分发：带 id 的走响应，带 method 的走事件，其余忽略。
    private void Dispatch(ReadOnlyMemory<byte> payload)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload); }
        // 非法 JSON 直接丢弃，不让单条坏消息打断连接。
        catch (JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("id", out var idValue) && idValue.TryGetInt32(out int id))
            {
                if (!_pending.TryRemove(id, out var tcs)) return;
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    int code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out int v) ? v : -1;
                    string text = Text(error, "message");
                    string? detail = error.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null ? data.Clone().ToString() : null;
                    tcs.TrySetException(new CloudCdpException(code, text, detail));
                }
                else
                {
                    tcs.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : null);
                }
                return;
            }
            if (root.TryGetProperty("method", out var nameValue) && nameValue.GetString() is { Length: > 0 } name)
            {
                var args = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                try { Event?.Invoke(name, args); }
                catch { /* 回调异常不能杀死接收循环 */ }
            }
        }
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
