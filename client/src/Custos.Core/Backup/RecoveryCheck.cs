using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>Bind the entire ordinary restore chain to independent receipts before planning any writes.</summary>
internal static class RecoveryCheck
{
    internal const int MaxManifestBytes = 128 * 1024 * 1024;
    private const int MaxChainBytes = 512 * 1024 * 1024;

    internal static List<RecoverySet> Read(IReadOnlyList<StoredSet> chain, ArchiveAccess access, RecoveryBundle receipt,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RecoveryFile.Validate(receipt);
        if (chain.Count != receipt.Sets.Count)
        {
            throw Invalid();
        }

        var result = new List<RecoverySet>(chain.Count);
        Dictionary<string, ManifestFile>? previous = null;
        int remaining = MaxChainBytes;
        try
        {
            for (int i = 0; i < chain.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var set = chain[i];
                var item = receipt.Sets[i];
                Dictionary<string, long>? members = null;
                int limit = Math.Min(remaining, MaxManifestBytes);
                byte[] data = set.Storage switch
                {
                    SetStorage.Folder when item.Storage == "folder" =>
                        ReadFile(set.Location, access.Store, SetManifest.FileName, limit, token),
                    SetStorage.Archive when set.Format == item.Storage && set.Parts.Count != 0 && set.Location == set.Parts[0] =>
                        ReadArchive(set, access, limit, token, out members),
                    _ => throw Invalid(),
                };
                remaining -= data.Length;
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(data)), item.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw Invalid();
                }

                // Both readers see only this private, authenticated snapshot. In particular never use the
                // header cache or reopen a network file to obtain the list after checking the digest.
                using var buffer = new MemoryStream(data, writable: false);
                var header = SetManifest.ReadHeader(buffer);
                CheckHeader(header, set, item, receipt.Sets[0].RunId, i, chain.Count);
                if (set.Storage == SetStorage.Folder)
                {
                    CheckMarker(set.Location, access.Store, header, token);
                }
                var files = ParseFiles(data, header);
                previous = CheckFiles(header, files, members, previous, token);
                result.Add(new RecoverySet(set with { Header = header }, files));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArchiveException or InvalidDataException
            or ArgumentException or FormatException or InvalidOperationException or NotSupportedException or OverflowException
            or JsonException or KeyNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            throw Invalid();
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static void CheckMarker(string folder, DestinationStore store, SetManifestHeader header, CancellationToken token)
    {
        if (!store.FileExists(store.Combine(folder, UnfinishedMarker.FileName)))
        {
            return;
        }
        // WORM may have retained this run's own writing marker after publication. A removal,
        // unrelated write or corrupt marker must not silently authorize recovery.
        byte[] bytes = ReadFile(folder, store, UnfinishedMarker.FileName, 4096, token);
        using var marker = JsonDocument.Parse(bytes);
        var root = marker.RootElement;
        if (root.EnumerateObject().Count() != 4 || root.GetProperty("task_id").GetString() != header.TaskId
            || root.GetProperty("run_id").GetString() != header.RunId || !root.TryGetProperty("since", out _)
            || root.GetProperty("state").GetString() != (header.IsMappedPaths ? UnfinishedMarker.MappedWriting : UnfinishedMarker.Writing))
        {
            throw Invalid();
        }
    }

    private static byte[] ReadFile(string folder, DestinationStore store, string name, int limit, CancellationToken token)
    {
        string path = store.Combine(folder, name);
        if (store is LocalStore local)
        {
            local.Session.Run(() =>
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                {
                    throw Invalid();
                }
                SetManifest.CheckLocalPath(folder, path);
            });
        }
        using var file = store.OpenRead(path);
        long length = file.Length;
        if (length <= 0 || length > limit)
        {
            throw Invalid();
        }
        byte[] data = new byte[(int)length];
        for (int offset = 0; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int read = file.Read(data, offset, Math.Min(data.Length - offset, 128 * 1024));
            if (read == 0)
            {
                throw Invalid();
            }
            offset += read;
        }
        return file.ReadByte() == -1 ? data : throw Invalid();
    }

    // Called again when extracting data from a reopened archive. Names and indexes must still be unambiguous.
    internal static ArchiveEntry ArchiveManifest(IArchiveReader reader, int limit, CancellationToken token,
        out Dictionary<string, long> members)
    {
        members = new(PathNames.Comparer);
        var indexes = new HashSet<int>();
        var paths = new Paths();
        ArchiveEntry? manifest = null;
        foreach (var entry in reader.Entries)
        {
            token.ThrowIfCancellationRequested();
            string key = Name(entry.Path, unix: false);
            paths.Add(key, entry.IsFolder);
            if (entry.HadLeadingSeparator || entry.Index < 0 || !indexes.Add(entry.Index) || entry.Size < 0)
            {
                throw Invalid();
            }
            if (key.Equals(SetManifest.FileName, StringComparison.OrdinalIgnoreCase))
            {
                if (manifest is not null || key != SetManifest.FileName || entry.IsFolder || entry.Size == 0 || entry.Size > limit)
                {
                    throw Invalid();
                }
                manifest = entry;
            }
            else if (!entry.IsFolder)
            {
                members.Add(key, entry.Size);
            }
        }
        paths.CheckParents(token);
        return manifest ?? throw Invalid();
    }

    private static byte[] ReadArchive(StoredSet set, ArchiveAccess access, int limit, CancellationToken token,
        out Dictionary<string, long> members)
    {
        using var reader = access.Open(set);
        var manifest = ArchiveManifest(reader, limit, token, out members);

        // A non-expandable stream also bounds a corrupt archive whose advertised size is smaller than its output.
        byte[] data = new byte[(int)manifest.Size];
        using var buffer = new MemoryStream(data);
        buffer.SetLength(0);
        bool started = false, finished = false;
        reader.Extract([manifest.Index], entry =>
        {
            if (started || entry.Index != manifest.Index)
            {
                throw Invalid();
            }
            started = true;
            return buffer;
        }, (entry, outcome) =>
        {
            if (!started || finished || entry.Index != manifest.Index || outcome != ExtractOutcome.Ok)
            {
                throw Invalid();
            }
            finished = true;
        }, token);
        return finished && buffer.Length == data.Length ? data : throw Invalid();
    }

    private static void CheckHeader(SetManifestHeader header, StoredSet set, RecoveryReceipt item, string full,
        int index, int count)
    {
        bool linked = header.BackupType switch
        {
            BackupTypes.Full => index == 0 && header.ParentFullRunId is null && header.PreviousRunId is null
                && header.ParentFullSetName is null,
            BackupTypes.Differential => index == 1 && count == 2 && header.ParentFullRunId == full && header.PreviousRunId is null,
            BackupTypes.Incremental => index > 0 && header.ParentFullRunId == full && header.PreviousRunId == item.PreviousRunId,
            _ => false,
        };
        if (!linked || header.TaskId != item.TaskId || header.RunId != item.RunId || header.SetName != item.SetName
            || header.InPlace || header.Application is not null || header.SourceKind is not null || header.Remote is not null
            || set.Storage == SetStorage.Archive && header.IsMappedPaths || SetCatalog.IsIncomplete(header))
        {
            throw Invalid();
        }

        // The selected header may have come from a stale archive cache. Compare all serialized fields,
        // including sources, status and database records, then discard it even on a match.
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        SetManifest.Write(expected, set.Header, []);
        SetManifest.Write(actual, header, []);
        if (!expected.GetBuffer().AsSpan(0, (int)expected.Length).SequenceEqual(actual.GetBuffer().AsSpan(0, (int)actual.Length)))
        {
            throw Invalid();
        }
    }

    private static List<ManifestFile> ParseFiles(byte[] data, SetManifestHeader header)
    {
        var options = new JsonDocumentOptions { MaxDepth = 4 };
#if !CUSTOS_LEGACY
        options.AllowDuplicateProperties = false;
#endif
        using var document = JsonDocument.Parse(data, options);
        var root = document.RootElement;
        // ReadHeader stops at the file list. No later property may override or extend what it has seen.
        if (!root.EnumerateObject().Last().NameEquals("files") || root.GetProperty("file_count").GetInt64() != header.FileCount
            || root.GetProperty("set_file_count").GetInt64() != header.SetFileCount || root.GetProperty("set_bytes").GetInt64() != header.SetBytes)
        {
            throw Invalid();
        }
        return SetManifest.ParseFiles(root);
    }

    private static Dictionary<string, ManifestFile> CheckFiles(SetManifestHeader header, List<ManifestFile> files,
        Dictionary<string, long>? members, Dictionary<string, ManifestFile>? previous, CancellationToken token)
    {
        var coverage = new RecoveryCoverage(header);
        var logical = new Paths();
        Paths? physical = header.IsMappedPaths ? new() : null;
        var current = new Dictionary<string, ManifestFile>(PathNames.Comparer);
        foreach (var source in header.Sources)
        {
            if (source.Target.Length != 0)
            {
                _ = Name(source.Target, header.HasUnixPaths);
            }
        }
        if (header.Databases.Count > 0)
        {
            logical.Add(DbTools.SetFolder + "/README.txt", directory: false);
        }
        foreach (var dump in header.Databases)
        {
            string path = Name(dump.File ?? string.Empty, unix: false);
            if (!DbEngines.IsKnown(dump.Engine) || !path.StartsWith(DbTools.SetFolder + "/", StringComparison.Ordinal))
            {
                throw Invalid();
            }
            logical.Add(path, directory: false);
            physical?.Add(path, directory: false);
            CheckMember(members, path, dump.Bytes);
        }
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            coverage.Add(file);
            string key = Name(file.Path, header.HasUnixPaths);
            string path = file.PhysicalPath is null ? key : Name(file.PhysicalPath, header.HasUnixPaths);
            // Only the manifest is a service entry inside archives. Probe and unfinished-marker
            // names are reserved by the plain-folder writer, but are valid user files in a ZIP or 7z.
            string native = path.Replace('/', Path.DirectorySeparatorChar);
            bool reserved = members is null ? FilePathMap.Reserved(native)
                : FilePathMap.StorageNameProblem(native, archive: true, mirror: false, remote: false, ftp: false) is not null;
            if (file.PathBase64 is not null || file.Posix is not null || reserved)
            {
                throw Invalid();
            }
            logical.Add(key, file.IsDirectory);
            physical?.Add(path, file.IsDirectory);
            if (file.IsDirectory)
            {
                continue;
            }
            current.Add(key, file);
            if (file.InSet)
            {
                CheckMember(members, path, file.Size);
            }
            else if (previous is null || !previous.TryGetValue(key, out var inherited) || inherited.Size != file.Size
                || inherited.ModifiedUtc != file.ModifiedUtc
                || !string.Equals(inherited.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid();
            }
        }
        if (!coverage.Complete || members is { Count: > 0 })
        {
            throw Invalid();
        }
        logical.CheckParents(token);
        physical?.CheckParents(token);
        return current;
    }

    private static void CheckMember(Dictionary<string, long>? members, string path, long? size)
    {
        if (members is not null && (!members.Remove(path, out long found) || size != found))
        {
            throw Invalid();
        }
    }

    private static string Name(string path, bool unix)
    {
        if (path.Length > 32767 || path.Contains('\0') || !SetManifest.IsSafeMappedPath(path, unix))
        {
            throw Invalid();
        }
        string key = unix ? path : ArchivePaths.ToZip(path);
        if (OperatingSystem.IsWindows() && !key.Split('/').All(FilePathLimits.IsWindowsCompatibleName))
        {
            throw Invalid();
        }
        return key;
    }

    // Catch aliases and file/parent collisions in either order. Explicit directory entries may
    // coexist with their children, but cannot occur twice.
    private sealed class Paths
    {
        private readonly Dictionary<string, bool> _entries = new(PathNames.Comparer);

        internal void Add(string name, bool directory)
        {
            if (!_entries.TryAdd(name + "/", directory))
            {
                throw Invalid();
            }
        }

        // Sorting with a trailing separator puts each parent directly before its children, without
        // retaining an unbounded number of ever longer substrings for deeply nested archive paths.
        internal void CheckParents(CancellationToken token)
        {
            string[] names = [.. _entries.Keys];
            Array.Sort(names, PathNames.Comparer);
            for (int i = 1; i < names.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (names[i].StartsWith(names[i - 1], PathNames.Comparison) && !_entries[names[i - 1]])
                {
                    throw Invalid();
                }
            }
        }
    }

    private static InvalidDataException Invalid() => new(Messages.RecoveryUnverified);
}
