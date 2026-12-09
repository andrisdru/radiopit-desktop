using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RadioPit.Core.Remote;

namespace RadioPit.Core.Sync;

public enum SocketStatus { Disconnected, Connecting, Connected, AuthFailed }

public sealed record DeviceRegistration(string DeviceId, string Name, string Kind, bool CanPlay);

/// <summary>
/// The one WebSocket (docs ch. 3 live sync + ch. 4 remote control): AUTH, library updates,
/// DEVICE_HELLO / PING / DEVICES / DEVICE_STATE / COMMAND, reconnect with backoff + jitter.
/// Events are raised on a background thread.
/// </summary>
public sealed class RadioPitSocket : IAsyncDisposable
{
    static readonly HashSet<string> LibraryTypes =
    [
        "STATION_ADDED", "STATION_UPDATED", "STATION_DELETED", "STATIONS_REORDERED",
        "PLAYLIST_ADDED", "PLAYLIST_UPDATED", "PLAYLIST_DELETED", "PLAYLISTS_REORDERED",
    ];

    readonly Uri _uri;
    readonly Func<(string ApiKey, string UserId)?> _credentials;
    readonly SemaphoreSlim _sendLock = new(1, 1);
    CancellationTokenSource? _cts;
    Task? _loop;
    ClientWebSocket? _ws;
    volatile bool _authOk;
    volatile int _protocol;
    DeviceRegistration? _registration;
    DeviceState? _lastState;
    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(25);
    public Func<int, TimeSpan> Backoff { get; set; } = DefaultBackoff;

    public RadioPitSocket(Func<(string ApiKey, string UserId)?> credentials, Uri? uri = null)
    {
        _credentials = credentials;
        _uri = uri ?? ClientInfo.WebSocketUri;
    }

    public SocketStatus Status { get; private set; }
    public int Protocol => _protocol;
    public bool RemoteAvailable => _authOk && _protocol >= 1;

    public event Action<SocketStatus>? StatusChanged;
    /// <summary>A library message (type, payload). Raised after AUTH_OK.</summary>
    public event Action<string, JsonElement>? LibraryChanged;
    /// <summary>Fires after each successful (re)authentication — re-fetch the library.</summary>
    public event Action<bool /*isReconnect*/>? Authenticated;
    public event Action<IReadOnlyList<DeviceInfo>>? DevicesChanged;
    public event Action<DeviceState>? RemoteStateChanged;
    public event Action<RemoteCommand>? CommandReceived;
    public event Action<string>? ServerError;
    public event Action<string, string>? Trace; // direction, type (never payloads: may contain the key)

    public static TimeSpan DefaultBackoff(int attempt)
    {
        var baseSec = Math.Min(60, Math.Pow(2, Math.Min(attempt, 6))); // 1,2,4..60
        var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
        return TimeSpan.FromSeconds(baseSec * jitter);
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { if (_ws is { State: WebSocketState.Open }) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { }
        try { if (_loop is not null) await _loop.ConfigureAwait(false); } catch { }
        _loop = null; _cts = null;
        SetStatus(SocketStatus.Disconnected);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>Register (or re-register) as a device. Null = not a device at all.</summary>
    public async Task SetRegistrationAsync(DeviceRegistration? reg)
    {
        _registration = reg;
        if (reg is not null && RemoteAvailable) await SendHelloAsync().ConfigureAwait(false);
    }

    /// <summary>Report our player state. Remembered and re-sent after every hello.</summary>
    public Task SendStateAsync(DeviceState state)
    {
        _lastState = state.Sanitized();
        if (!RemoteAvailable || _registration is not { CanPlay: true }) return Task.CompletedTask;
        return SendAsync(new JsonObject { ["type"] = "DEVICE_STATE", ["payload"] = JsonSerializer.SerializeToNode(_lastState, Json.Options) });
    }

    public Task SendCommandAsync(string to, string action, object? parameters = null) =>
        SendAsync(new JsonObject
        {
            ["type"] = "COMMAND",
            ["payload"] = new JsonObject
            {
                ["to"] = to,
                ["action"] = action,
                ["params"] = JsonSerializer.SerializeToNode(parameters ?? new { }, Json.Options),
            },
        });

    // ---------------------------------------------------------------

    async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        var everConnected = false;
        while (!ct.IsCancellationRequested)
        {
            var creds = _credentials();
            if (creds is null) { await Delay(TimeSpan.FromSeconds(2), ct); continue; }

            SetStatus(SocketStatus.Connecting);
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("User-Agent", ClientInfo.UserAgent);
            // WebSocket-level keep-alive in addition to PING (docs ch. 3 "Keep it alive").
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            _ws = ws;
            _authOk = false; _protocol = 0;
            var authFailed = false;
            try
            {
                await ws.ConnectAsync(_uri, ct).ConfigureAwait(false);
                await SendAsync(new JsonObject { ["type"] = "AUTH", ["apiKey"] = creds.Value.ApiKey, ["userId"] = creds.Value.UserId }).ConfigureAwait(false);
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pinger = PingLoopAsync(pingCts.Token);
                try
                {
                    await ReceiveLoopAsync(ws, everConnected, ct, () => { attempt = 0; everConnected = true; }, () => authFailed = true).ConfigureAwait(false);
                }
                finally { pingCts.Cancel(); try { await pinger.ConfigureAwait(false); } catch { } }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Trace?.Invoke("!", ex.GetType().Name); }
            finally { _authOk = false; _ws = null; }

            if (ct.IsCancellationRequested) break;
            if (authFailed)
            {
                SetStatus(SocketStatus.AuthFailed);
                await Delay(TimeSpan.FromMinutes(1), ct); // key problem — don't hammer
                continue;
            }
            SetStatus(SocketStatus.Disconnected);
            await Delay(Backoff(attempt++), ct);
        }
    }

    static async Task Delay(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    async Task PingLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PingInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            if (RemoteAvailable && _registration is not null)
                await SendAsync(new JsonObject { ["type"] = "PING" }).ConfigureAwait(false);
    }

    async Task ReceiveLoopAsync(ClientWebSocket ws, bool isReconnect, CancellationToken ct, Action onAuth, Action onAuthFailed)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var message = new ArrayBufferWriter<byte>();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.ResetWrittenCount();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer.AsSpan(0, r.Count));
                    if (message.WrittenCount > 1024 * 1024) throw new InvalidDataException("frame too large");
                } while (!r.EndOfMessage);
                if (r.MessageType != WebSocketMessageType.Text) continue;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(message.WrittenMemory); }
                catch (JsonException) { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String) continue;
                    var type = t.GetString()!;
                    var payload = root.TryGetProperty("payload", out var pl) ? pl.Clone() : default;
                    Trace?.Invoke("<", type);
                    try { await HandleAsync(type, root, payload, isReconnect, onAuth, onAuthFailed).ConfigureAwait(false); }
                    catch (Exception ex) { Trace?.Invoke("!", $"{type}: {ex.GetType().Name}"); }
                    if (type == "AUTH_FAILED") return;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    async Task HandleAsync(string type, JsonElement root, JsonElement payload, bool isReconnect, Action onAuth, Action onAuthFailed)
    {
        switch (type)
        {
            case "AUTH_OK":
                // "AUTH_OK without protocol: the key was not accepted" (docs ch. 3)
                _protocol = root.TryGetProperty("protocol", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
                _authOk = true;
                onAuth();
                SetStatus(_protocol >= 1 ? SocketStatus.Connected : SocketStatus.AuthFailed);
                Authenticated?.Invoke(isReconnect);
                if (_protocol >= 1 && _registration is not null) await SendHelloAsync().ConfigureAwait(false);
                break;
            case "AUTH_FAILED":
                onAuthFailed();
                break;
            case "PONG":
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("registered", out var reg)
                    && reg.ValueKind == JsonValueKind.False && _registration is not null)
                    await SendHelloAsync().ConfigureAwait(false);
                break;
            case "DEVICES":
                if (payload.ValueKind == JsonValueKind.Array)
                {
                    var list = payload.Deserialize<List<DeviceInfo>>(Json.Options) ?? [];
                    DevicesChanged?.Invoke(list.Where(d => d.DeviceId != _registration?.DeviceId).ToList());
                }
                break;
            case "DEVICE_STATE":
                if (payload.ValueKind == JsonValueKind.Object)
                {
                    var st = payload.Deserialize<DeviceState>(Json.Options);
                    if (st?.DeviceId is not null && st.DeviceId != _registration?.DeviceId) RemoteStateChanged?.Invoke(st);
                }
                break;
            case "COMMAND":
                if (_registration is { CanPlay: true } && RemoteValidation.ParseCommand(payload) is { } cmd)
                    CommandReceived?.Invoke(cmd);
                break;
            case "ERROR":
                var code = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                ServerError?.Invoke(code);
                if (code == "not_registered" && _registration is not null) await SendHelloAsync().ConfigureAwait(false);
                break;
            default:
                if (_authOk && LibraryTypes.Contains(type)) LibraryChanged?.Invoke(type, payload);
                break; // unknown types ignored
        }
    }

    async Task SendHelloAsync()
    {
        var r = _registration;
        if (r is null) return;
        await SendAsync(new JsonObject
        {
            ["type"] = "DEVICE_HELLO",
            ["payload"] = new JsonObject { ["deviceId"] = r.DeviceId, ["name"] = r.Name, ["kind"] = r.Kind, ["canPlay"] = r.CanPlay },
        }).ConfigureAwait(false);
        // "Send DEVICE_STATE … right after DEVICE_HELLO, so controllers have something to show"
        if (r.CanPlay && _lastState is not null)
            await SendAsync(new JsonObject { ["type"] = "DEVICE_STATE", ["payload"] = JsonSerializer.SerializeToNode(_lastState, Json.Options) }).ConfigureAwait(false);
    }

    async Task SendAsync(JsonObject msg)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            Trace?.Invoke(">", msg["type"]!.GetValue<string>());
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally { _sendLock.Release(); }
    }

    void SetStatus(SocketStatus s)
    {
        if (Status == s) return;
        Status = s;
        StatusChanged?.Invoke(s);
    }
}
