using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Rig2Cast.CatBridge.Windows;

internal sealed class BridgeApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SynchronizationContext _ui;
    private readonly Icon _appIcon = AppIcon.Create();
    private BridgeSettings _settings = BridgeSettings.Load();
    private CatBridgeSession? _session;

    public BridgeApplicationContext(Uri? launchUri)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _ui = SynchronizationContext.Current!;
        _statusItem = new ToolStripMenuItem("Waiting for WebGui") { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Rig2Cast CAT Bridge") { Enabled = false });
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        menu.Items.Add("Register browser link", null, (_, _) => RegisterProtocol());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        _tray = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "Rig2Cast CAT Bridge - Waiting for WebGui",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowSettings();
        if (launchUri is not null) _ = StartAsync(launchUri);
    }

    private async Task StartAsync(Uri launchUri)
    {
        try
        {
            LaunchParameters parameters = LaunchParameters.Parse(launchUri);
            if (_session is not null) await _session.DisposeAsync();
            _session = new CatBridgeSession(parameters, _settings.LocalPort, SetStatus);
            await _session.RunAsync(_shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            SetStatus("Bridge failed");
            MessageBox.Show(error.Message, "Rig2Cast CAT Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!_shutdown.IsCancellationRequested)
            {
                _tray.Visible = false;
                ExitThread();
            }
        }
    }

    private void SetStatus(string value)
    {
        if (SynchronizationContext.Current != _ui)
        {
            _ui.Post(_ => SetStatus(value), null);
            return;
        }
        _statusItem.Text = value;
        _tray.Text = $"Rig2Cast CAT Bridge - {value}"[..Math.Min(63, $"Rig2Cast CAT Bridge - {value}".Length)];
    }

    private static void RegisterProtocol()
    {
        ProtocolRegistration.Install();
        MessageBox.Show("Browser link registration completed for this Windows user.",
            "Rig2Cast CAT Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ShowSettings()
    {
        using var form = new SettingsForm(_appIcon, _settings, _statusItem.Text ?? "Unknown", _session is not null);
        if (form.ShowDialog() != DialogResult.OK) return;
        _settings = form.Settings;
        _settings.Save();
    }

    private async Task ExitAsync()
    {
        _shutdown.Cancel();
        if (_session is not null) await _session.DisposeAsync();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shutdown.Cancel();
            _session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _shutdown.Dispose();
            _tray.Dispose();
            _appIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed record LaunchParameters(Uri Server, string Ticket)
{
    public static LaunchParameters Parse(Uri uri)
    {
        if (!uri.Scheme.Equals("rig2cast-cat", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The launch URL is not a Rig2Cast CAT bridge URL.");
        Dictionary<string, string> query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => Uri.UnescapeDataString(part[0]),
                part => part.Length == 2 ? Uri.UnescapeDataString(part[1]) : "", StringComparer.OrdinalIgnoreCase);
        if (!query.TryGetValue("server", out string? serverValue) ||
            !Uri.TryCreate(serverValue, UriKind.Absolute, out Uri? server) ||
            server.Scheme is not ("http" or "https"))
            throw new ArgumentException("The launch URL does not contain a valid WebGui server.");
        if (!query.TryGetValue("ticket", out string? ticket) || string.IsNullOrWhiteSpace(ticket))
            throw new ArgumentException("The launch URL does not contain a CAT bridge ticket.");
        return new LaunchParameters(server, ticket);
    }
}

internal sealed class CatBridgeSession(LaunchParameters launch, int localPort, Action<string> status) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private ClientWebSocket? _webSocket;

    public async Task RunAsync(CancellationToken applicationStopping)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            applicationStopping, _stop.Token);
        _webSocket = new ClientWebSocket();
        UriBuilder webSocketUri = new(launch.Server)
        {
            Scheme = launch.Server.Scheme == "https" ? "wss" : "ws",
            Path = "/api/v1/cat-bridge/connect",
            Query = $"ticket={Uri.EscapeDataString(launch.Ticket)}"
        };
        status("Connecting to WebGui");
        await _webSocket.ConnectAsync(webSocketUri.Uri, linked.Token);

        var streamReady = new TaskCompletionSource<NetworkStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        _listener = new TcpListener(IPAddress.Loopback, localPort);
        _listener.Start(1);
        status($"Waiting for DXLog on 127.0.0.1:{localPort}");
        try
        {
            Task toDxLog = CopyWebSocketToTcpAsync(_webSocket, streamReady.Task, linked.Token);
            Task<TcpClient> acceptDxLog = _listener.AcceptTcpClientAsync(linked.Token).AsTask();
            if (await Task.WhenAny(acceptDxLog, toDxLog) == toDxLog)
            {
                await toDxLog;
                status("Disconnected by WebGui");
                return;
            }

            using TcpClient dxLog = await acceptDxLog;
            _listener.Stop();
            using NetworkStream stream = dxLog.GetStream();
            streamReady.SetResult(stream);
            status("DXLog connected");
            await _webSocket.SendAsync("DXLOG_CONNECTED"u8.ToArray(), WebSocketMessageType.Text, true, linked.Token);
            Task toServer = CopyTcpToWebSocketAsync(stream, _webSocket, linked.Token);
            await Task.WhenAny(toServer, toDxLog);
            linked.Cancel();
            try { await Task.WhenAll(toServer, toDxLog); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (SocketException) { }
        finally
        {
            streamReady.TrySetCanceled(linked.Token);
            _listener?.Stop();
        }
        status("Disconnected");
    }

    private static async Task CopyTcpToWebSocketAsync(NetworkStream stream, ClientWebSocket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        while (socket.State == WebSocketState.Open)
        {
            int count = await stream.ReadAsync(buffer, ct);
            if (count == 0) return;
            await socket.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, ct);
        }
    }

    private static async Task CopyWebSocketToTcpAsync(ClientWebSocket socket,
        Task<NetworkStream> streamReady, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        while (socket.State == WebSocketState.Open)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "WebGui stopped the bridge", CancellationToken.None);
                return;
            }
            if (result.MessageType != WebSocketMessageType.Binary)
                throw new InvalidDataException("The WebGui sent an unexpected non-binary CAT message.");
            if (result.Count > 0)
            {
                NetworkStream stream = await streamReady.WaitAsync(ct);
                await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Stop();
        if (_webSocket is not null)
        {
            if (_webSocket.State == WebSocketState.Open)
            {
                try { await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bridge stopped", CancellationToken.None); }
                catch (WebSocketException) { }
            }
            _webSocket.Dispose();
        }
        _stop.Dispose();
    }
}
