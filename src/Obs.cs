using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VRCStream;

/// Minimal client for OBS's built-in remote control (obs-websocket 5, OBS 28+): just enough to point
/// OBS's stream at our server. OBS has no remote command for encoder settings, so those stay manual.
public static class Obs
{
    const string Url = "ws://127.0.0.1:4455";   // OBS's default WebSocket port
    const int AuthenticationFailed = 4009;

    /// null = done; otherwise a message telling the user what to do.
    public static async Task<string?> SetStreamAsync(string password, string server, string key)
    {
        using var ws = new ClientWebSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await ws.ConnectAsync(new Uri(Url), cts.Token); }
        catch { return "Can't reach OBS. Open OBS, then Tools → WebSocket Server Settings → tick 'Enable WebSocket server'."; }

        try
        {
            var hello = await ReceiveAsync(ws, 0, cts.Token);
            var identify = new Dictionary<string, object> { ["rpcVersion"] = 1, ["eventSubscriptions"] = 0 };
            if (hello.TryGetProperty("authentication", out var auth))
            {
                if (password == "")
                    return "OBS wants its WebSocket password. In OBS: Tools → WebSocket Server Settings → Show Connect Info, " +
                           "copy the password into the box above, then click Set up OBS again.";
                identify["authentication"] = Auth(password, auth.GetProperty("salt").GetString()!, auth.GetProperty("challenge").GetString()!);
            }
            await SendAsync(ws, 1, identify, cts.Token);
            await ReceiveAsync(ws, 2, cts.Token);   // Identified (a wrong password closes the socket instead)

            await SendAsync(ws, 6, new
            {
                requestType = "SetStreamServiceSettings",
                requestId = "vrcstream",
                requestData = new
                {
                    streamServiceType = "rtmp_custom",
                    streamServiceSettings = new { server, key, use_auth = false },
                },
            }, cts.Token);
            var status = (await ReceiveAsync(ws, 7, cts.Token)).GetProperty("requestStatus");
            if (status.GetProperty("result").GetBoolean()) return null;
            var why = status.TryGetProperty("comment", out var c) ? c.GetString() : $"code {status.GetProperty("code")}";
            return $"OBS refused: {why}. If OBS is streaming, stop it first, then try again.";
        }
        catch (WebSocketException) when (ws.CloseStatus == (WebSocketCloseStatus)AuthenticationFailed)
        {
            return "Wrong OBS WebSocket password. Copy it again from Tools → WebSocket Server Settings → Show Connect Info.";
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            return $"OBS stopped answering ({ex.Message}). Check OBS is open, then try again.";
        }
    }

    /// obs-websocket login: base64(sha256(base64(sha256(password + salt)) + challenge)).
    public static string Auth(string password, string salt, string challenge)
    {
        var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    static Task SendAsync(ClientWebSocket ws, int op, object d, CancellationToken ct) =>
        ws.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(new { op, d })), WebSocketMessageType.Text, true, ct);

    /// Next message with this op code; returns its "d" object.
    static async Task<JsonElement> ReceiveAsync(ClientWebSocket ws, int op, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException($"OBS closed the connection: {ws.CloseStatusDescription}");
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            using var doc = JsonDocument.Parse(message.ToArray());
            if (doc.RootElement.GetProperty("op").GetInt32() == op) return doc.RootElement.GetProperty("d").Clone();
        }
    }
}
