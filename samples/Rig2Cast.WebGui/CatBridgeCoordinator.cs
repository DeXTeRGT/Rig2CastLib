using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace Rig2Cast.WebGui;

public sealed record CatBridgeStart(string SessionId, string Ticket, int TicketExpiresInSeconds);
public sealed record CatBridgeStatus(string SessionId, string State, bool DxLogConnected, DateTimeOffset LeaseExpiresAt);

public sealed class CatBridgeCoordinator(
    StationConfiguration station,
    TimeProvider timeProvider,
    ILogger<CatBridgeCoordinator> logger) : BackgroundService
{
    private static readonly Action<ILogger, string, Exception?> SessionCreated =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(4100, nameof(SessionCreated)),
            "CAT bridge session {SessionId} created");
    private static readonly Action<ILogger, string, Exception?> SessionStopped =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(4101, nameof(SessionStopped)),
            "CAT bridge session {SessionId} stopped");
    private static readonly Action<ILogger, string, string, int?, Exception?> SessionConnected =
        LoggerMessage.Define<string, string, int?>(LogLevel.Information,
            new EventId(4102, nameof(SessionConnected)),
            "CAT bridge session {SessionId} connected to {Host}:{Port}");
    private static readonly Action<ILogger, string, Exception?> SessionFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4103, nameof(SessionFailed)),
            "CAT bridge session {SessionId} failed");
    private static readonly Action<ILogger, string, Exception?> SessionDisconnected =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(4104, nameof(SessionDisconnected)),
            "CAT bridge session {SessionId} disconnected");
    private static readonly Action<ILogger, string, Exception?> SessionExpired =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(4105, nameof(SessionExpired)),
            "CAT bridge session {SessionId} expired after its page lease ended");
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeaseLifetime = TimeSpan.FromSeconds(15);
    private const int MaximumWebSocketMessageBytes = 64 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, BridgeSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _ticketSessions = new(StringComparer.Ordinal);

    public CatBridgeStart Start(string ownerId, string clientId)
    {
        if (!station.Radio.AllowWssCat)
            throw new InvalidOperationException("The CAT bridge is disabled for this station.");

        DateTimeOffset now = timeProvider.GetUtcNow();
        string sessionId = Guid.NewGuid().ToString("N");
        string ticket = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string ticketHash = Hash(ticket);
        var session = new BridgeSession(sessionId, ownerId, clientId, ticketHash,
            now.Add(TicketLifetime), now.Add(LeaseLifetime));

        lock (_gate)
        {
            RemoveExpiredLocked(now);
            if (_sessions.Values.Any(item => !item.Cancellation.IsCancellationRequested))
                throw new InvalidOperationException("A CAT bridge session is already active.");
            _sessions.Add(sessionId, session);
            _ticketSessions.Add(ticketHash, sessionId);
        }

        SessionCreated(logger, sessionId, null);
        return new CatBridgeStart(sessionId, ticket, (int)TicketLifetime.TotalSeconds);
    }

    public CatBridgeStatus Heartbeat(string sessionId, string ownerId, string clientId)
    {
        lock (_gate)
        {
            BridgeSession session = RequireOwnedLocked(sessionId, ownerId, clientId);
            session.LeaseExpiresAt = timeProvider.GetUtcNow().Add(LeaseLifetime);
            return Status(session);
        }
    }

    public CatBridgeStatus GetStatus(string sessionId, string ownerId, string clientId)
    {
        lock (_gate) return Status(RequireOwnedLocked(sessionId, ownerId, clientId));
    }

    public void Stop(string sessionId, string ownerId, string clientId)
    {
        BridgeSession session;
        lock (_gate)
        {
            session = RequireOwnedLocked(sessionId, ownerId, clientId);
            RemoveLocked(session);
        }
        session.Cancellation.Cancel();
        SessionStopped(logger, sessionId, null);
    }

    public bool TryConsumeTicket(string ticket, out string sessionId)
    {
        string hash = Hash(ticket);
        lock (_gate)
        {
            if (!_ticketSessions.Remove(hash, out sessionId!)) return false;
            if (!_sessions.TryGetValue(sessionId, out BridgeSession? session) ||
                session.TicketHash != hash || session.TicketExpiresAt < timeProvider.GetUtcNow() ||
                session.Cancellation.IsCancellationRequested)
                return false;
            session.TicketConsumed = true;
            session.State = "waiting-for-dxlog";
            return true;
        }
    }

    public async Task RunTunnelAsync(string sessionId, WebSocket socket, CancellationToken requestAborted)
    {
        BridgeSession session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out session!) || session.SocketAttached)
                throw new InvalidOperationException("The CAT bridge session is no longer available.");
            session.SocketAttached = true;
            session.State = "connecting-cat-server";
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted, session.Cancellation.Token, StoppingToken);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(station.Radio.TcpHost!, station.Radio.TcpPort!.Value, linked.Token);
            using NetworkStream stream = tcp.GetStream();
            lock (_gate)
            {
                session.State = "waiting-for-dxlog";
            }
            SessionConnected(logger, sessionId, station.Radio.TcpHost!, station.Radio.TcpPort, null);

            Task upstream = CopyWebSocketToStreamAsync(session, socket, stream, linked.Token);
            Task downstream = CopyStreamToWebSocketAsync(stream, socket, linked.Token);
            await Task.WhenAny(upstream, downstream);
            linked.Cancel();
            try { await Task.WhenAll(upstream, downstream); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception error)
        {
            SessionFailed(logger, sessionId, error);
            lock (_gate) session.State = "failed";
        }
        finally
        {
            lock (_gate) RemoveLocked(session);
            session.Cancellation.Cancel();
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "CAT bridge stopped", CancellationToken.None); }
                catch (WebSocketException) { }
            }
            SessionDisconnected(logger, sessionId, null);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        StoppingToken = stoppingToken;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            List<BridgeSession> expired = [];
            lock (_gate)
            {
                DateTimeOffset now = timeProvider.GetUtcNow();
                expired.AddRange(_sessions.Values.Where(item => item.LeaseExpiresAt < now));
                foreach (BridgeSession session in expired) RemoveLocked(session);
            }
            foreach (BridgeSession session in expired)
            {
                session.Cancellation.Cancel();
                SessionExpired(logger, session.SessionId, null);
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        BridgeSession[] sessions;
        lock (_gate)
        {
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
            _ticketSessions.Clear();
        }
        foreach (BridgeSession session in sessions) session.Cancellation.Cancel();
        return base.StopAsync(cancellationToken);
    }

    private CancellationToken StoppingToken { get; set; }

    private async Task CopyWebSocketToStreamAsync(BridgeSession session, WebSocket socket,
        NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int messageBytes = 0;
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType == WebSocketMessageType.Text)
            {
                string message = System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (!result.EndOfMessage || message != "DXLOG_CONNECTED")
                    throw new InvalidDataException("The CAT bridge sent an invalid control message.");
                lock (_gate)
                {
                    session.DxLogConnected = true;
                    session.State = "connected";
                }
                messageBytes = 0;
                continue;
            }
            if (result.MessageType != WebSocketMessageType.Binary)
                throw new InvalidDataException("The CAT bridge accepts binary WebSocket messages only.");
            messageBytes += result.Count;
            if (messageBytes > MaximumWebSocketMessageBytes)
                throw new InvalidDataException("The CAT bridge WebSocket message is too large.");
            if (result.Count > 0) await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
            if (result.EndOfMessage) messageBytes = 0;
        }
    }

    private static async Task CopyStreamToWebSocketAsync(NetworkStream stream, WebSocket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            int count = await stream.ReadAsync(buffer, ct);
            if (count == 0) return;
            await socket.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, ct);
        }
    }

    private BridgeSession RequireOwnedLocked(string sessionId, string ownerId, string clientId)
    {
        if (!_sessions.TryGetValue(sessionId, out BridgeSession? session))
            throw new KeyNotFoundException("The CAT bridge session was not found.");
        if (session.OwnerId != ownerId || session.ClientId != clientId)
            throw new UnauthorizedAccessException("The CAT bridge session belongs to another browser.");
        return session;
    }

    private static CatBridgeStatus Status(BridgeSession session) =>
        new(session.SessionId, session.State, session.DxLogConnected, session.LeaseExpiresAt);

    private void RemoveExpiredLocked(DateTimeOffset now)
    {
        foreach (BridgeSession session in _sessions.Values.Where(item => item.LeaseExpiresAt < now).ToArray())
        {
            RemoveLocked(session);
            session.Cancellation.Cancel();
        }
    }

    private void RemoveLocked(BridgeSession session)
    {
        _sessions.Remove(session.SessionId);
        _ticketSessions.Remove(session.TicketHash);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private sealed class BridgeSession(string sessionId, string ownerId, string clientId,
        string ticketHash, DateTimeOffset ticketExpiresAt, DateTimeOffset leaseExpiresAt)
    {
        public string SessionId { get; } = sessionId;
        public string OwnerId { get; } = ownerId;
        public string ClientId { get; } = clientId;
        public string TicketHash { get; } = ticketHash;
        public DateTimeOffset TicketExpiresAt { get; } = ticketExpiresAt;
        public DateTimeOffset LeaseExpiresAt { get; set; } = leaseExpiresAt;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool TicketConsumed { get; set; }
        public bool SocketAttached { get; set; }
        public bool DxLogConnected { get; set; }
        public string State { get; set; } = "waiting-for-bridge";
    }
}
