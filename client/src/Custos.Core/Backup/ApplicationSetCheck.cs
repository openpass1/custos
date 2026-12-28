using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>Read-only verification of one local Linux application set. No other destination, live source,
/// database or credentials are consulted. Cancellation propagates to the caller.</summary>
public static class ApplicationSetCheck
{
    /// <summary>Checks internal consistency only. A replacement of both data and manifest requires the trusted overload.</summary>
    public static string Check(string directory, string taskId, ApplicationReference expected, CancellationToken token) =>
        CheckCore(directory, taskId, expected, null, token, out _);

    /// <summary>Also binds the exact manifest to the digest from the agent's independent local record.</summary>
    public static string Check(string directory, string taskId, ApplicationReference expected, string manifestSha256, CancellationToken token) =>
        CheckCore(directory, taskId, expected, manifestSha256 ?? string.Empty, token, out _);

    /// <summary>Return the checked header and file list together. A restore must never reopen a replaceable manifest.</summary>
    internal static (SetManifestHeader Header, List<ManifestFile> Files) ReadForRestore(StoredSet set, string digest, CancellationToken token)
    {
        if (set.Storage != SetStorage.Folder || set.Header.Application is not { } application
            || CheckCore(set.Location, set.Header.TaskId, application, digest, token, out var verified) != "verified"
            || verified.Header.RunId != set.Header.RunId)
        {
            throw new InvalidDataException(Messages.RestoreReceiptMismatch);
        }

        return verified;
    }

    internal static bool Supported(ApplicationReference? reference) => ApplicationPolicy.IsLogical(reference);

    private static string CheckCore(string directory, string taskId, ApplicationReference expected, string? digest, CancellationToken token,
        out (SetManifestHeader Header, List<ManifestFile> Files) verified)
    {
        verified = default;
        token.ThrowIfCancellationRequested();
        if (CustosEdition.IsLegacy || !OperatingSystem.IsLinux() || !Supported(expected) || string.IsNullOrEmpty(taskId)
            || !Path.IsPathFullyQualified(directory) || digest is not null && (digest.Length != 64 || !digest.All(Uri.IsHexDigit)))
        {
            return "unknown";
        }

        try
        {
            string root = Path.TrimEndingDirectorySeparator(directory);
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
                {
                    return "incomplete";
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return "missing";
            }

            ApplicationFiles.RequireDirectory(root);
            if (File.Exists(Path.Combine(root, UnfinishedMarker.FileName)))
            {
                return "incomplete";
            }

            // Parse the same bytes whose digest was checked. Bound allocations for untrusted or corrupted input.
            using var file = ApplicationFiles.Open(Path.Combine(root, SetManifest.FileName));
            const int untrustedLimit = 64 * 1024 * 1024;
            long length = file.Length;
            if (length > untrustedLimit)
            {
                if (digest is null || length > Array.MaxLength)
                {
                    return "unknown";
                }
                if (!Matches(file, length, digest, null, new byte[128 * 1024], null, token))
                {
                    return "mismatch";
                }
                file.Position = 0;
            }

            byte[] data = new byte[checked((int)length)];
            for (int offset = 0; offset < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(data, offset, Math.Min(data.Length - offset, 128 * 1024));
                if (read == 0)
                {
                    return "incomplete";
                }
                offset += read;
            }
            if (file.ReadByte() >= 0)
            {
                return "incomplete";
            }
            if (digest is not null && !string.Equals(Convert.ToHexString(SHA256.HashData(data)), digest, StringComparison.OrdinalIgnoreCase))
            {
                return "mismatch";
            }

            using var manifest = new MemoryStream(data, writable: false);
            var header = SetManifest.ReadHeader(manifest);
            if (!Supported(header.Application))
            {
                return "unknown";
            }
            if (header.TaskId != taskId || header.Application != (expected with { CredentialId = null })
                || header.SetName != Path.GetFileName(root))
            {
                return "mismatch";
            }

#if CUSTOS_LEGACY
            using var document = JsonDocument.Parse(data); // No application runs on Legacy, which targets System.Text.Json 8.
#else
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
#endif
            var files = SetManifest.ParseFiles(document.RootElement);
            if (!Complete(root, header, files, null, token))
            {
                return "incomplete";
            }
            verified = (header, files);
            return "verified";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
            or FormatException or InvalidOperationException or OverflowException or JsonException or KeyNotFoundException)
        {
            return "incomplete";
        }
    }

    /// <summary>At publication the file list and hashes come directly from the writer. Later they come from the pinned manifest.</summary>
    internal static bool Complete(string root, SetManifestHeader header, IEnumerable<ManifestFile> files, PauseGate? pause, CancellationToken token)
    {
        if (!Supported(header.Application) || header.BackupType != BackupTypes.Full || header.Status != RunStatuses.Success || header.InPlace
            || !header.HasUnixPaths || header.ParentFullRunId is not null || header.ParentFullSetName is not null
            || header.PreviousRunId is not null || header.SourceKind is not null || header.Remote is not null
            || string.IsNullOrEmpty(header.RunId) || header.Sources.Count == 0 || header.Databases.Count != 2)
        {
            return false;
        }

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in header.Sources)
        {
            if (string.IsNullOrEmpty(source.Id) || !Path.IsPathFullyQualified(source.Path)
                || !SetManifest.IsSafeMappedPath(source.Target, unix: true) || source.Target.Contains('/')
                || source.Target == DbTools.SetFolder || !targets.Add(source.Target))
            {
                return false;
            }
        }

        var database = header.Databases.Find(d => !d.IsUsers);
        var users = header.Databases.Find(d => d.IsUsers);
        if (database is null || users is null || string.IsNullOrWhiteSpace(database.Name)
            || string.IsNullOrEmpty(database.Server) || database.Server != users.Server
            || !DbEngines.IsSqlDump(database.Engine) || database.Engine != users.Engine)
        {
            return false;
        }

        string folder = $"{DbTools.SetFolder}/{database.Engine}/";
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
        if (database.File != folder + DbTools.FileName(database.Name, used) + ".sql"
            || users.File != folder + DbTools.UsersFileStem + ".sql")
        {
            return false;
        }

        byte[] buffer = new byte[128 * 1024];
        long bytes = 0, count = 0;
        foreach (var dump in header.Databases)
        {
            token.ThrowIfCancellationRequested();
            if (dump.Ok != true || dump.Error is not null || dump.Bytes is not > 0 || dump.File is null
                || !SetManifest.IsSafeMappedPath(dump.File, unix: true))
            {
                return false;
            }
            using var stream = ApplicationFiles.Open(Path.Combine(root, dump.File));
            if (!Matches(stream, dump.Bytes.Value, dump.Sha256, dump.Engine, buffer, pause, token))
            {
                return false;
            }
            bytes = checked(bytes + dump.Bytes.Value);
        }

        var pending = new HashSet<string>(targets, StringComparer.Ordinal);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string location = file.PhysicalPath ?? file.Path;
            int slash = file.Path.IndexOf('/');
            if (!file.InSet || file.Posix is not null || file.PathBase64 is not null
                || !SetManifest.IsSafeMappedPath(location, unix: true) || !SetManifest.IsSafeMappedPath(file.Path, unix: true)
                || !targets.Contains(slash < 0 ? file.Path : file.Path[..slash])
                || location.StartsWith(DbTools.SetFolder + "/", StringComparison.Ordinal))
            {
                return false;
            }

            pending.Remove(file.Path);
            string path = Path.Combine(root, location);
            if (file.IsDirectory)
            {
                if (file.Size != 0 || file.Sha256 is not null)
                {
                    return false;
                }
                ApplicationFiles.RequireDirectory(path);
                continue;
            }

            using var stream = ApplicationFiles.Open(path);
            if (!Matches(stream, file.Size, file.Sha256, null, buffer, pause, token))
            {
                return false;
            }
            bytes = checked(bytes + file.Size);
            count++;
        }

        return pending.Count == 0 && count > 0 && header.SetFileCount == count
            && header.FileCount == count + header.Databases.Count && header.SetBytes == bytes;
    }

    internal static bool Matches(Stream file, long size, string? sha256, string? engine, byte[] buffer, PauseGate? pause, CancellationToken token)
    {
        if (sha256 is not { Length: 64 } || size < 0 || file.Length != size)
        {
            return false;
        }

        using var hash = new HashingStream { Tail = engine is null ? null : new DumpTail() };
        while (true)
        {
            pause?.WaitWhilePaused(token);
            token.ThrowIfCancellationRequested();
            int read = file.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                return hash.Length == size && string.Equals(hash.Finish(), sha256, StringComparison.OrdinalIgnoreCase)
                    && (engine is null || DumpCheck.HasEndLine(engine, hash.Tail!.Bytes));
            }
            hash.Write(buffer, 0, read);
            if (hash.Length > size)
            {
                return false;
            }
        }
    }
}
