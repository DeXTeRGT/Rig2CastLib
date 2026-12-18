using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Rig2Cast.StationBridge.Windows;

internal sealed class BridgeApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _status;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SynchronizationContext _ui;
    private readonly Icon _icon = AppIcon.Create();
    private BridgeSettings _settings = BridgeSettings.Load();
    private StationBridgeSession? _session;

    public BridgeApplicationContext(Uri? launch)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _ui = SynchronizationContext.Current!;
        _status = new ToolStripMenuItem("Waiting for WebGui") { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Rig2Cast Station Bridge") { Enabled = false });
        menu.Items.Add(_status); menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        menu.Items.Add("Register browser link", null, (_, _) => RegisterProtocol());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        _tray = new NotifyIcon { Icon = _icon, Text = "Rig2Cast Station Bridge", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowSettings();
        if (launch is not null) _ = StartAsync(launch);
    }

    private async Task StartAsync(Uri uri)
    {
        try
        {
            if (_session is not null) await _session.DisposeAsync();
            _session = new StationBridgeSession(LaunchParameters.Parse(uri), _settings, SetStatus);
            await _session.RunAsync(_shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (WebSocketException) { SetStatus("Disconnected by WebGui"); }
        catch (Exception ex) { SetStatus("Bridge failed"); MessageBox.Show(ex.Message, "Rig2Cast Station Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { if (!_shutdown.IsCancellationRequested) { _tray.Visible = false; ExitThread(); } }
    }

    private void SetStatus(string value)
    {
        if (SynchronizationContext.Current != _ui) { _ui.Post(_ => SetStatus(value), null); return; }
        _status.Text = value;
        string title = $"Rig2Cast Station Bridge - {value}"; _tray.Text = title[..Math.Min(63, title.Length)];
    }
    private static void RegisterProtocol() { ProtocolRegistration.Install(); MessageBox.Show("Browser link registration completed.", "Rig2Cast Station Bridge"); }
    private void ShowSettings()
    {
        using var form = new SettingsForm(_icon, _settings, _status.Text ?? "Unknown", _session is not null);
        if (form.ShowDialog() == DialogResult.OK) { _settings = form.Settings; _settings.Save(); }
    }
    private async Task ExitAsync() { _shutdown.Cancel(); if (_session is not null) await _session.DisposeAsync(); _tray.Visible = false; ExitThread(); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _shutdown.Cancel(); _session?.DisposeAsync().AsTask().GetAwaiter().GetResult(); _shutdown.Dispose(); _tray.Dispose(); _icon.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed record LaunchParameters(Uri Server, string Ticket)
{
    public static LaunchParameters Parse(Uri uri)
    {
        if (!uri.Scheme.Equals("rig2cast-bridge", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The launch URL is not a Rig2Cast Station Bridge URL.");
        Dictionary<string, string> query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2)).ToDictionary(x => Uri.UnescapeDataString(x[0]), x => x.Length == 2 ? Uri.UnescapeDataString(x[1]) : "", StringComparer.OrdinalIgnoreCase);
        if (!query.TryGetValue("server", out string? serverText) || !Uri.TryCreate(serverText, UriKind.Absolute, out Uri? server) || server.Scheme is not ("http" or "https"))
            throw new ArgumentException("The launch URL does not contain a valid WebGui server.");
        if (!query.TryGetValue("ticket", out string? ticket) || string.IsNullOrWhiteSpace(ticket))
            throw new ArgumentException("The launch URL does not contain a Station Bridge ticket.");
        return new(server, ticket);
    }
}

internal sealed class StationBridgeSession(LaunchParameters launch, BridgeSettings settings, Action<string> status) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Dictionary<string, Service> _services = new(StringComparer.OrdinalIgnoreCase);
    private ClientWebSocket? _socket;

    public async Task RunAsync(CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, _stop.Token);
        _socket = new ClientWebSocket();
        UriBuilder uri = new(launch.Server) { Scheme = launch.Server.Scheme == "https" ? "wss" : "ws", Path = "/api/v1/station-bridge/connect", Query = $"ticket={Uri.EscapeDataString(launch.Ticket)}" };
        status("Connecting to WebGui"); await _socket.ConnectAsync(uri.Uri, linked.Token);
        string helloText = await ReceiveTextAsync(_socket, linked.Token);
        Hello? hello = JsonSerializer.Deserialize<Hello>(helloText, JsonOptions);
        if (hello?.Type != "hello" || hello.Services.Count == 0) throw new InvalidDataException("Invalid Station Bridge greeting.");
        foreach (string name in hello.Services)
        {
            int port = name.Equals("cat", StringComparison.OrdinalIgnoreCase) ? settings.CatPort : settings.KeyerPort;
            byte channel = name.Equals("cat", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)2;
            _services.Add(name, new Service(name, channel, port));
        }
        status(Summary());
        Task receiver = ReceiveLoopAsync(_socket, linked.Token);
        Task[] listeners = _services.Values.Select(x => ListenAsync(x, _socket, linked.Token)).ToArray();
        try { await receiver; }
        finally
        {
            linked.Cancel();
            try { await Task.WhenAll(listeners); } catch (OperationCanceledException) { }
        }
    }

    private async Task ListenAsync(Service service, ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            service.Listener = new TcpListener(IPAddress.Loopback, service.Port); service.Listener.Start(1);
        }
        catch (SocketException ex)
        {
            service.State = "failed"; service.Error = ex.Message; status(Summary());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct); return;
        }
        while (!ct.IsCancellationRequested)
        {
            status(Summary());
            using TcpClient local = await service.Listener.AcceptTcpClientAsync(ct);
            local.NoDelay = true; service.Stream = local.GetStream(); service.State = "connecting";
            service.Error = null; service.Ready = NewReady(); status(Summary());
            await SendControl(socket, "connect", service.Name, ct);
            try
            {
                await service.Ready.Task.WaitAsync(ct);
                service.State = "connected"; status(Summary());
                byte[] buffer = new byte[8193]; buffer[0] = service.Channel;
                while (!ct.IsCancellationRequested)
                {
                    int count = await service.Stream.ReadAsync(buffer.AsMemory(1), ct); if (count == 0) break;
                    await SendBinary(socket, buffer.AsMemory(0, count + 1), ct);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            finally
            {
                service.Stream = null; service.State = "waiting"; status(Summary());
                if (!ct.IsCancellationRequested) await SendControl(socket, "disconnect", service.Name, ct);
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[65537];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (!result.EndOfMessage) throw new InvalidDataException("Fragmented Station Bridge message.");
            if (result.MessageType == WebSocketMessageType.Text)
            {
                StatusMessage? message = JsonSerializer.Deserialize<StatusMessage>(buffer.AsSpan(0, result.Count), JsonOptions);
                if (message is not null && _services.TryGetValue(message.Service, out Service? service))
                {
                    service.State = message.State; service.Error = message.Error;
                    if (message.State == "connected") service.Ready.TrySetResult();
                    else
                    {
                        if (message.State == "failed")
                            service.Ready.TrySetException(new IOException(message.Error ?? "Upstream connection failed."));
                        service.Stream?.Dispose();
                    }
                    status(Summary());
                }
                continue;
            }
            if (result.MessageType != WebSocketMessageType.Binary || result.Count < 1) continue;
            Service? target = _services.Values.FirstOrDefault(x => x.Channel == buffer[0]);
            if (target?.Stream is not null && result.Count > 1)
                try { await target.Stream.WriteAsync(buffer.AsMemory(1, result.Count - 1), ct); } catch (IOException) { }
        }
    }

    private string Summary() => string.Join(" | ", _services.Values.Select(x => $"{x.Name.ToUpperInvariant()} {x.State} :{x.Port}{(x.Error is null ? "" : " !")}"));
    private async Task SendControl(ClientWebSocket ws, string type, string service, CancellationToken ct) =>
        await Send(ws, JsonSerializer.SerializeToUtf8Bytes(new { type, service }), WebSocketMessageType.Text, ct);
    private Task SendBinary(ClientWebSocket ws, ReadOnlyMemory<byte> data, CancellationToken ct) => Send(ws, data, WebSocketMessageType.Binary, ct);
    private async Task Send(ClientWebSocket ws, ReadOnlyMemory<byte> data, WebSocketMessageType type, CancellationToken ct)
    { await _send.WaitAsync(ct); try { await ws.SendAsync(data, type, true, ct); } finally { _send.Release(); } }
    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    { byte[] data = new byte[4096]; ValueWebSocketReceiveResult r = await ws.ReceiveAsync(data.AsMemory(), ct); if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage) throw new InvalidDataException("Expected Station Bridge greeting."); return Encoding.UTF8.GetString(data, 0, r.Count); }
    private static TaskCompletionSource NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Hello(string Type, List<string> Services);
    private sealed record StatusMessage(string Type, string Service, string State, string? Error);
    private sealed class Service(string name, byte channel, int port)
    {
        public string Name { get; } = name; public byte Channel { get; } = channel; public int Port { get; } = port;
        public string State = "waiting"; public string? Error; public TcpListener? Listener; public NetworkStream? Stream;
        public TaskCompletionSource Ready = NewReady();
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); foreach (Service s in _services.Values) { s.Listener?.Stop(); s.Stream?.Dispose(); }
        if (_socket?.State == WebSocketState.Open) try { await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bridge stopped", CancellationToken.None); } catch { }
        _socket?.Dispose(); _send.Dispose(); _stop.Dispose();
    }
}
