using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

// Private to one plan/run. No settings, digests or file identities in discovery JSON.
// The SHA binds the accepted plan to the file. The inode and ctime also catch a
// temporary replacement followed by restoration while the copy is in progress.
internal sealed record LocalStorageWitness(string Root, string Config, string? Marker,
    (ulong Inode, long Seconds, uint Nanoseconds) Stamp, string SettingsDigest)
{
    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal void Confirm(CancellationToken token)
    {
        var files = new AppFiles(Root, token);
        if (Marker is not null && !files.HasDirectory(Path.Combine(Root, Marker))
            || files.Read(Config, tracked: true, out var current) is not { } text
            || current != Stamp || Digest(text) != SettingsDigest || files.Incomplete)
        {
            token.ThrowIfCancellationRequested();
            throw new BackupException(LinuxStrings.AppStorageChanged);
        }
    }
}
