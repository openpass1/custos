using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Custos.Core.Model;

namespace Custos.Core.Templates;

/// <summary>Version 1 of the portable description. Reading or rendering it never opens any named resource.</summary>
public static class TemplateDocument
{
    public const int MaxBytes = 64 * 1024;
    public const int MaxInputs = 32;
    public const int MaxMasks = 128;
    private const string Kind = "custos.backup-template";
    private static readonly JsonWriterOptions ReviewOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>Readable UTF-8 for the author. Pass these exact bytes to the signer after confirmation.</summary>
    public static byte[] WriteForReview(TemplateDefinition definition) => Encode(definition, ReviewOptions);

    /// <summary>Compact UTF-8, subject to the same validation rules.</summary>
    public static byte[] Write(TemplateDefinition definition) =>
        Encode(definition, new JsonWriterOptions { Encoder = ReviewOptions.Encoder });

    private static byte[] Encode(TemplateDefinition definition, JsonWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Validate(definition);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", Kind);
            writer.WriteNumber("schema", 1);
            writer.WriteString("id", definition.Id);
            writer.WriteNumber("revision", definition.Revision);
            writer.WriteString("title", definition.Title);
            writer.WriteString("minimumClient", definition.MinimumClient);
            WriteList(writer, "requires", Requirements(definition));
            writer.WriteStartArray("sources");
            foreach (var source in definition.Sources)
            {
                writer.WriteStartObject();
                writer.WriteString("slot", source.Slot);
                writer.WriteString("kind", source.Kind);
                writer.WriteBoolean("recursive", source.Recursive);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("databases");
            foreach (var database in definition.Databases)
            {
                writer.WriteStartObject();
                writer.WriteString("slot", database.Slot);
                writer.WriteString("engine", database.Engine);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            var filters = definition.Filters;
            writer.WriteStartObject("filters");
            WriteList(writer, "include", filters.Include);
            WriteList(writer, "exclude", filters.Exclude);
            WriteList(writer, "excludeDirs", filters.ExcludeDirs);
            writer.WriteBoolean("skipHidden", filters.SkipHidden);
            writer.WriteBoolean("skipSystem", filters.SkipSystem);
            writer.WriteBoolean("skipTemp", filters.SkipTemp);
            writer.WriteEndObject();
            writer.WriteString("consistency", definition.Consistency);
            WriteList(writer, "restore", definition.RestoreSteps);
            writer.WriteEndObject();
        }
        if (buffer.Length > MaxBytes)
        {
            throw new TemplateException("template_too_large");
        }
        return buffer.ToArray();
    }

    /// <summary>Parse an untrusted, unsigned document. Only TemplatePackage can establish signature and publisher.</summary>
    public static TemplateDefinition Read(byte[] source)
    {
        if (source is not { Length: > 0 and <= MaxBytes } || source.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            throw Invalid();
        }

        try
        {
            using var json = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 5 });
            var root = Object(json.RootElement, 12);
            if (Text(root, "kind") != Kind || root.GetProperty("schema").GetInt32() != 1)
            {
                throw new TemplateException("unsupported_schema");
            }
            string id = Text(root, "id");
            if (!Guid.TryParseExact(id, "D", out var guid) || guid.ToString("D") != id)
            {
                throw Invalid();
            }
            var sources = List(root, "sources", MaxInputs, item =>
            {
                Object(item, 3);
                return new TemplateSource(Text(item, "slot"), Text(item, "kind"), item.GetProperty("recursive").GetBoolean());
            });
            var databases = List(root, "databases", MaxInputs, item =>
            {
                Object(item, 2);
                return new TemplateDatabase(Text(item, "slot"), Text(item, "engine"));
            });
            var filters = Object(root.GetProperty("filters"), 6);
            var definition = new TemplateDefinition(guid, root.GetProperty("revision").GetInt32(), Text(root, "title"),
                Text(root, "minimumClient"), sources, databases,
                new TemplateFilters(Strings(filters, "include", MaxMasks), Strings(filters, "exclude", MaxMasks),
                    Strings(filters, "excludeDirs", MaxMasks), filters.GetProperty("skipHidden").GetBoolean(),
                    filters.GetProperty("skipSystem").GetBoolean(), filters.GetProperty("skipTemp").GetBoolean()),
                Text(root, "consistency"), Strings(root, "restore", 3));
            Validate(definition);
            var required = Strings(root, "requires", MaxInputs + 3);
            var expected = Requirements(definition);
            if (expected.Count != required.Count || !expected.SetEquals(required))
            {
                throw new TemplateException("unsupported_capability");
            }
            return definition;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException)
        {
            throw Invalid();
        }
    }

    private static TemplateException Invalid() => new("invalid_template");

    // Every field is mandatory and read explicitly. Counting all entries, including repeated
    // keys, excludes duplicates and extensions even on the Legacy JSON reader.
    private static JsonElement Object(JsonElement item, int count) =>
        item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == count ? item : throw Invalid();

    private static string Text(JsonElement item, string name) => item.GetProperty(name).GetString() ?? throw Invalid();

    private static ImmutableList<T> List<T>(JsonElement item, string name, int maximum, Func<JsonElement, T> parse)
    {
        var list = item.GetProperty(name);
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > maximum)
        {
            throw Invalid();
        }
        return list.EnumerateArray().Select(parse).ToImmutableList();
    }

    private static ImmutableList<string> Strings(JsonElement item, string name, int maximum) =>
        List(item, name, maximum, value => value.GetString() ?? throw Invalid());

    private static void WriteList(Utf8JsonWriter writer, string name, IEnumerable<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }
        writer.WriteEndArray();
    }

    private static SortedSet<string> Requirements(TemplateDefinition definition)
    {
        var required = new SortedSet<string>(StringComparer.Ordinal);
        if (definition.Sources.Count != 0)
        {
            required.Add("files");
        }
        foreach (var db in definition.Databases)
        {
            required.Add("db." + db.Engine);
        }
        if (definition.Consistency == "quiesce")
        {
            required.Add("manual-quiesce");
        }
        var filters = definition.Filters;
        if (filters.Include.Count + filters.Exclude.Count + filters.ExcludeDirs.Count != 0)
        {
            required.Add("masks");
        }
        return required;
    }

    private static void Validate(TemplateDefinition doc)
    {
        if (doc.Id == Guid.Empty || doc.Revision < 1 || doc.Title is not { Length: > 0 and <= 96 }
            || doc.Title != doc.Title.Trim() || !doc.Title.Any(char.IsLetterOrDigit)
            || !doc.Title.All(c => char.IsLetterOrDigit(c) || " -_.,()+".Contains(c, StringComparison.Ordinal)) || !doc.Title.IsNormalized()
            || LooksLocal(doc.Title)
            || doc.MinimumClient is not { Length: > 0 and <= 24 } || !Version.TryParse(doc.MinimumClient, out var minimum)
            || minimum.Major < 2 || minimum.Build < 0 || minimum.Revision >= 0 || minimum.ToString() != doc.MinimumClient
            || doc.Sources is not { Count: <= MaxInputs } || doc.Databases is not { Count: <= MaxInputs }
            || doc.Sources.Count + doc.Databases.Count is 0 or > MaxInputs || doc.Filters is null
            || doc.RestoreSteps is not { Count: >= 2 and <= 3 })
        {
            throw Invalid();
        }

        var slots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in doc.Sources)
        {
            if (source is null || !Slot(source.Slot) || !slots.Add(source.Slot)
                || source.Kind is not (SourceKinds.Folder or SourceKinds.File) || (source.Kind == SourceKinds.File && source.Recursive))
            {
                throw Invalid();
            }
        }
        foreach (var db in doc.Databases)
        {
            if (db is null || !Slot(db.Slot) || !slots.Add(db.Slot))
            {
                throw Invalid();
            }
            if (!DbEngines.LocalEngines.Contains(db.Engine, StringComparer.Ordinal))
            {
                throw new TemplateException("unsupported_capability");
            }
        }

        var filters = doc.Filters;
        if (!Masks(filters.Include) || !Masks(filters.Exclude) || !Masks(filters.ExcludeDirs)
            || filters.Include.Count + filters.Exclude.Count + filters.ExcludeDirs.Count > MaxMasks
            || (doc.Sources.Count == 0 && filters.Include.Count + filters.Exclude.Count + filters.ExcludeDirs.Count != 0))
        {
            throw new TemplateException("invalid_mask");
        }

        bool files = doc.Sources.Count > 0;
        bool databases = doc.Databases.Count > 0;
        string consistency = !databases ? "files" : !files ? "database" : "quiesce";
        string[] steps = !databases ? ["files", "verify"] : !files ? ["database", "verify"] : ["files", "database", "verify"];
        if (doc.Consistency != consistency || !steps.SequenceEqual(doc.RestoreSteps, StringComparer.Ordinal))
        {
            throw Invalid();
        }
    }

    private static bool Slot(string slot) =>
        slot is { Length: > 0 and <= 32 } && slot[0] is >= 'a' and <= 'z'
        && slot.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_') && !LooksLocal(slot);

    // Reject common account and installation identifiers even in manually supplied labels.
    // Public text and masks still need review by the author before signing.
    private static bool LooksLocal(string text)
    {
        if (text.Contains("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        for (int i = 0; i + 32 <= text.Length; ++i)
        {
            if (Guid.TryParseExact(text.AsSpan(i, 32), "N", out _)
                || (i + 36 <= text.Length && Guid.TryParseExact(text.AsSpan(i, 36), "D", out _)))
            {
                return true;
            }
        }
        for (int i = 0; i < text.Length; ++i)
        {
            if (text[i] is not (>= '0' and <= '9'))
            {
                continue;
            }
            int start = i;
            int dots = 0;
            while (i + 1 < text.Length && text[i + 1] is >= '0' and <= '9' or '.')
            {
                if (text[++i] == '.')
                {
                    ++dots;
                }
            }
            var address = text.AsSpan(start, i - start + 1).TrimEnd('.');
            if (dots >= 3 && address.Length is >= 7 and <= 15 && System.Net.IPAddress.TryParse(address, out _))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Masks(IReadOnlyList<string> masks)
    {
        if (masks is not { Count: <= MaxMasks })
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string mask in masks)
        {
            if (mask is not { Length: > 0 and <= 256 } || !seen.Add(mask))
            {
                return false;
            }
            foreach (string part in mask.Split('/'))
            {
                if (part.Length == 0 || part.StartsWith('.') || (part.StartsWith('~') && part != "~$*")
                    || part != part.Trim() || part.EndsWith('.')
                    || part.Any(c => !char.IsLetterOrDigit(c) && !" _-.+~$()*?".Contains(c, StringComparison.Ordinal))
                    || !part.IsNormalized() || LooksLocal(part) || (part.Contains('$', StringComparison.Ordinal) && part != "~$*"))
                {
                    return false;
                }
            }
        }
        return true;
    }
}
