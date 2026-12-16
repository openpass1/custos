#if !CUSTOS_LEGACY
using System.Formats.Tar;
#endif

namespace Custos.Core.Remote;

/// <summary>Exercises the installed, sandboxed reader under the calling account, using only local test data.</summary>
public static class SnapshotParserHealth
{
    /// <summary>Returns false if the reader cannot prove isolation and process a small known archive.</summary>
    public static bool Check(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if CUSTOS_LEGACY
        return false;
#else
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var archive = new MemoryStream();
            using var payload = new MemoryStream("ok"u8.ToArray(), writable: false);
            using (var writer = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
            {
                writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "probe/"));
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "probe/item") { DataStream = payload });
            }

            using var parser = new IsolatedTarParser(null, "probe", timeout.Token);
            parser.Write(archive.GetBuffer().AsSpan(0, checked((int)archive.Length)));
            parser.Complete();
            timeout.Token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
#endif
    }
}
