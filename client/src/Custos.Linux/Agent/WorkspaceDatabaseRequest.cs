using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

// A database server, executable, socket, SQL statement or credential can never enter via this contract.
// Only the plan operation accepts destinations. Save takes a reference to a private, immutable decision.
internal sealed record WorkspaceDatabaseRequest(string Action, string Actor)
{
    internal string? Instance { get; private set; }
    internal string[] Ids { get; private set; } = [];
    internal string Name { get; private set; } = "";
    internal string[] Destinations { get; private set; } = [];
    internal string Format { get; private set; } = "";
    internal int Hour { get; private set; } = -1;
    internal string? Confirmation { get; private set; }
    internal string? TaskId { get; private set; }

    internal static bool SafeText(string? value, int bytes) => !string.IsNullOrWhiteSpace(value)
        && value == value.Trim() && Encoding.UTF8.GetByteCount(value) <= bytes
        && !value.EnumerateRunes().Any(c => c == Rune.ReplacementChar
            || Rune.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format);

    internal static WorkspaceDatabaseRequest Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new WorkspaceDatabaseException("bad_request");
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in body.EnumerateObject())
        {
            if (!keys.Add(field.Name))
            {
                throw new WorkspaceDatabaseException("bad_request");
            }
        }

        JsonElement Take(string key, JsonValueKind kind) =>
            keys.Remove(key) && body.GetProperty(key).ValueKind == kind
                ? body.GetProperty(key) : throw new WorkspaceDatabaseException("bad_request");

        string Text(string key) => Take(key, JsonValueKind.String).GetString()!;

        string[] List(string key, int max, Func<string, bool> valid)
        {
            var elements = Take(key, JsonValueKind.Array);
            if (elements.GetArrayLength() is 0 || elements.GetArrayLength() > max)
            {
                throw new WorkspaceDatabaseException("bad_request");
            }
            var values = new List<string>();
            foreach (var element in elements.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } value
                    || !valid(value) || values.Contains(value, StringComparer.Ordinal))
                {
                    throw new WorkspaceDatabaseException("bad_request");
                }
                values.Add(value);
            }
            return [.. values];
        }

        var request = new WorkspaceDatabaseRequest(Text("action"), Text("operator_id"));
        if (!WorkspaceDatabasePolicy.IsInstanceId(request.Actor))
        {
            throw new WorkspaceDatabaseException("bad_request");
        }
        switch (request.Action)
        {
            case "discover":
                break;
            case "inspect":
            case "trial":
            case "plan":
                request.Instance = Text("instance_id");
                if (!WorkspaceDatabasePolicy.IsInstanceId(request.Instance))
                {
                    throw new WorkspaceDatabaseException("bad_request");
                }
                if (request.Action != "inspect")
                {
                    request.Ids = List("ids", 64, WorkspaceDatabasePolicy.IsInstanceId);
                }
                if (request.Action == "plan")
                {
                    request.Name = Text("name");
                    request.Destinations = List("destinations", 4, WorkspaceFiles.ValidPath);
                    request.Format = Text("format");
                    if (!SafeText(request.Name, 128) || request.Format is not (ArchiveFormats.Zip or ArchiveFormats.None)
                        || !Take("hour", JsonValueKind.Number).TryGetInt32(out int hour) || hour is < -1 or > 23)
                    {
                        throw new WorkspaceDatabaseException("bad_request");
                    }
                    request.Hour = hour;
                }
                break;
            case "save":
                request.Confirmation = Text("confirmation");
                if (!Guid.TryParseExact(request.Confirmation, "N", out var id) || id == Guid.Empty || request.Confirmation != id.ToString("N"))
                {
                    throw new WorkspaceDatabaseException("bad_request");
                }
                break;
            case "run":
            case "stop":
                request.TaskId = Text("task_id");
                if (!Guid.TryParseExact(request.TaskId, "D", out var taskId) || taskId == Guid.Empty || request.TaskId != taskId.ToString("D"))
                {
                    throw new WorkspaceDatabaseException("bad_request");
                }
                break;
            default:
                throw new WorkspaceDatabaseException("bad_request");
        }
        return keys.Count == 0 ? request : throw new WorkspaceDatabaseException("bad_request");
    }
}
