using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

/// <summary>
/// A real Jellyfin playback client: a named user session with posted
/// capabilities and a live WebSocket, exactly like a TV or phone. The
/// tests use it to report playback and to receive the server's remote
/// control commands (including PlayLast).
/// </summary>
internal sealed class JellyfinSessionClient : IAsyncDisposable
{
    private readonly HttpApi _api;
    private readonly HttpApi _admin;
    private readonly string _deviceId;
    private readonly List<JsonNode> _messages = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _loopCts = new();
    private ClientWebSocket? _socket;
    private Task? _receiveLoop;
    private string _playSessionId = Guid.NewGuid().ToString("N");

    public JellyfinSessionClient(
        Uri baseUri, string adminKey, string userToken, string userId,
        string deviceId, string deviceName = "E2E Test Client",
        string client = "E2E Playback")
    {
        _admin = new HttpApi("jellyfin-admin", baseUri, "Authorization",
            $"MediaBrowser Token=\"{adminKey}\"");
        _api = new HttpApi("jellyfin-session", baseUri, "Authorization",
            $"MediaBrowser Token=\"{userToken}\"");
        UserId = userId;
        _deviceId = deviceId;
        DeviceName = deviceName;
        Client = client;
        SocketUri = baseUri.Scheme == "https"
            ? new Uri($"wss://{baseUri.Host}:{baseUri.Port}/socket?deviceId={Uri.EscapeDataString(deviceId)}")
            : new Uri($"ws://{baseUri.Host}:{baseUri.Port}/socket?deviceId={Uri.EscapeDataString(deviceId)}");
        Token = userToken;
    }

    public string UserId { get; }
    public string Token { get; }
    public string DeviceName { get; }
    public string Client { get; }
    public Uri SocketUri { get; }
    public string? SessionId { get; private set; }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        _socket = new ClientWebSocket();
        // The query token is refused on Jellyfin 12 (legacy auth off). The
        // normal Authorization header authenticates the handshake.
        _socket.Options.SetRequestHeader(
            "Authorization", $"MediaBrowser Token=\"{Token}\"");
        await _socket.ConnectAsync(SocketUri, ct);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_loopCts.Token));
        E2E.Log($"Jellyfin WebSocket connected ({SocketUri})");
    }

    public async Task PostCapabilitiesAsync(CancellationToken ct = default)
    {
        // Jellyfin 12 validates SupportedCommands against GeneralCommandType,
        // which has no PlayLast (that is a play command, not a client
        // capability). PlayNext and Play are the real remote commands.
        var response = await _api.PostAsync("/Sessions/Capabilities/Full", new
        {
            PlayableMediaTypes = new[] { "Audio" },
            SupportedCommands = new[] { "PlayState", "Play", "PlayNext", "SetPlaybackOrder" },
            SupportsMediaControl = true,
            SupportsPersistentIdentifier = true,
        }, ct);
        if (!response.Ok)
            throw new InvalidOperationException($"Jellyfin capabilities failed: {response}");
    }

    public async Task<JsonNode> WaitForSessionAsync(
        TimeSpan timeout, CancellationToken ct = default)
    {
        JsonNode? found = null;
        await E2E.WaitUntilAsync(async () =>
        {
            var response = await _admin.GetAsync("/Sessions", ct);
            if (!response.Ok || response.Json is not JsonArray sessions) return false;
            foreach (var session in sessions)
            {
                if (!string.Equals(
                        E2E.ReadString(session, "DeviceId"), _deviceId,
                        StringComparison.Ordinal))
                    continue;
                found = session;
                SessionId = E2E.ReadString(session, "Id");
                return true;
            }
            return false;
        }, timeout, "the Jellyfin session to appear", TimeSpan.FromMilliseconds(750), ct);
        return found!;
    }

    public async Task ReportPlayingAsync(
        string itemId, long positionTicks = 0, CancellationToken ct = default)
    {
        _playSessionId = Guid.NewGuid().ToString("N");
        var response = await _api.PostAsync("/Sessions/Playing", new
        {
            ItemId = itemId,
            MediaSourceId = itemId,
            PositionTicks = positionTicks,
            PlayMethod = "DirectPlay",
            PlaySessionId = _playSessionId,
            CanSeek = true,
            IsPaused = false,
            IsMuted = false,
            RepeatMode = "RepeatNone",
        }, ct);
        if (!response.Ok)
            throw new InvalidOperationException($"Jellyfin Playing failed: {response}");
    }

    public async Task ReportProgressAsync(
        string itemId, long positionTicks, bool isPaused = false,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/Sessions/Playing/Progress", new
        {
            ItemId = itemId,
            MediaSourceId = itemId,
            PositionTicks = positionTicks,
            PlayMethod = "DirectPlay",
            PlaySessionId = _playSessionId,
            CanSeek = true,
            IsPaused = isPaused,
            IsMuted = false,
            RepeatMode = "RepeatNone",
            EventName = "TimeUpdate",
        }, ct);
        if (!response.Ok)
            throw new InvalidOperationException($"Jellyfin Progress failed: {response}");
    }

    public async Task ReportStoppedAsync(
        string itemId, long positionTicks, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/Sessions/Playing/Stopped", new
        {
            ItemId = itemId,
            MediaSourceId = itemId,
            PositionTicks = positionTicks,
            PlaySessionId = _playSessionId,
        }, ct);
        if (!response.Ok)
            throw new InvalidOperationException($"Jellyfin Stopped failed: {response}");
    }

    public int PlayLastCount
    {
        get
        {
            lock (_gate)
                return _messages.Count(IsPlayLast);
        }
    }

    public IReadOnlyList<JsonNode> PlayLastMessages
    {
        get
        {
            lock (_gate) return _messages.Where(IsPlayLast).ToList();
        }
    }

    public IReadOnlyList<JsonNode> Messages
    {
        get
        {
            lock (_gate) return _messages.ToList();
        }
    }

    public async Task<IReadOnlyList<JsonNode>> WaitForPlayLastAsync(
        int afterCount, TimeSpan timeout, CancellationToken ct = default)
    {
        await E2E.WaitUntilAsync(
            () => Task.FromResult(PlayLastCount > afterCount),
            timeout, $"a PlayLast command over the Jellyfin WebSocket "
                     + $"(have {PlayLastCount}, waiting for more than {afterCount})",
            TimeSpan.FromMilliseconds(500), ct);
        return PlayLastMessages;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket is { State: WebSocketState.Open })
                await _socket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure, "test done",
                    CancellationToken.None);
        }
        catch
        {
            // The session is going away anyway.
        }
        _loopCts.Cancel();
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }
        _socket?.Dispose();
        _loopCts.Dispose();
        _api.Dispose();
        _admin.Dispose();
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var builder = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && _socket is { State: WebSocketState.Open })
            {
                builder.Clear();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                while (!result.EndOfMessage);

                JsonNode? message;
                try { message = JsonNode.Parse(builder.ToString()); }
                catch (System.Text.Json.JsonException) { continue; }
                if (message is null) continue;

                lock (_gate)
                {
                    _messages.Add(message);
                    if (_messages.Count > 2000) _messages.RemoveRange(0, 1000);
                }
                var type = E2E.ReadString(message, "MessageType");
                if (type is "Play")
                    E2E.Log($"WS Play: {message["Data"]?.ToJsonString()}");
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (WebSocketException exception)
        {
            E2E.Log($"Jellyfin WebSocket closed: {exception.Message}");
        }
    }

    private static bool IsPlayLast(JsonNode message) =>
        string.Equals(E2E.ReadString(message, "MessageType"), "Play", StringComparison.Ordinal)
        && string.Equals(
            E2E.ReadString(message["Data"], "PlayCommand"), "PlayLast",
            StringComparison.OrdinalIgnoreCase);
}
