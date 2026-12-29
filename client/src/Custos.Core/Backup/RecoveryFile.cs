using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>Portable evidence kept separately from the backup media. The caller establishes its provenance.</summary>
public static class RecoveryFile
{
    public const string Extension = ".custos-receipt";
    public const int MaxBytes = 512 * 1024;
    public const int MaxSets = 512;
    private const string Kind = "custos.recovery-receipt";

    // The pipe writes base64 into a JsonElement and serializes that element again. A '+' can then
    // take six bytes. ASCII without '>' or '~' never produces '+' in base64. Unicode names round-trip
    // through JSON escapes, leaving over 340 KiB in a 1 MiB request for the local restore settings.
    private static readonly JsonWriterOptions FileOptions = new() { Encoder = JavaScriptEncoder.Create(UnicodeRange.Create(' ', '}')) };

    /// <summary>Open the administrator's local file once and return bounded, canonical bytes for the pipe.</summary>
    public static byte[] ReadLocal(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || BackupEngine.IsNetworkPath(path)
                || !string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid();
            }
            using var input = OperatingSystem.IsLinux() ? ApplicationFiles.Open(path) : OpenLocal(path);
            long length = input.CanSeek ? input.Length : 0;
            if (length is <= 0 or > MaxBytes)
            {
                throw Invalid();
            }
            byte[] data = new byte[(int)length];
            input.ReadExactly(data);
            if (input.ReadByte() != -1)
            {
                throw Invalid();
            }
            return Write(Read(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            throw Invalid();
        }
    }

    private static FileStream OpenLocal(string path)
    {
        string root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':'
            || new DriveInfo(root).DriveType == DriveType.Network
            || path[root.Length..].Split(['/', '\\']).Any(part => !FilePathLimits.IsWindowsCompatibleName(part))))
        {
            throw Invalid();
        }
        SetManifest.CheckLocalPath(root, path);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > MaxBytes
            || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            throw Invalid();
        }
        return file.OpenRead();
    }

    public static RecoveryBundle Read(byte[] content)
    {
        if (content is not { Length: > 0 and <= MaxBytes } || content.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            throw Invalid();
        }
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            Object(root, 3);
            if (Text(root, "kind") != Kind || root.GetProperty("schema").GetInt32() != 1)
            {
                throw Invalid();
            }
            var sets = root.GetProperty("sets");
            if (sets.ValueKind != JsonValueKind.Array || sets.GetArrayLength() is < 1 or > MaxSets)
            {
                throw Invalid();
            }
            var bundle = new RecoveryBundle(1, [.. sets.EnumerateArray().Select(ReadSet)]);
            Validate(bundle);
            return bundle;
        }
        catch (Exception ex) when (Malformed(ex))
        {
            throw Invalid();
        }
    }

    public static byte[] Write(RecoveryBundle bundle)
    {
        using var buffer = new MemoryStream();
        Encode(bundle, buffer);
        return buffer.ToArray();
    }

    /// <summary>Also check the exact encoded size when assembling a chain from independent history rows.</summary>
    public static void Validate(RecoveryBundle bundle) => Encode(bundle, Stream.Null);

    private static void Encode(RecoveryBundle bundle, Stream output)
    {
        if (bundle is not { Schema: 1, Sets.Count: >= 1 and <= MaxSets })
        {
            throw Invalid();
        }
        using var writer = new Utf8JsonWriter(output, FileOptions);
        writer.WriteStartObject();
        writer.WriteString("kind", Kind);
        writer.WriteNumber("schema", bundle.Schema);
        writer.WriteStartArray("sets");
        var runs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        RecoveryReceipt? previous = null;
        foreach (var item in bundle.Sets)
        {
            WriteSet(writer, item);
            if (item.PreviousRunId != previous?.RunId
                || previous is not null && (item.TaskId != previous.TaskId || item.DestinationId != previous.DestinationId)
                || !runs.Add(item.RunId) || !names.Add(item.Storage + "/" + item.SetName)
                || writer.BytesCommitted + writer.BytesPending > MaxBytes)
            {
                throw Invalid();
            }
            previous = item;
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        if (writer.BytesCommitted > MaxBytes)
        {
            throw Invalid();
        }
    }

    // The run database groups independent receipts by destination. Only the portable file is a chain.
    internal static void WriteSet(Utf8JsonWriter writer, RecoveryReceipt item)
    {
        ValidateSet(item);
        writer.WriteStartObject();
        writer.WriteString("task_id", item.TaskId);
        writer.WriteString("run_id", item.RunId);
        writer.WriteString("destination_id", item.DestinationId);
        writer.WriteString("set_name", item.SetName);
        writer.WriteString("storage", item.Storage);
        writer.WriteString("manifest_sha256", item.ManifestSha256);
        writer.WriteString("previous_run_id", item.PreviousRunId);
        writer.WriteEndObject();
    }

    internal static RecoveryReceipt ReadSet(JsonElement item)
    {
        try
        {
            Object(item, 7);
            var set = new RecoveryReceipt(Text(item, "task_id"), Text(item, "run_id"), Text(item, "destination_id"),
                Text(item, "set_name"), Text(item, "storage"), Text(item, "manifest_sha256"),
                item.GetProperty("previous_run_id").GetString());
            ValidateSet(set);
            return set;
        }
        catch (Exception ex) when (Malformed(ex))
        {
            throw Invalid();
        }
    }

    internal static void ValidateSet(RecoveryReceipt set)
    {
        if (set is null || !Identifier(set.TaskId) || !Identifier(set.RunId) || !Identifier(set.DestinationId)
            || set.PreviousRunId is { } parent && (!Identifier(parent) || parent.Equals(set.RunId, StringComparison.OrdinalIgnoreCase))
            || set.Storage is not ("folder" or ArchiveFormats.Zip or ArchiveFormats.SevenZip)
            || set.ManifestSha256 is not { Length: 64 } || !set.ManifestSha256.All(Uri.IsHexDigit)
            || set.SetName is not { Length: > 0 and <= 255 } name || name != name.Trim()
            || !FilePathLimits.IsWindowsCompatibleName(name)
            || name.EnumerateRunes().Any(r => r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r)
                is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
        {
            throw Invalid();
        }
    }

    private static bool Identifier(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Every required property is read by exact name. Counting all entries also rejects duplicate keys.
    private static void Object(JsonElement item, int count)
    {
        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != count)
        {
            throw Invalid();
        }
    }

    private static string Text(JsonElement item, string key) => item.GetProperty(key).GetString() ?? throw Invalid();

    private static bool Malformed(Exception ex) =>
        ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException;

    private static InvalidDataException Invalid() => new(Messages.RecoveryUnverified);
}
