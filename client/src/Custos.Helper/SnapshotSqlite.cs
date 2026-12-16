using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Remote;
using Custos.Service.Platform;

namespace Custos.Helper;

/// <summary>One standalone SQLite image per approved path, taken from the same immutable view as the tar.</summary>
internal static partial class SnapshotSqlite
{
    internal static async Task ExportAsync(string view, SourcePolicy policy, byte[] policyHash, SnapshotExport.Send send,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        if (!Native.IsRoot || policy.Scope is not { } scope || !SnapshotScope.Sqlite(scope.Engine)
            || policyHash.Length != SHA256.HashSizeInBytes || policy.DatabaseIds is not { } ids)
        {
            throw Error(SnapshotStatus.Refused);
        }
        // Verify every identity and every sidecar before releasing even the first image.
        var paths = scope.RelativeSqliteFiles(policy.Mount);
        var sources = new List<Source>();
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                var source = Open(view, "/" + paths[i], scope.Databases[i], token);
                sources.Add(source);
                if (source.Id != ids[i])
                {
                    throw Error(SnapshotStatus.SourceChanged);
                }
            }

            using var directory = Lock(recover: false, token) ?? throw Error();
            Clear(directory);
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                long length = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long limit = source.Database.Length + (source.Wal?.Length ?? 0);
                try
                {
                    Prepare(limit);
                    await RunAsync(source, bytes =>
                    {
                        if (length == 0)
                        {
                            send(SnapshotWire.SqliteMagic, token);
                            send(SnapshotWire.SqlitePin(policyHash, source.Id), token);
                        }
                        length = checked(length + bytes.Length);
                        if (length > limit)
                        {
                            throw Error();
                        }
                        hash.AppendData(bytes);
                        Span<byte> size = stackalloc byte[sizeof(int)];
                        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
                        send(size, token);
                        send(bytes, token);
                    }, token).ConfigureAwait(false);
                }
                finally
                {
                    Clear(directory);
                }
                token.ThrowIfCancellationRequested();
                if (length < 512)
                {
                    throw Error();
                }
                // A failed copy, truncated transfer or failed cleanup must never get a receipt.
                byte[] receipt = new byte[sizeof(int) + sizeof(long) + SHA256.HashSizeInBytes];
                BinaryPrimitives.WriteInt64BigEndian(receipt.AsSpan(sizeof(int)), length);
                hash.GetHashAndReset().CopyTo(receipt, sizeof(int) + sizeof(long));
                send(receipt, token);
            }
        }
        finally
        {
            foreach (var source in sources)
            {
                source.Dispose();
            }
        }
    }

    private static void Probe(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            RunAsync(null, null, limit.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Error(SnapshotStatus.TimedOut);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            throw Error(SnapshotStatus.SqliteUnavailable);
        }
    }

    private static async Task RunAsync(Source? source, Action<ReadOnlySpan<byte>>? output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var python = Native.ResolvePath("/usr/bin/python3");
        if (!Native.IsRoot || !DbFinder.WorkspaceTool(python, MountTable.Read()))
        {
            throw Error(SnapshotStatus.SqliteUnavailable);
        }
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = source is null ? "/" : Home,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-I", "-S", "-B", "-c", WorkerCode },
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C.UTF-8";
        start.Environment["PATH"] = "/usr/bin:/bin";
        if (source is not null)
        {
            start.ArgumentList.Add(source.Database.Length.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add((source.Wal?.Length ?? 0).ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }

        using var child = Process.Start(start) ?? throw Error(SnapshotStatus.SqliteUnavailable);
        void Stop()
        {
            try
            {
                child.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already exited, or disposed while cancelling.
            }
        }
        using var cancel = token.Register(Stop);
        // Diagnostics may contain sensitive details. Never relay them to the caller.
        var diagnostics = child.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        try
        {
            // The worker never writes stdout until it has received EOF and checked its result.
            if (source is not null)
            {
                var input = child.StandardInput.BaseStream;
                await source.Database.CopyToAsync(input, token).ConfigureAwait(false);
                if (source.Wal is not null)
                {
                    await source.Wal.CopyToAsync(input, token).ConfigureAwait(false);
                }
            }
            child.StandardInput.Close();
            byte[] buffer = new byte[SnapshotWire.BlockLimit];
            int count;
            while ((count = await child.StandardOutput.BaseStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                token.ThrowIfCancellationRequested();
                output?.Invoke(buffer.AsSpan(0, count));
            }
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (child.ExitCode != 0)
            {
                throw Error();
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                Stop();
            }
            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            await diagnostics.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        }
    }
}
