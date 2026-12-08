using System.Net.WebSockets;
using System.Text.Json;
using Apap.Patrol;
using Microsoft.Extensions.Options;

namespace Apap.Server;

internal static class PatrolStateStream
{
    public static async Task SendAsync(HttpContext context, PatrolRuntime runtime)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Results.BadRequest(new { ok = false, error = "expected WebSocket upgrade" }).ExecuteAsync(context);
            return;
        }

        var options = context.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>();
        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var subscription = runtime.Subscribe();
        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        using var sendCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var receive = socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), receiveCancellation.Token);
        var send = SendStates(socket, subscription, options.Value.SerializerOptions, sendCancellation.Token);

        await Task.WhenAny(send, receive);
        await sendCancellation.CancelAsync();
        try
        {
            await IgnoreDisconnect(send, sendCancellation.Token);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await IgnoreDisconnect(socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", context.RequestAborted),
                    context.RequestAborted);
        }
        finally
        {
            await receiveCancellation.CancelAsync();
            await IgnoreDisconnect(receive, receiveCancellation.Token);
        }
    }

    private static async Task SendStates(WebSocket socket, PatrolSubscription subscription,
        JsonSerializerOptions options, CancellationToken cancellation)
    {
        await foreach (var state in subscription.States.ReadAllAsync(cancellation))
        {
            var message = JsonSerializer.SerializeToUtf8Bytes(new { type = "state", data = PatrolApiSnapshot.From(state) }, options);
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, cancellation);
        }
    }

    private static async Task IgnoreDisconnect(Task operation, CancellationToken cancellation)
    {
        try
        {
            await operation;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The connection is closing, so pending I/O can be cancelled.
        }
        catch (WebSocketException)
        {
            // The client can disconnect without a closing frame.
        }
    }
}
