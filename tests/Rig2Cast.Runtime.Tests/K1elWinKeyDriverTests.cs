using System.Threading.Channels;
using Rig2Cast.Keyers;

namespace Rig2Cast.Runtime.Tests;

public sealed class K1elWinKeyDriverTests
{
    [Fact]
    public async Task FactoryPerformsCorrectHandshakeAndRestoresConfiguredSpeed()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(transport,
            new Dictionary<string, string> { ["defaultWpm"] = "27", ["resetDelayMilliseconds"] = "0" }, CancellationToken.None);

        Assert.Equal(new Version(2, 3), driver.ProtocolVersion);
        Assert.Equal(new byte[] { 0x00, 0x01 }, transport.Writes[0]);
        Assert.Equal(new byte[] { 0x00, 0x02 }, transport.Writes[1]);
        Assert.Equal(Baseline(0x10, 27), transport.Writes[2]);

        await driver.DisposeAsync();
        Assert.Equal(new byte[] { 0x00, 0x03 }, transport.Writes[^1]);
    }

    [Fact]
    public async Task TextAndProsignsUseNativeWinKeyEncodingWithoutPythonWrappers()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);

        await driver.SendAsync(
            [new CwText("cq de yo3abc "), new CwProsign("ar")], CancellationToken.None);

        Assert.Equal(
            [0x1c, 25, .. "CQ DE YO3ABC "u8.ToArray(), 0x1b, (byte)'A', (byte)'R'],
            transport.Writes[3]);
        Assert.DoesNotContain((byte)0xc4, transport.Writes[3]);
        Assert.DoesNotContain((byte)0xc0, transport.Writes[3]);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task SpeedAbortAndStatusCommandsUseVerifiedBytes()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);

        await driver.SetSpeedAsync(35, CancellationToken.None);
        await driver.AbortAsync(CancellationToken.None);
        await driver.RequestStatusAsync(CancellationToken.None);

        Assert.Equal(new byte[] { 0x02, 35 }, transport.Writes[3]);
        Assert.Equal(new byte[] { 0x0a }, transport.Writes[4]);
        Assert.Equal(new byte[] { 0x15 }, transport.Writes[5]);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task MessageUsesCurrentSpeedAsBufferedSpeedCommand()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);

        await driver.SetSpeedAsync(32, CancellationToken.None);
        await driver.SendAsync([new CwText("TEST")], CancellationToken.None);

        Assert.Equal(new byte[] { 0x02, 32 }, transport.Writes[3]);
        Assert.Equal(new byte[] { 0x1c, 32, (byte)'T', (byte)'E', (byte)'S', (byte)'T' }, transport.Writes[4]);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task ReceiveLoopDecodesStatusAndSpeedPotReports()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.StatusChanged += (_, _) =>
        {
            if (driver.Status is { Busy: true, BufferAlmostFull: true, BreakIn: true, SpeedPotOffset: 7 })
                changed.TrySetResult();
        };

        transport.QueueInbound(0x87, 0xc7);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0xc7, driver.Status.RawValue);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task HostBufferingMaintainsConstantLookaheadAndCoalescesEachPump()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["hostBufferingEnabled"] = "true",
                ["extraBuffering"] = "2"
            },
            CancellationToken.None);

        await driver.SendAsync([new CwText("ABCDEFG")], CancellationToken.None);

        Assert.Equal(Baseline(0x14, 25), transport.Writes[2]);
        Assert.Equal([0x1c, 25, (byte)'A', (byte)'B', (byte)'C'], transport.Writes[3]);
        Assert.Equal(4, transport.Writes.Length);

        transport.QueueInbound((byte)'A');
        await WaitForWritesAsync(transport, 5);
        Assert.Equal(new byte[] { (byte)'D' }, transport.Writes[4]);

        transport.QueueInbound((byte)'B');
        await WaitForWritesAsync(transport, 6);
        Assert.Equal(new byte[] { (byte)'E' }, transport.Writes[5]);

        transport.QueueInbound((byte)'C', (byte)'D');
        await WaitForWritesAsync(transport, 7);
        await WaitForWrittenPayloadAsync(transport, 6, 2);
        Assert.Equal("FG"u8.ToArray(), transport.Writes.Skip(6).SelectMany(write => write).ToArray());
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task HostBufferingAbortDropsUnsentElementsBeforeClearingWinKeyBuffer()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["hostBufferingEnabled"] = "true",
                ["extraBuffering"] = "0"
            },
            CancellationToken.None);

        await driver.SendAsync([new CwText("ABC")], CancellationToken.None);
        await driver.AbortAsync(CancellationToken.None);
        transport.QueueInbound((byte)'A');
        await Task.Delay(50);

        Assert.Equal(Baseline(0x14, 25), transport.Writes[2]);
        Assert.Equal(new byte[] { 0x1c, 25, (byte)'A' }, transport.Writes[3]);
        Assert.Equal(new byte[] { 0x0a }, transport.Writes[4]);
        Assert.Equal(5, transport.Writes.Length);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task ContestSpacingSetsModeBitWithoutChangingLegacyInitializationWhenDisabled()
    {
        var enabledTransport = new ScriptedKeyerTransport(23);
        ICwKeyer enabled = await new K1elWinKeyDriverFactory().OpenAsync(
            enabledTransport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["contestSpacingEnabled"] = "true"
            },
            CancellationToken.None);

        Assert.Equal(Baseline(0x11, 25), enabledTransport.Writes[2]);
        await enabled.DisposeAsync();

        var disabledTransport = new ScriptedKeyerTransport(23);
        ICwKeyer disabled = await new K1elWinKeyDriverFactory().OpenAsync(
            disabledTransport, FastSettings(), CancellationToken.None);
        Assert.Equal(Baseline(0x10, 25), disabledTransport.Writes[2]);
        await disabled.DisposeAsync();
    }

    [Fact]
    public async Task InvalidSpeedTextAndProsignAreRejectedBeforeWriting()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);
        int initialWrites = transport.Writes.Length;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await driver.SetSpeedAsync(100, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await driver.SendAsync([new CwText("HELLO [TEST]")], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await driver.SendAsync([new CwProsign("SOS")], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await driver.SendAsync([new CwText(new string('A', 81))], CancellationToken.None));

        Assert.Equal(initialWrites, transport.Writes.Length);
        await driver.DisposeAsync();
    }

    [Fact]
    public void DirectConstructionValidatesProtocolRanges()
    {
        var transport = new ScriptedKeyerTransport(23);

        Assert.Throws<ArgumentOutOfRangeException>(() => new K1elWinKeyDriver(transport, initialWpm: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new K1elWinKeyDriver(transport, weighting: 91));
        Assert.Throws<ArgumentOutOfRangeException>(() => new K1elWinKeyDriver(transport, dahToDitRatio: 32));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new K1elWinKeyDriver(transport, keyingCompensationMilliseconds: 256));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new K1elWinKeyDriver(transport, firstExtensionMilliseconds: -1));
    }

    [Fact]
    public async Task FailedBufferedWriteLeavesPendingElementsAvailableForRetry()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["hostBufferingEnabled"] = "true",
                ["extraBuffering"] = "2"
            }, CancellationToken.None);

        transport.FailNextWrite = true;
        await Assert.ThrowsAsync<IOException>(async () =>
            await driver.SendAsync([new CwText("ABCDE")], CancellationToken.None));

        // Any subsequent echo/status activity drives the retained queue again.
        transport.QueueInbound((byte)'X');
        await WaitForWritesAsync(transport, 4);
        Assert.Equal([0x1c, 25, (byte)'A', (byte)'B', (byte)'C'], transport.Writes[3]);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task AbortWaitsForInflightBufferedWriteThenClearsHostAndDeviceQueues()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["hostBufferingEnabled"] = "true",
                ["extraBuffering"] = "0"
            }, CancellationToken.None);

        transport.BlockNextWrite();
        Task send = driver.SendAsync([new CwText("ABC")], CancellationToken.None).AsTask();
        await transport.WriteBlocked.WaitAsync(TimeSpan.FromSeconds(2));
        Task abort = driver.AbortAsync(CancellationToken.None).AsTask();
        Assert.False(abort.IsCompleted);

        transport.ReleaseBlockedWrite();
        await Task.WhenAll(send, abort).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new byte[] { 0x0a }, transport.Writes[^1]);

        transport.QueueInbound((byte)'A');
        await Task.Delay(50);
        Assert.Equal(5, transport.Writes.Length);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task CancelledBufferedWriteDoesNotConsumePendingElements()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport,
            new Dictionary<string, string>
            {
                ["resetDelayMilliseconds"] = "0",
                ["hostBufferingEnabled"] = "true",
                ["extraBuffering"] = "1"
            }, CancellationToken.None);

        transport.BlockNextWrite();
        using var cancellation = new CancellationTokenSource();
        Task send = driver.SendAsync([new CwText("ABC")], cancellation.Token).AsTask();
        await transport.WriteBlocked.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);

        transport.QueueInbound((byte)'X');
        await WaitForWritesAsync(transport, 4);
        Assert.Equal([0x1c, 25, (byte)'A', (byte)'B'], transport.Writes[3]);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task ThrowingStatusSubscriberDoesNotTerminateReceiveLoop()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);
        driver.StatusChanged += (_, _) => throw new InvalidOperationException("consumer failure");

        transport.QueueInbound(0xc4, 0xc0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (driver.Status.RawValue != 0xc0) await Task.Delay(10, timeout.Token);

        Assert.False(driver.Completion.IsFaulted);
        await driver.DisposeAsync();
    }

    [Fact]
    public async Task UnexpectedTransportEofCompletesReceiveLoopCleanly()
    {
        var transport = new ScriptedKeyerTransport(23);
        ICwKeyer driver = await new K1elWinKeyDriverFactory().OpenAsync(
            transport, FastSettings(), CancellationToken.None);

        transport.CloseInbound();
        await driver.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(driver.Completion.IsCompletedSuccessfully);
        await driver.DisposeAsync();
    }

    private static Dictionary<string, string> FastSettings() => new() { ["resetDelayMilliseconds"] = "0" };

    private static byte[] Baseline(byte mode, byte wpm, byte weighting = 50, byte ratio = 50,
        byte compensation = 0, byte firstExtension = 0) =>
    [
        0x0e, mode,
        0x02, wpm,
        0x03, weighting,
        0x10, firstExtension,
        0x11, compensation,
        0x0d, wpm,
        0x17, ratio
    ];

    private static async Task WaitForWritesAsync(ScriptedKeyerTransport transport, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (transport.Writes.Length < count)
            await Task.Delay(10, timeout.Token);
    }

    private static async Task WaitForWrittenPayloadAsync(ScriptedKeyerTransport transport, int startIndex, int byteCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (transport.Writes.Skip(startIndex).Sum(write => write.Length) < byteCount)
            await Task.Delay(10, timeout.Token);
    }

    private sealed class ScriptedKeyerTransport(params byte[] initialInbound) : ICwKeyerTransport
    {
        private readonly Channel<byte> _inbound = CreateInbound(initialInbound);
        private readonly object _sync = new();
        private readonly List<byte[]> _writes = [];
        private TaskCompletionSource? _writeBlocked;
        private TaskCompletionSource? _releaseWrite;
        public bool FailNextWrite { get; set; }
        public Task WriteBlocked => _writeBlocked?.Task ?? Task.CompletedTask;
        public byte[][] Writes
        {
            get { lock (_sync) return _writes.Select(item => item.ToArray()).ToArray(); }
        }

        public ValueTask OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("Scripted write failure.");
            }
            if (_releaseWrite is not null)
            {
                TaskCompletionSource releaseWrite = _releaseWrite;
                _writeBlocked!.TrySetResult();
                try { await releaseWrite.Task.WaitAsync(cancellationToken); }
                finally
                {
                    _writeBlocked = null;
                    _releaseWrite = null;
                }
            }
            lock (_sync) _writes.Add(data.ToArray());
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            byte first;
            try { first = await _inbound.Reader.ReadAsync(cancellationToken); }
            catch (ChannelClosedException) { return 0; }
            buffer.Span[0] = first;
            int count = 1;
            while (count < buffer.Length && _inbound.Reader.TryRead(out byte value)) buffer.Span[count++] = value;
            return count;
        }

        public void QueueInbound(params byte[] values)
        {
            foreach (byte value in values) Assert.True(_inbound.Writer.TryWrite(value));
        }

        public void BlockNextWrite()
        {
            _writeBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseBlockedWrite() => _releaseWrite?.TrySetResult();

        public void CloseInbound() => _inbound.Writer.TryComplete();

        public ValueTask DisposeAsync()
        {
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private static Channel<byte> CreateInbound(IEnumerable<byte> values)
        {
            Channel<byte> channel = Channel.CreateUnbounded<byte>();
            foreach (byte value in values) channel.Writer.TryWrite(value);
            return channel;
        }
    }
}
