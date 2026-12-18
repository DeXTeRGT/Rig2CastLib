namespace Rig2Cast.SoftwareWinKey;

internal sealed class SessionKeyOutput(IKeyOutput sharedOutput) : IKeyOutput
{
    private int _disposed;

    public void SetKeyDown(bool keyDown)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        sharedOutput.SetKeyDown(keyDown);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { sharedOutput.SetKeyDown(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }
}

internal sealed class PersistentRfc2217KeyOutput : IKeyOutput
{
    private readonly string _host;
    private readonly int _port;
    private readonly ControlLine _line;
    private readonly bool _keyDownAsserted;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _connectionTask;
    private Rfc2217KeyOutput? _current;
    private int _disposed;

    public PersistentRfc2217KeyOutput(string host, int port, ControlLine line, bool keyDownAsserted,
        Action<string> log)
    {
        _host = host;
        _port = port;
        _line = line;
        _keyDownAsserted = keyDownAsserted;
        _log = log;
        _connectionTask = Task.Run(() => MaintainConnectionAsync(_stop.Token));
    }

    public void SetKeyDown(bool keyDown)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_sync)
        {
            Rfc2217KeyOutput output = _current ??
                throw new IOException($"RFC 2217 output {_host}:{_port} is currently unavailable.");
            output.SetKeyDown(keyDown);
        }
    }

    private async Task MaintainConnectionAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Rfc2217KeyOutput? connection = null;
            try
            {
                connection = new Rfc2217KeyOutput(_host, _port, _line, _keyDownAsserted);
                lock (_sync) _current = connection;
                _log($"RFC 2217 output connected to {_host}:{_port}; DTR/RTS initialized safely.");
                await connection.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                    throw new IOException("RFC 2217 connection ended.", connection.Failure);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                _log($"RFC 2217 output unavailable: {Describe(error)} Retrying in 2 seconds.");
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_current, connection)) _current = null;
                }
                connection?.Dispose();
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_sync)
        {
            try { _current?.SetKeyDown(false); }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        }
        _stop.Cancel();
        try { _connectionTask.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _stop.Dispose();
    }

    private static string Describe(Exception error)
    {
        Exception cause = error.GetBaseException();
        return ReferenceEquals(error, cause) ? error.Message : $"{error.Message} Cause: {cause.Message}";
    }
}
