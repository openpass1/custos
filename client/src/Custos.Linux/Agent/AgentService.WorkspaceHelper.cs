using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private static readonly JsonSerializerOptions HelperReplyOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly JsonSerializerOptions ScopeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 3,
    };

    private Task<JsonElement> HandleWorkspaceHelperAsync(JsonElement helper, string operationId, string revision,
        DateTimeOffset expiresAt, CancellationToken token) => Task.Run(() =>
    {
        if (!TryReadHelper(helper, out var request, out var principal, out var selection)
            || !Guid.TryParseExact(operationId, "D", out _))
        {
            return HelperReply("", new HelperResult { Error = Messages.NotAllowed }, null);
        }
        bool Active() => expiresAt > DateTimeOffset.UtcNow && IsWorkspaceHelperAllowed(revision);
        var result = Helper.Handle(request, "server:" + principal, principal, revision, selection,
            change => OnTaskSaved(change, ServerUser),
            task => Active() && Enqueue(task, RunTriggers.Remote, null, ServerUser, helperOperator: principal) is null,
            Active, token);
        HelperChanged(request, result);
        return HelperReply(request.Action, result, selection);
    }, token);

    // Reject surplus or duplicate keys before mapping a request. In particular there is no
    // "task", credential, SSH user, script, command or connection metadata in the plan input.
    internal static bool TryReadHelper(JsonElement body, out HelperRequest request, out string principal,
        out HelperCoordinator.PanelSelection? selection)
    {
        request = new HelperRequest();
        principal = "";
        selection = null;
        if (body.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in body.EnumerateObject())
        {
            if (!names.Add(item.Name))
            {
                return false;
            }
        }
        string Text(string name, int maximum)
        {
            if (!names.Remove(name) || body.GetProperty(name).ValueKind != JsonValueKind.String
                || body.GetProperty(name).GetString() is not { Length: > 0 } value || value.Length > maximum || value.Any(char.IsControl))
            {
                throw new InvalidDataException();
            }
            return value;
        }
        int Number(string name)
        {
            if (!names.Remove(name) || body.GetProperty(name).ValueKind != JsonValueKind.Number
                || !body.GetProperty(name).TryGetInt32(out int value))
            {
                throw new InvalidDataException();
            }
            return value;
        }
        string Reference(string name)
        {
            string id = Text(name, 32);
            return Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id && guid != Guid.Empty
                ? id : throw new InvalidDataException();
        }
        try
        {
            principal = Text("operator_id", 64);
            if (principal.Length != 64 || !principal.All(char.IsAsciiHexDigitLower))
            {
                return false;
            }
            request.Action = Text("action", 10);
            switch (request.Action)
            {
                case "list":
                    break;
                case "prepare":
                    request.Host = Text("host", 253);
                    request.Port = Number("port");
                    request.Root = Text("root", 1024);
                    if (names.Remove("scope"))
                    {
                        request.Scope = body.GetProperty("scope").Deserialize<SnapshotScope>(ScopeOptions)
                            ?? throw new InvalidDataException();
                        request.Scope.Validate(request.Root);
                    }
                    request.Release = Text("release", 64);
                    request.SigningKeySha256 = Text("signing_key_sha256", 64);
                    request.TimeoutSeconds = Number("timeout_seconds");
                    request.ReserveMiB = Number("reserve_mi_b");
                    if (!names.Remove("offline") || body.GetProperty("offline").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }
                    request.Offline = body.GetProperty("offline").GetBoolean();
                    break;
                case "confirm":
                case "inspect":
                case "probe":
                case "check":
                case "revoke":
                case "plan":
                    request.ConnectionId = Reference("connection_id");
                    if (request.Action == "confirm")
                    {
                        request.HostKeySha256 = Text("host_key_sha256", 64);
                    }
                    if (request.Action == "plan")
                    {
                        selection = new HelperCoordinator.PanelSelection(Text("name", 128), Text("destination", 1024), Number("hour"));
                    }
                    break;
                case "save":
                    request.Confirmation = Reference("confirmation");
                    break;
                case "review":
                case "approve":
                case "run":
                    request.TaskId = Text("task_id", 36);
                    if (!Guid.TryParseExact(request.TaskId, "D", out var id) || id == Guid.Empty || request.TaskId != id.ToString("D"))
                    {
                        return false;
                    }
                    if (request.Action == "approve")
                    {
                        request.Confirmation = Reference("confirmation");
                    }
                    break;
                default:
                    return false;
            }
            return names.Count == 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Project explicitly. Never serialize the IPC DTO, local task, key handle or permission to the panel.</summary>
    internal static JsonElement HelperReply(string action, HelperResult value, HelperCoordinator.PanelSelection? selection)
    {
        static object Public(HelperConnection c) => new
        {
            c.Id, c.Host, c.Port, c.Root, c.Scope, c.Confirmed, host_key_sha256 = c.HostKeySha256, c.Mount, c.FileSystem, c.CheckedUtc,
        };
        object payload = !value.Ok ? new { ok = false, error = value.Error.Length is > 0 and <= 512 ? value.Error : Messages.NotAllowed }
            : action switch
            {
                "list" => new { ok = true, connections = value.Connections.Select(Public) },
                "prepare" => new { ok = true, connection = Public(value.Connection!), value.InstallBlock },
                "inspect" => new { ok = true, connection = Public(value.Connection!), applications = value.Applications!
                    .Select(row => new { row.State, row.DatabaseIndex, row.DefaultUploads }) },
                "probe" => new { ok = true, host_key_sha256 = value.HostKeySha256 },
                "confirm" or "check" => new { ok = true, connection = Public(value.Connection!) },
                "plan" => new { ok = true, connection = Public(value.Connection!), value.Confirmation,
                    name = value.Task!.Name, destination = value.Task.Destinations.Single().Path, selection!.Hour },
                "save" => new { ok = true, task_id = value.Task!.Id },
                "review" => new { ok = true, value.Confirmation, value.Review },
                "run" or "approve" or "revoke" => new { ok = true },
                _ => new { ok = false, error = Messages.NotAllowed },
            };
        return JsonSerializer.SerializeToElement(payload, HelperReplyOptions);
    }
}
