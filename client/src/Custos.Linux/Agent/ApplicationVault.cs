using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Core.Backup;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

// Never serialize a password, an application config or a live scan. The template is narrowed to
// one explicit database or a strict snapshot. Exporting a receipt reveals only the manifest digest.
internal sealed record ApprovalInput(ApplicationRequest Request, string Fingerprint, string? AccountStamp,
    bool Enabled, ScheduleOptions Schedule, List<TaskDestination> Destinations)
{
    // Null is omitted to preserve the HMAC of tasks approved before the catalog existed.
    public ProfilePin? Profile { get; init; }

    // Only the encrypted local record contains the reviewed paths. Bind them and
    // the panel's local grant to the signature without changing old approvals.
    public string[]? WizardSources { get; init; }
    public string? WorkspaceRevision { get; init; }
    public string? ReviewScope { get; init; }
    public string? PresetDigest { get; init; }

    internal string Sign() => KeyFileProtector.SignPlan(JsonSerializer.SerializeToUtf8Bytes(this, ApprovalJson.Default.ApprovalInput));
}

internal sealed record ApplicationReceipt(Guid DestinationId, string SetName, string ManifestSha256);

// Each encrypted history entry binds its digests to the two identifiers used for the SQLite lookup.
// It contains no paths and can still be exported if the original storage is offline or was replaced.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ApplicationRunReceipts(Guid TaskId, Guid RunId, Dictionary<Guid, string> Manifests)
{
    internal string Protect()
    {
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(this, ApprovalJson.Default.ApplicationRunReceipts);
            return Convert.ToBase64String(new KeyFileProtector().Protect(data));
        }
        catch (CryptographicException)
        {
            throw new ApplicationPlanException("storage");
        }
    }

    internal static string? Read(string encoded, Guid taskId, Guid runId, Guid destinationId)
    {
        try
        {
            byte[] data = new KeyFileProtector().Unprotect(Convert.FromBase64String(encoded));
            var receipts = JsonSerializer.Deserialize(data, ApprovalJson.Default.ApplicationRunReceipts);
            return receipts is not null && receipts.TaskId == taskId && receipts.RunId == runId
                && receipts.Manifests is { Count: > 0 and <= ApplicationChecks.MaxDestinations }
                ? receipts.Manifests.GetValueOrDefault(destinationId) : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

internal sealed record ApprovedApplication(ApprovalInput Input, TaskDefinition Template, ApplicationStatus Status,
    List<ApplicationReceipt> Receipts)
{
    internal TaskDefinition Shell()
    {
        var shell = Template.Clone();
        shell.Application = ApplicationPolicy.Reference(Input.Request.Kind!, Status.PlanId, ProfileCatalog.IsStrict(Input.Request.Kind)) with
        {
            CredentialId = shell.DbServers.SingleOrDefault()?.CredentialId,
        };
        shell.DbServers.Clear();
        return shell;
    }

    internal bool Matches(TaskDefinition task)
    {
        if (!ApplicationChecks.Matches(task, Status) || Status.LastAttempt is not null || Status.Remote != Input.Request.Remote
            || Status.Destinations.Count != task.Destinations.Count || !Input.Request.IsValid()
            || Input.Request.Preset != (Input.PresetDigest is not null)
            || ApplicationTargets.FromLocal(Input.Destinations) is not { } allowed
            || !allowed.Matches(Input.Destinations) || !allowed.Matches(Template.Destinations) || !allowed.Matches(task.Destinations)
            || Template.DbServers.Count != (ProfileCatalog.IsStrict(Input.Request.Kind) ? 0 : 1)
            || ApplicationPolicy.RequiresManualApproval(task.Application)
                && (Status.Remote || Template.Schedule.Type != ScheduleTypes.Manual || Template.Schedule.CatchUp)
            || ProfileCatalog.IsStrict(Input.Request.Kind) && Input.AccountStamp is not null
            || Template.Sources.Count != 0 || Template.Application is not null || Input.Sign() != Status.PlanId)
        {
            return false;
        }
        var expected = Shell();
        expected.UpdatedAt = task.UpdatedAt;
        expected.UpdatedBy = task.UpdatedBy;
        return JsonSerializer.SerializeToUtf8Bytes(expected, ApprovalJson.Default.TaskDefinition).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(task, ApprovalJson.Default.TaskDefinition));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApprovalInput))]
[JsonSerializable(typeof(ApprovedApplication))]
[JsonSerializable(typeof(ApplicationRunReceipts))]
internal sealed partial class ApprovalJson : JsonSerializerContext;

internal static class ApplicationVault
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private static string DirectoryPath => Path.Combine(DataFolders.Config, "applications");

    private static string FileFor(TaskDefinition task)
    {
        if (!Guid.TryParseExact(task.Id, "D", out var id) || task.Application is not { } app || !ApplicationRequest.ValidDigest(app.PlanId))
        {
            throw new ApplicationPlanException("approval");
        }
        return Path.Combine(DirectoryPath, $"{id:N}-{app.PlanId}.bin");
    }

    internal static ApprovedApplication? Read(TaskDefinition task)
    {
        try
        {
            using var stream = File.OpenRead(FileFor(task));
            if (stream.Length is < 1 or > MaxBytes)
            {
                return null;
            }
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            var plan = JsonSerializer.Deserialize(new KeyFileProtector().Unprotect(bytes), ApprovalJson.Default.ApprovedApplication);
            return plan is not null && plan.Matches(task) ? plan : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or ApplicationPlanException or ArgumentException)
        {
            return null;
        }
    }

    // Stage under a new plan ID before changing tasks.json. A crash can leave an unreferenced
    // file, never a new reference selecting the old plan or an ordinary task with wider inputs.
    internal static void Write(TaskDefinition task, ApprovedApplication plan)
    {
        string path = FileFor(task);
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            byte[] data = new KeyFileProtector().Protect(JsonSerializer.SerializeToUtf8Bytes(plan, ApprovalJson.Default.ApprovedApplication));
            if (data.Length > MaxBytes)
            {
                throw new ApplicationPlanException("storage");
            }
            Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new ApplicationPlanException("storage");
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    internal static void Forget(TaskDefinition task)
    {
        if (task.Application is not null && ApplicationRequest.ValidDigest(task.Application.PlanId)
            && Guid.TryParseExact(task.Id, "D", out _))
        {
            TryDelete(FileFor(task));
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
