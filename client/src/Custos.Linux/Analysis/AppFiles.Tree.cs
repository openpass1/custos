using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

internal sealed partial class AppFiles
{
    private const uint Symlink = 0xa000;

    // For reviewed, reproducible code that will come from the distribution on restore.
    // Includes hidden entries, empty directories, link text and regular-file contents.
    // No directory entry is followed, even if replaced while the digest is being computed.
    internal string TreeDigest(string directory)
    {
        Validate(directory, pattern: false);
        using var root = OpenDirectory(directory) ?? throw new IOException();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int remaining = 32_768;
        long bytesLeft = 1024L * 1024 * 1024;
        byte[] buffer = new byte[128 * 1024];
        Visit(root, directory, 0);
        return Convert.ToHexString(hash.GetHashAndReset());

        void Visit(SafeFileHandle parent, string path, int depth)
        {
            if (depth > 32)
            {
                throw new IOException();
            }
            var entries = opendir(Descriptor(parent, "fd"));
            if (entries == 0)
            {
                throw new IOException();
            }
            var names = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                while (NextName(entries) is { } name)
                {
                    token.ThrowIfCancellationRequested();
                    if (name is not ("." or "..") && (--remaining < 0 || !names.Add(name)))
                    {
                        throw new IOException();
                    }
                }
            }
            finally
            {
                _ = closedir(entries);
            }
            foreach (string name in names)
            {
                token.ThrowIfCancellationRequested();
                string child = Path.Combine(path, name);
                using var item = Pin(parent, child, out uint kind, allowLinkMetadata: true) ?? throw new IOException();
                hash.AppendData(Utf8.GetBytes(child[(directory.Length + 1)..]));
                hash.AppendData("\0"u8);
                switch (kind)
                {
                    case Folder:
                        hash.AppendData("D"u8);
                        Visit(item, child, depth + 1);
                        break;
                    case Symlink:
                        // readlinkat with an empty path reads the pinned link itself, never its target.
                        nint size = readlinkat(item, "", buffer, 4096);
                        if (size <= 0 || size >= 4096)
                        {
                            throw new IOException();
                        }
                        hash.AppendData("L"u8);
                        hash.AppendData(buffer, 0, (int)size);
                        hash.AppendData("\0"u8);
                        break;
                    case Regular:
                        hash.AppendData("F"u8);
                        using (var stream = Native.OpenRegularFile(item, buffer.Length))
                        {
                            long left = stream.Length;
                            if ((bytesLeft -= left) < 0)
                            {
                                throw new IOException();
                            }
                            while (left > 0)
                            {
                                token.ThrowIfCancellationRequested();
                                int count = (int)Math.Min(buffer.Length, left);
                                stream.ReadExactly(buffer, 0, count);
                                content.AppendData(buffer, 0, count);
                                left -= count;
                            }
                            if (stream.ReadByte() != -1)
                            {
                                throw new IOException();
                            }
                        }
                        hash.AppendData(content.GetHashAndReset());
                        break;
                    default:
                        throw new IOException();
                }
            }
        }
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint readlinkat(SafeFileHandle directory, string path, [Out] byte[] buffer, nuint count);
}
