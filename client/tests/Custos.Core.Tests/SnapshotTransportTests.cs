using System.Security.Cryptography;
using Custos.Core.Remote;
using Window = Custos.Core.Remote.SshNetConnector.SnapshotPipe;
using Diagnostics = Custos.Core.Remote.SshNetConnector.SnapshotDiagnostics;

namespace Custos.Core.Tests;

public sealed class SnapshotTransportTests
{
    [Fact]
    public void The_loaded_transport_matches_the_audited_stream_contract() =>
        SshNetConnector.SnapshotCommand.CheckVersion();

    [Fact]
    public async Task A_paused_reader_bounds_the_writer_then_drains_the_exact_tail_after_channel_close()
    {
        using var deadline = Deadline();
        using var window = new Window();
        using var cancel = deadline.Token.Register(window.Abort);
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] source = RandomNumberGenerator.GetBytes(Window.Capacity + 13);
        var writer = Task.Run(() =>
        {
            window.Write(source, 0, Window.Capacity);
            full.SetResult();
            window.Write(source.AsSpan(Window.Capacity));
            window.Dispose(); // The SSH channel closed while the receiver still had bytes pending.
        }, deadline.Token);

        await full.Task.WaitAsync(deadline.Token);
        Assert.Equal(Window.Capacity, window.Length);
        Assert.False(writer.IsCompleted);
        var received = new byte[source.Length];
        await window.ReadExactlyAsync(received.AsMemory(0, 13), deadline.Token);
        await writer.WaitAsync(deadline.Token);
        Assert.Equal(Window.Capacity, window.Length);
        await window.ReadExactlyAsync(received.AsMemory(13), deadline.Token);
        Assert.Equal(-1, window.ReadByte());
        Assert.Equal(0, window.Length);
        Assert.True(source.AsSpan().SequenceEqual(received));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_releases_both_a_full_and_an_empty_window_without_reporting_EOF(bool full)
    {
        using var deadline = Deadline();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var window = new Window();
        using var cancel = stop.Token.Register(window.Abort);
        if (full)
        {
            window.Write(new byte[Window.Capacity]);
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Task.Run(() =>
        {
            entered.SetResult();
            if (full)
            {
                window.Write("one more block"u8);
            }
            else
            {
                Assert.Throws<IOException>(() => window.ReadByte());
            }
        }, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        Assert.False(blocked.IsCompleted);
        await stop.CancelAsync();
        await blocked.WaitAsync(deadline.Token);
        Assert.Throws<IOException>(() => window.ReadByte());
    }

    [Fact]
    public async Task Stderr_is_never_retained_and_oversize_diagnostics_interrupt_a_stalled_receive()
    {
        using var deadline = Deadline();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var window = new Window();
        using var cancel = stop.Token.Register(window.Abort);
        using var errors = new Diagnostics(stop);
        Assert.Empty(errors.Marker);
        errors.Write(" "u8);
        Assert.Throws<InvalidDataException>(() => SnapshotFailure.CheckExit(new SshExit(0, errors.Marker)));
        errors.Write("private server message"u8);
        Assert.Equal("!", errors.Marker);
        var failure = Assert.Throws<SnapshotFailure>(() => SnapshotFailure.CheckExit(new SshExit(68, errors.Marker)));
        Assert.Equal(Messages.SnapshotNoSpace, failure.Message);
        Assert.False(stop.IsCancellationRequested);

        var blocked = Task.Run(() => Assert.Throws<IOException>(() => window.ReadByte()), deadline.Token);
        errors.Write(new byte[Diagnostics.Limit]);
        await blocked.WaitAsync(deadline.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal("!", errors.Marker);
    }

    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        return deadline;
    }
}
