using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Custos.Core.Json;
using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>
/// The first part of <c>custos-set.json</c>, everything except the file list. Enough to know which task a set belongs
/// to and how sets form chains (sections 6.6, 7).
/// </summary>
public sealed class SetManifestHeader
{
    public const string FormatName = "custos-set";
    // Versions before path mapping checked the format name but ignored the version number.
    // A distinct discriminator keeps those readers from treating logical names as storage locations.
    internal const string MappedFormatName = "custos-set-mapped-paths";
    public const int NativePathsVersion = 1;
    public const int MappedPathsVersion = 2;
    // Unix sets use '/' as their only separator. A backslash is an ordinary byte in a Unix name.
    public const int UnixMappedPathsVersion = 3;
    public const int CurrentVersion = UnixMappedPathsVersion;

    public static int MappedVersionForPlatform =>
        CustosEdition.IsMac || CustosEdition.IsLinux ? UnixMappedPathsVersion : MappedPathsVersion;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMappedPaths => FormatVersion is MappedPathsVersion or UnixMappedPathsVersion;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasUnixPaths => FormatVersion == UnixMappedPathsVersion;

    public string Format { get; set; } = FormatName;

    public int FormatVersion { get; set; } = NativePathsVersion;

    /// <summary>A mapped shared folder holds the latest complete state in place, including unchanged files.</summary>
    public bool InPlace { get; set; }

    public string SetName { get; set; } = string.Empty;

    public string TaskId { get; set; } = string.Empty;

    /// <summary>Present only for a complete application plan. No configuration or credentials are embedded.</summary>
    public ApplicationReference? Application { get; set; }

    public string TaskName { get; set; } = string.Empty;

    /// <summary>The run that made the set; also the id of the set.</summary>
    public string RunId { get; set; } = string.Empty;

    public string BackupType { get; set; } = string.Empty;

    /// <summary>For incremental and differential sets: the run id of the full set they build on.</summary>
    public string? ParentFullRunId { get; set; }

    public string? ParentFullSetName { get; set; }

    /// <summary>For a separate incremental set, the exact committed predecessor (full or incremental).
    /// Older manifests did not record this link.</summary>
    public string? PreviousRunId { get; set; }

    public string Computer { get; set; } = string.Empty;

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public string Status { get; set; } = string.Empty;

    /// <summary>A known read or replacement failure, as distinct from a general warning.
    /// Omitted by older writers and when the manifest was written before the failure.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasMissingSourceData { get; set; }

    /// <summary>"ssh" for a set taken from a Linux server (CUSTOS-remote-pull.md 4.4); null for the others.</summary>
    public string? SourceKind { get; set; }

    /// <summary>The Linux server of an "ssh" set and what custos-helper said about it.</summary>
    public ManifestRemote? Remote { get; set; }

    public List<ManifestSource> Sources { get; set; } = [];

    internal bool HasOrdinaryFileSources => Application is null && SourceKind is null && Remote is null && Sources.Count != 0;

    /// <summary>The database dumps of the set (section 6.2), with the users and rights of each server.</summary>
    public List<ManifestDatabase> Databases { get; set; } = [];

    /// <summary>Files of the sources at the time of the run.</summary>
    public long FileCount { get; set; }

    /// <summary>Files stored in this set.</summary>
    public long SetFileCount { get; set; }

    public long SetBytes { get; set; }
}

/// <summary>The Linux server of a set taken through custos-helper (CUSTOS-remote-pull.md 4.4).</summary>
public sealed class ManifestRemote
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; }

    public string User { get; set; } = string.Empty;

    /// <summary>The key of the server the set was taken from, "SHA256:…".</summary>
    public string HostKeySha256 { get; set; } = string.Empty;

    public string HelperVersion { get; set; } = string.Empty;

    /// <summary>The name the server gives itself.</summary>
    public string Hostname { get; set; } = string.Empty;

    public string Os { get; set; } = string.Empty;

    /// <summary>The time of the server at the start of the run (Unix seconds): the next run takes what changed after it.</summary>
    public long ServerNow { get; set; }

    /// <summary>Files changed after this time (Unix seconds) are in the set; 0 = all (a full copy).</summary>
    public long Since { get; set; }

    public string ConfigSha256 { get; set; } = string.Empty;

    /// <summary>For a v2 full set, paths in the tar are relative to this locally approved mount.</summary>
    public string? SnapshotMount { get; set; }

    /// <summary>Receiver-computed hash of the entire tar, including directory and link headers.</summary>
    public string? SnapshotTarSha256 { get; set; }

    public string? SnapshotMethod { get; set; }

    /// <summary>Present only with an extended source permission. Paths are relative to the snapshot mount.</summary>
    public List<string>? SnapshotExcludes { get; set; }

    public int? SnapshotDatabaseCount { get; set; }

    /// <summary>Receiver UTC observation windows, not a claim of a common transaction or server clock.</summary>
    public string? SnapshotWindow { get; set; }

    public string? DatabaseWindow { get; set; }

    /// <summary>The roots of helper.conf: one tar each when restoring.</summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>Free space on the disk of the roots of the server (the smallest), or null.</summary>
    public long? ServerFreeBytes { get; set; }

    /// <summary>Files changed since the last copy, and files deleted since then (when it could be read).</summary>
    public long? FilesChanged { get; set; }

    public long? FilesDeleted { get; set; }
}

/// <summary>A source of the task and the folder it got inside the set ("" = the set folder itself).</summary>
public sealed class ManifestSource
{
    public string Id { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Target { get; set; } = string.Empty;
}

/// <summary>
/// One dump of a set: a database, or the users and rights of its server. A 7z archive packs the manifest before the
/// dumps (7-Zip packs by name, and «custos-set.json» comes before «db/…»), so there a dump may be listed without
/// <see cref="Ok"/>, <see cref="Bytes"/> and <see cref="Sha256"/>: then its own last line tells whether it is complete
/// (a dump that failed ends with <see cref="Custos.Core.Databases.DumpCheck.IncompleteMarker"/>).
/// </summary>
public sealed class ManifestDatabase
{
    /// <summary>One of <see cref="Model.DbEngines"/>.</summary>
    public string Engine { get; set; } = string.Empty;

    /// <summary>The real name of the database; null for the users and rights of the server.</summary>
    public string? Name { get; set; }

    /// <summary>Where the dump lies in the set ("db/mysql/site_db.sql"); null if there is none (the server could
    /// not be reached).</summary>
    public string? File { get; set; }

    /// <summary>The server, "host:port".</summary>
    public string Server { get; set; } = string.Empty;

    public long? Bytes { get; set; }

    public string? Sha256 { get; set; }

    /// <summary>True: complete. False: failed. Null: not known when the manifest was written.</summary>
    public bool? Ok { get; set; }

    public string? Error { get; set; }

    public bool IsUsers => Name is null;

    // A native export is always staged in full, even before an early 7z manifest.
    internal bool HasBinaryContent => Ok == true && string.IsNullOrEmpty(Error) && File is { Length: > 0 }
        && Sha256 is { Length: 64 } && Bytes is > 0;
}

/// <summary>One file of the manifest.</summary>
/// <remarks>In a set from a Linux server (<see cref="SetManifestHeader.SourceKind"/> "ssh") every entry of the server
/// is listed, folders and links included, with its absolute path and <see cref="Posix"/>.</remarks>
public readonly record struct ManifestFile(string Path, long Size, DateTime ModifiedUtc, bool InSet, string? Sha256)
{
    /// <summary>Relative location in this particular set, when the destination required another name.</summary>
    public string? PhysicalPath { get; init; }

    /// <summary>A source directory recorded so its original name and empty directories can be restored.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>A path that is not UTF-8, in base64 (<see cref="Path"/> then shows it with U+FFFD).</summary>
    public string? PathBase64 { get; init; }

    /// <summary>Type, owner and permissions of an entry from a Linux server.</summary>
    public ManifestPosix? Posix { get; init; }
}

/// <summary>What a Linux server tells about an entry besides its size and time.</summary>
/// <param name="Type">The letter of <c>find %y</c>: f, d, l…</param>
/// <param name="Mode">Permissions, octal ("644").</param>
/// <param name="Link">Target of a link, or null.</param>
public sealed record ManifestPosix(string Type, string Mode, long Uid, long Gid, string User, string Group, string? Link, DateTime ChangedUtc);

/// <summary>Writes and reads <c>custos-set.json</c>.</summary>
public static class SetManifest
{
    public const string FileName = "custos-set.json";

    /// <summary>
    /// Letters other than Latin are written as they are (UTF-8), not as <c>\uXXXX</c>: a Cyrillic letter takes 2 bytes
    /// instead of 6 and the file stays readable. The manifest is never put into HTML, so the stricter default encoder
    /// buys nothing here; quotes, backslashes and control characters are still escaped.
    /// </summary>
    private static readonly JavaScriptEncoder TextEncoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

#if CUSTOS_LEGACY
    // System.Text.Json 8 (the legacy edition) cannot choose the line end and writes Environment.NewLine, "\r\n" on
    // Windows: the lines of the list follow it. Any reader takes both.
    private static ReadOnlySpan<byte> EntryIndent => "\r\n    "u8;

    private static JsonWriterOptions HeaderOptions => new() { Indented = true, Encoder = TextEncoder };
#else
    private static ReadOnlySpan<byte> EntryIndent => "\n    "u8;

    // "\n" on every system: the same file from Windows and Linux, and the lines of the list (EntryIndent) match.
    private static JsonWriterOptions HeaderOptions => new() { Indented = true, NewLine = "\n", Encoder = TextEncoder };
#endif

    /// <summary>
    /// The file list comes last, so that the header can be read without the whole list. The header is indented; each
    /// file is one compact line, because a source may hold hundreds of thousands of files and indenting every field
    /// of every file made the list about a quarter larger.
    /// </summary>
    public static void Write(Stream stream, SetManifestHeader header, IEnumerable<ManifestFile> files)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(files);
        if (header.Application is not null && !ApplicationPolicy.IsLogical(header.Application))
        {
            throw new InvalidDataException("Invalid logical application marker.");
        }

        using var writer = new Utf8JsonWriter(stream, HeaderOptions);
        var line = new ArrayBufferWriter<byte>(1024);
        using var lineWriter = new Utf8JsonWriter(line, new JsonWriterOptions { Encoder = TextEncoder });
        writer.WriteStartObject();
        writer.WriteString("format", header.IsMappedPaths ? SetManifestHeader.MappedFormatName : header.Format);
        writer.WriteNumber("format_version", header.FormatVersion);
        if (header.InPlace)
        {
            writer.WriteBoolean("in_place", true);
        }
        writer.WriteString("set_name", header.SetName);
        writer.WriteString("task_id", header.TaskId);
        if (header.Application is { } application)
        {
            writer.WriteStartObject("application");
            writer.WriteString("kind", application.Kind);
            writer.WriteString("plan_id", application.PlanId);
            writer.WriteNumber("version", application.Version);
            if (application.Capture is not null)
            {
                writer.WriteString("capture", application.Capture);
            }
            writer.WriteEndObject();
        }
        writer.WriteString("task_name", header.TaskName);
        writer.WriteString("run_id", header.RunId);
        writer.WriteString("backup_type", header.BackupType);
        WriteNullable(writer, "parent_full_run_id", header.ParentFullRunId);
        WriteNullable(writer, "parent_full_set_name", header.ParentFullSetName);
        if (header.PreviousRunId is not null)
        {
            writer.WriteString("previous_run_id", header.PreviousRunId);
        }
        writer.WriteString("computer", header.Computer);
        writer.WriteString("started_at", UtcTimeConverter.ToText(header.StartedAt));
        writer.WriteString("finished_at", UtcTimeConverter.ToText(header.FinishedAt));
        writer.WriteString("status", header.Status);
        if (header.HasMissingSourceData)
        {
            writer.WriteBoolean("missing_source_data", true);
        }
        if (header.SourceKind is not null)
        {
            writer.WriteString("source_kind", header.SourceKind);
        }

        if (header.Remote is { } remote)
        {
            WriteRemote(writer, remote);
        }

        writer.WriteStartArray("sources");
        foreach (var source in header.Sources)
        {
            writer.WriteStartObject();
            writer.WriteString("id", source.Id);
            writer.WriteString("path", source.Path);
            writer.WriteString("target", source.Target);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (header.Databases.Count > 0)
        {
            writer.WriteStartArray("databases");
            foreach (var database in header.Databases)
            {
                writer.WriteStartObject();
                writer.WriteString("engine", database.Engine);
                if (database.Name is null)
                {
                    writer.WriteBoolean("users", true);
                }
                else
                {
                    writer.WriteString("name", database.Name);
                }

                WriteNullable(writer, "file", database.File);
                writer.WriteString("server", database.Server);
                if (database.Bytes is { } bytes)
                {
                    writer.WriteNumber("bytes", bytes);
                }

                if (database.Sha256 is not null)
                {
                    writer.WriteString("sha256", database.Sha256);
                }

                if (database.Ok is { } ok)
                {
                    writer.WriteBoolean("ok", ok);
                }

                if (database.Error is not null)
                {
                    writer.WriteString("error", database.Error);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteNumber("file_count", header.FileCount);
        writer.WriteNumber("set_file_count", header.SetFileCount);
        writer.WriteNumber("set_bytes", header.SetBytes);
        writer.WriteStartArray("files");
        foreach (var file in files)
        {
            // The indented writer puts raw values one after another, so each line brings its own line break.
            line.ResetWrittenCount();
            line.Write(EntryIndent);
            lineWriter.Reset();
            WriteFile(lineWriter, file);
            lineWriter.Flush();
            writer.WriteRawValue(line.WrittenSpan, skipInputValidation: true);
            if (writer.BytesPending > 64 * 1024)
            {
                writer.Flush();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }

    /// <summary>One entry of the file list, written compactly.</summary>
    private static void WriteFile(Utf8JsonWriter writer, ManifestFile file)
    {
        writer.WriteStartObject();
        if (file.PathBase64 is not null)
        {
            writer.WriteString("path_b64", file.PathBase64);
        }
        else
        {
            writer.WriteString("path", file.Path);
        }

        if (file.PhysicalPath is not null)
        {
            writer.WriteString("physical_path", file.PhysicalPath);
        }

        if (file.IsDirectory)
        {
            writer.WriteBoolean("directory", true);
        }

        writer.WriteNumber("size", file.Size);
        writer.WriteString("modified", Time(file.ModifiedUtc));
        writer.WriteBoolean("in_set", file.InSet);
        if (file.Sha256 is not null)
        {
            writer.WriteString("sha256", file.Sha256);
        }

        if (file.Posix is { } posix)
        {
            writer.WriteString("type", posix.Type);
            writer.WriteString("mode", posix.Mode);
            writer.WriteNumber("uid", posix.Uid);
            writer.WriteNumber("gid", posix.Gid);
            writer.WriteString("user", posix.User);
            writer.WriteString("group", posix.Group);
            if (posix.Link is not null)
            {
                writer.WriteString("link", posix.Link);
            }

            writer.WriteString("ctime", Time(posix.ChangedUtc));
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads the header of a manifest, stopping at the file list.</summary>
    /// <exception cref="InvalidDataException">The file is not a CUSTOS manifest.</exception>
    public static SetManifestHeader ReadHeader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = new byte[64 * 1024];
        int length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (buffer.Length >= 16 * 1024 * 1024)
                {
                    throw new InvalidDataException("The manifest header is too large.");
                }

                Array.Resize(ref buffer, buffer.Length * 2);
            }

            int read = stream.Read(buffer, length, buffer.Length - length);
            length += read;
            bool final = read == 0;
            if (TryParseHeader(buffer.AsSpan(0, length), final, out var header))
            {
                return header;
            }

            if (final)
            {
                throw new InvalidDataException("The manifest ends before its file list.");
            }
        }
    }

    /// <summary>Reads every file entry of a manifest, for checks and restores.</summary>
    public static List<ManifestFile> ReadFiles(Stream stream)
    {
        try
        {
            using var document = JsonDocument.Parse(stream);
            return ParseFiles(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new InvalidDataException("The CUSTOS file list is damaged.", ex);
        }
    }

    internal static List<ManifestFile> ParseFiles(JsonElement root)
    {
        bool mapped = root.TryGetProperty("format", out var format) && format.GetString() == SetManifestHeader.MappedFormatName;
        var result = new List<ManifestFile>();
        if (!root.TryGetProperty("files", out var files))
        {
            return mapped ? throw new InvalidDataException("The mapped file list is missing.") : result;
        }

        bool unix = false;
        if (mapped)
        {
            int version = root.GetProperty("format_version").GetInt32();
            if (version is not (SetManifestHeader.MappedPathsVersion or SetManifestHeader.UnixMappedPathsVersion))
            {
                throw new InvalidDataException("Unsupported CUSTOS set format or version.");
            }
            unix = version == SetManifestHeader.UnixMappedPathsVersion;
        }
        StringComparer nameComparer = unix ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        HashSet<string>? physicalNames = mapped ? new(nameComparer) : null;
        HashSet<string>? logicalNames = mapped ? new(nameComparer) : null;
        foreach (var file in files.EnumerateArray())
        {
            string? base64 = file.TryGetProperty("path_b64", out var raw) ? raw.GetString() : null;
            string path = base64 is not null ? Encoding.UTF8.GetString(Convert.FromBase64String(base64)) : file.GetProperty("path").GetString() ?? string.Empty;
            string? physical = file.TryGetProperty("physical_path", out var physicalPath) ? physicalPath.GetString() : null;
            bool directory = file.TryGetProperty("directory", out var folderEntry) && folderEntry.GetBoolean();
            if (mapped)
            {
                string location = physical ?? path;
                if (base64 is not null || !IsSafeMappedPath(path, unix) || !IsSafeMappedPath(location, unix)
                    || !logicalNames!.Add(unix ? path : Archives.ArchivePaths.ToZip(path))
                    || !physicalNames!.Add(unix ? location : Archives.ArchivePaths.ToZip(location)))
                {
                    throw new InvalidDataException("A mapped manifest contains an invalid or duplicate path: " + path);
                }
            }
            else if (physical is not null || directory)
            {
                throw new InvalidDataException("Mapped entries require a mapped-path manifest.");
            }

            ManifestPosix? posix = null;
            if (file.TryGetProperty("type", out var type))
            {
                posix = new ManifestPosix(
                    type.GetString() ?? string.Empty,
                    file.TryGetProperty("mode", out var mode) ? mode.GetString() ?? string.Empty : string.Empty,
                    file.TryGetProperty("uid", out var uid) ? uid.GetInt64() : 0,
                    file.TryGetProperty("gid", out var gid) ? gid.GetInt64() : 0,
                    file.TryGetProperty("user", out var user) ? user.GetString() ?? string.Empty : string.Empty,
                    file.TryGetProperty("group", out var group) ? group.GetString() ?? string.Empty : string.Empty,
                    file.TryGetProperty("link", out var link) ? link.GetString() : null,
                    file.TryGetProperty("ctime", out var ctime) ? ParseUtc(ctime.GetString()!) : default);
            }

            result.Add(new ManifestFile(
                path,
                file.GetProperty("size").GetInt64(),
                ParseUtc(file.GetProperty("modified").GetString()!),
                file.GetProperty("in_set").GetBoolean(),
                file.TryGetProperty("sha256", out var hash) ? hash.GetString() : null)
            {
                PhysicalPath = physical,
                IsDirectory = directory,
                PathBase64 = base64,
                Posix = posix,
            });
        }

        return result;
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> data, bool final, out SetManifestHeader header)
    {
        header = new SetManifestHeader();
        var reader = new Utf8JsonReader(data, isFinalBlock: final, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return final ? throw new InvalidDataException("The manifest is not a JSON object.") : false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                {
                    return Validate(header);
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                string name = reader.GetString()!;
                if (name == "files")
                {
                    return Validate(header);
                }

                if (!reader.Read())
                {
                    return false;
                }

                if (name == "application")
                {
                    if (!JsonDocument.TryParseValue(ref reader, out var document))
                    {
                        return false;
                    }

                    using (document)
                    {
                        var marker = document.RootElement;
                        if (header.Application is not null || marker.ValueKind != JsonValueKind.Object
                            || !marker.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
                            || !marker.TryGetProperty("plan_id", out var id) || id.ValueKind != JsonValueKind.String
                            || !marker.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                            || !version.TryGetInt32(out int number))
                        {
                            throw new InvalidDataException("Invalid application marker.");
                        }
                        // A v1 marker has exactly three fields. Never silently drop a capture
                        // discriminator, a duplicate field or a local credential reference.
                        bool explicitCapture = marker.TryGetProperty("capture", out var capture);
                        if (marker.EnumerateObject().Count() != (explicitCapture ? 4 : 3)
                            || explicitCapture && capture.ValueKind != JsonValueKind.String)
                        {
                            throw new InvalidDataException("Invalid application marker.");
                        }
                        header.Application = new ApplicationReference(kind.GetString()!, id.GetString()!, number)
                        {
                            Capture = explicitCapture ? capture.GetString() : null,
                        };
                        if (!ApplicationPolicy.IsLogical(header.Application))
                        {
                            throw new InvalidDataException("Invalid logical application marker.");
                        }
                    }
                    continue;
                }

                if (name == "sources")
                {
                    if (!ReadSources(ref reader, header.Sources))
                    {
                        return false;
                    }

                    continue;
                }

                if (name == "databases")
                {
                    if (!ReadDatabases(ref reader, header.Databases))
                    {
                        return false;
                    }

                    continue;
                }

                if (name == "remote" && reader.TokenType == JsonTokenType.StartObject)
                {
                    header.Remote = new ManifestRemote();
                    if (!ReadRemote(ref reader, header.Remote))
                    {
                        return false;
                    }

                    continue;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    if (!reader.TrySkip())
                    {
                        return false;
                    }

                    continue;
                }

                Assign(header, name, ref reader);
            }

            return final ? throw new InvalidDataException("The manifest is incomplete.") : false;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The manifest is not valid JSON: " + ex.Message, ex);
        }
    }

    private static bool ReadSources(ref Utf8JsonReader reader, List<ManifestSource> sources)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            return reader.TrySkip();
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                continue;
            }

            var source = new ManifestSource();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string property = reader.GetString()!;
                if (!reader.Read())
                {
                    return false;
                }

                string value = reader.TokenType == JsonTokenType.String ? reader.GetString()! : string.Empty;
                switch (property)
                {
                    case "id": source.Id = value; break;
                    case "path": source.Path = value; break;
                    case "target": source.Target = value; break;
                }
            }

            sources.Add(source);
        }

        return false;
    }

    private static bool ReadDatabases(ref Utf8JsonReader reader, List<ManifestDatabase> databases)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            return reader.TrySkip();
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                continue;
            }

            var database = new ManifestDatabase();
            bool users = false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string property = reader.GetString()!;
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    if (!reader.TrySkip())
                    {
                        return false;
                    }

                    continue;
                }

                string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                bool? flag = reader.TokenType switch { JsonTokenType.True => true, JsonTokenType.False => false, _ => null };
                switch (property)
                {
                    case "engine": database.Engine = text ?? string.Empty; break;
                    case "name": database.Name = text; break;
                    case "users": users = flag == true; break;
                    case "file": database.File = string.IsNullOrEmpty(text) ? null : text; break;
                    case "server": database.Server = text ?? string.Empty; break;
                    case "bytes": database.Bytes = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : null; break;
                    case "sha256": database.Sha256 = text; break;
                    case "ok": database.Ok = flag; break;
                    case "error": database.Error = text; break;
                }
            }

            if (users)
            {
                database.Name = null;
            }

            if (database.Name is not null || users)
            {
                databases.Add(database);
            }
        }

        return false;
    }

    private static void Assign(SetManifestHeader header, string name, ref Utf8JsonReader reader)
    {
        string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        long number = reader.TokenType == JsonTokenType.Number ? reader.GetInt64() : 0;
        switch (name)
        {
            case "format": header.Format = text ?? string.Empty; break;
            case "format_version": header.FormatVersion = (int)number; break;
            case "in_place": header.InPlace = reader.TokenType == JsonTokenType.True; break;
            case "set_name": header.SetName = text ?? string.Empty; break;
            case "task_id": header.TaskId = text ?? string.Empty; break;
            case "task_name": header.TaskName = text ?? string.Empty; break;
            case "run_id": header.RunId = text ?? string.Empty; break;
            case "backup_type": header.BackupType = text ?? string.Empty; break;
            case "parent_full_run_id": header.ParentFullRunId = text; break;
            case "parent_full_set_name": header.ParentFullSetName = text; break;
            case "previous_run_id": header.PreviousRunId = text ?? string.Empty; break;
            case "computer": header.Computer = text ?? string.Empty; break;
            case "started_at": header.StartedAt = ParseTime(text); break;
            case "finished_at": header.FinishedAt = ParseTime(text); break;
            case "status": header.Status = text ?? string.Empty; break;
            case "missing_source_data": header.HasMissingSourceData = reader.TokenType == JsonTokenType.True; break;
            case "source_kind": header.SourceKind = text; break;
            case "file_count": header.FileCount = number; break;
            case "set_file_count": header.SetFileCount = number; break;
            case "set_bytes": header.SetBytes = number; break;
        }
    }

    private static void WriteRemote(Utf8JsonWriter writer, ManifestRemote remote)
    {
        writer.WriteStartObject("remote");
        writer.WriteString("host", remote.Host);
        writer.WriteNumber("port", remote.Port);
        writer.WriteString("user", remote.User);
        writer.WriteString("host_key_sha256", remote.HostKeySha256);
        writer.WriteString("helper_version", remote.HelperVersion);
        writer.WriteString("hostname", remote.Hostname);
        writer.WriteString("os", remote.Os);
        writer.WriteNumber("server_now", remote.ServerNow);
        writer.WriteNumber("since", remote.Since);
        writer.WriteString("config_sha256", remote.ConfigSha256);
        if (remote.SnapshotMount is { } mount)
        {
            writer.WriteString("snapshot_mount", mount);
            if (remote.SnapshotTarSha256 is { } digest)
            {
                writer.WriteString("snapshot_tar_sha256", digest);
            }
            if (remote.SnapshotMethod is { } method)
            {
                writer.WriteString("snapshot_method", method);
            }
            if (remote.SnapshotExcludes is { } masks)
            {
                writer.WriteStartArray("snapshot_excludes");
                foreach (string mask in masks)
                {
                    writer.WriteStringValue(mask);
                }
                writer.WriteEndArray();
                writer.WriteNumber("snapshot_database_count", remote.SnapshotDatabaseCount ?? 0);
                if (remote.SnapshotWindow is not null)
                {
                    writer.WriteString("snapshot_window", remote.SnapshotWindow);
                }
                if (remote.DatabaseWindow is not null)
                {
                    writer.WriteString("database_window", remote.DatabaseWindow);
                }
            }
        }
        writer.WriteStartArray("roots");
        foreach (string root in remote.Roots)
        {
            writer.WriteStringValue(root);
        }

        writer.WriteEndArray();
        if (remote.ServerFreeBytes is { } free)
        {
            writer.WriteNumber("server_free_bytes", free);
        }

        if (remote.FilesChanged is { } changed)
        {
            writer.WriteNumber("files_changed", changed);
        }

        if (remote.FilesDeleted is { } deleted)
        {
            writer.WriteNumber("files_deleted", deleted);
        }

        writer.WriteEndObject();
    }

    private static bool ReadRemote(ref Utf8JsonReader reader, ManifestRemote remote)
    {
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            string property = reader.GetString()!;
            if (!reader.Read())
            {
                return false;
            }

            if (property == "snapshot_window" && (remote.SnapshotWindow is not null || reader.TokenType != JsonTokenType.String)
                || property == "database_window" && (remote.DatabaseWindow is not null || reader.TokenType != JsonTokenType.String)
                || property == "snapshot_database_count" && reader.TokenType != JsonTokenType.Number)
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
            if (property == "snapshot_excludes")
            {
                if (reader.TokenType != JsonTokenType.StartArray || remote.SnapshotExcludes is not null)
                {
                    throw new InvalidDataException(Messages.SnapshotReplayFailed);
                }
                var masks = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.String || masks.Count >= 64
                        || reader.GetString() is not { Length: > 0 and <= 1024 } mask)
                    {
                        throw new InvalidDataException(Messages.SnapshotReplayFailed);
                    }
                    masks.Add(mask);
                }
                if (reader.TokenType != JsonTokenType.EndArray)
                {
                    return false;
                }
                remote.SnapshotExcludes = masks;
                continue;
            }

            if (property == "roots" && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        remote.Roots.Add(reader.GetString()!);
                    }
                }

                if (reader.TokenType != JsonTokenType.EndArray)
                {
                    return false;
                }

                continue;
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                if (!reader.TrySkip())
                {
                    return false;
                }

                continue;
            }

            string text = reader.TokenType == JsonTokenType.String ? reader.GetString()! : string.Empty;
            long? number = reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long value) ? value : null;
            switch (property)
            {
                case "host": remote.Host = text; break;
                case "port": remote.Port = (int)(number ?? 0); break;
                case "user": remote.User = text; break;
                case "host_key_sha256": remote.HostKeySha256 = text; break;
                case "helper_version": remote.HelperVersion = text; break;
                case "hostname": remote.Hostname = text; break;
                case "os": remote.Os = text; break;
                case "server_now": remote.ServerNow = number ?? 0; break;
                case "since": remote.Since = number ?? 0; break;
                case "config_sha256": remote.ConfigSha256 = text; break;
                case "snapshot_mount": remote.SnapshotMount = text; break;
                case "snapshot_window": remote.SnapshotWindow = text; break;
                case "database_window": remote.DatabaseWindow = text; break;
                case "snapshot_database_count":
                    if (remote.SnapshotDatabaseCount is not null || number is not (>= 0 and <= 64))
                    {
                        throw new InvalidDataException(Messages.SnapshotReplayFailed);
                    }
                    remote.SnapshotDatabaseCount = (int)number.Value;
                    break;
                case "snapshot_tar_sha256": remote.SnapshotTarSha256 = text; break;
                case "snapshot_method": remote.SnapshotMethod = text; break;
                case "server_free_bytes": remote.ServerFreeBytes = number; break;
                case "files_changed": remote.FilesChanged = number; break;
                case "files_deleted": remote.FilesDeleted = number; break;
            }
        }

        return false;
    }

    private static string Time(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static DateTimeOffset ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value.ToUniversalTime() : default;

    private static bool Validate(SetManifestHeader header)
    {
        if (header.RunId.Length == 0 || header.TaskId.Length == 0)
        {
            throw new InvalidDataException("The file is not a CUSTOS set manifest.");
        }

        return (header.Format, header.FormatVersion) switch
        {
            (SetManifestHeader.FormatName, SetManifestHeader.NativePathsVersion) when !header.InPlace => true,
            (SetManifestHeader.MappedFormatName, SetManifestHeader.MappedPathsVersion or SetManifestHeader.UnixMappedPathsVersion) when header.SourceKind is null => true,
            _ => throw new InvalidDataException("Unsupported CUSTOS set format or version."),
        };
    }

    internal static bool IsSafeMappedPath(string path, bool unix = false)
    {
        if (unix)
        {
            return path.Length > 0 && !path.Contains('\0') && path.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));
        }

        if (path.Length == 0 || path[0] is '/' or '\\' || !Archives.ArchivePaths.IsSafeRelative(path))
        {
            return false;
        }

        // Win32 also recognizes names such as ".. " after trimming dots and spaces.
        return Archives.ArchivePaths.ToZip(path).Split('/').All(part => !part.EndsWith(' ') && !part.EndsWith('.'));
    }

    /// <summary>A mapped relative name cannot redirect I/O through a link in an existing local tree.</summary>
    internal static void CheckLocalPath(string root, string location)
    {
        string relative = Path.GetRelativePath(root, location);
        if (relative == ".")
        {
            return;
        }

        if (!IsSafeMappedPath(relative, unix: Path.DirectorySeparatorChar == '/'))
        {
            throw new IOException(Messages.Format(Messages.RestoreNoPlace, location));
        }

        string current = root;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException(Messages.Format(Messages.RestorePathLink, current));
                }
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
        }
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    /// <summary>Lower-case hex, as in the manifests.</summary>
    public static string ToHex(ReadOnlySpan<byte> hash)
    {
        var builder = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}
