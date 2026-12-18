using System.Net;
using System.Net.Sockets;

namespace Rig2Cast.SoftwareWinKey;

internal sealed class WinKeyServer(KeyerOptions options, Func<IKeyOutput> outputFactory, Action<string> log) : IDisposable
{
    private readonly TcpListener _listener = new(options.ListenAddress, options.ListenPort);
    private int _activeClient;
    private Task? _clientTask;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _listener.Start(4);
        log($"Listening for one WinKey client on {options.ListenAddress}:{options.ListenPort}.");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (SocketException error)
                {
                    log($"TCP listener error: {error.Message}; retrying in 2 seconds.");
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (Interlocked.CompareExchange(ref _activeClient, 1, 0) != 0)
                {
                    log($"Rejected additional client {client.Client.RemoteEndPoint}.");
                    client.Dispose();
                    continue;
                }
                _clientTask = HandleClientAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            Task? clientTask = _clientTask;
            if (clientTask is not null) await clientTask.ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        EndPoint? remote = client.Client.RemoteEndPoint;
        log($"WinKey client connected: {remote}.");
        try
        {
            client.NoDelay = true;
            using (client)
            using (var session = new WinKeySession(client.GetStream(), outputFactory(), options.DefaultWpm))
                await session.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { log($"Client {remote} failed: {Describe(error)}"); }
        finally
        {
            Interlocked.Exchange(ref _activeClient, 0);
            log($"WinKey client disconnected: {remote}.");
        }
    }

    public void Dispose() => _listener.Dispose();

    private static string Describe(Exception error)
    {
        Exception cause = error.GetBaseException();
        return ReferenceEquals(error, cause) ? error.Message : $"{error.Message} Cause: {cause.Message}";
    }
}
