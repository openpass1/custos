using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Agent;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

// A preset is not a task. It has no schedule, editable job, hooks or run history.
// The administrator alone supplies an exact database and an ordered set of folders.
internal sealed record ApplicationPreset(string Id, ApplicationPresetSpec Spec, string? AccountStamp, string[] Storage)
{
    internal string Digest => KeyFileProtector.SignPlan(JsonSerializer.SerializeToUtf8Bytes(this,
        PresetJson.Default.ApplicationPreset));

    internal ApplicationWizardTemplate Summary => new() { Id = Id, Name = Spec.Name, Revision = 1 };

    private string ChildId(string key) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(Id + "\0" + key)).AsSpan(0, 16)).ToString("D");

    internal TaskDefinition Template() => new()
    {
        Id = Id, Name = Spec.Name, Revision = 1, Enabled = true,
        Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
        DbServers = [new()
        {
            Id = ChildId("database"), Engine = Spec.Engine, Host = Spec.Host, Port = Spec.Port,
            Include = [Spec.Database], AllDatabases = false, CredentialId = Spec.AccountId, BinDir = Spec.BinDir ?? "",
        }],
        Destinations = [.. Spec.Folders.Select(path => new TaskDestination { Id = ChildId(path), Path = path })],
    };

    internal bool Current(ConfigStore config) => config.GetTask(Id) is null && Valid(Spec)
        && (Spec.AccountId is null ? AccountStamp is null : AccountStamp is not null
            && config.ApplicationAccountStamp(Spec.AccountId) == AccountStamp)
        && Spec.BinDir is { } bin && TrustedTools(bin, Spec.Engine)
        && Storage.Length == Spec.Folders.Length
        && Spec.Folders.Select((path, i) => WorkspaceFiles.PresetFolder(path) is { } stamp && stamp == Storage[i]).All(v => v);

    // A site operator must never be able to replace a SQL client run by the agent.
    // Require protected directories and direct executables.
    internal static bool TrustedTools(string folder, string engine)
    {
        static bool Trusted(string? path) => path is not null && Native.Stat(path) is { } file
            && (file.Uid == 0 || file.Uid == Native.geteuid()) && DbFinder.WorkspaceToolMode(file.Mode);
        return WorkspaceFiles.PresetFolder(folder) is not null && Trusted(DbTools.QueryTool(folder, engine))
            && Trusted(DbTools.DumpTool(folder, engine))
            && (engine != DbEngines.PostgreSql || Trusted(DbTools.DumpAllTool(folder)));
    }

    internal static bool Valid(ApplicationPresetSpec spec) => WorkspaceFiles.ApplicationSelector(spec.Name) is not null
        && !Guid.TryParse(spec.Name, out _) && spec.Host is "127.0.0.1" or "::1" && spec.Port is >= 1 and <= 65535
        && WorkspaceDatabasePolicy.IsDatabaseName(spec.Engine, spec.Database)
        && AppEndpoints.Parse(DbEngines.IsMySqlFamily(spec.Engine) ? "mysql" : "postgresql", spec.Host, spec.Database, spec.Port) is not null
        && (spec.AccountId is not null ? ValidId(spec.AccountId)
            : DbEngines.IsMySqlFamily(spec.Engine) && spec.Port != DbEngines.DefaultPort(spec.Engine))
        && (spec.BinDir is null || AgentService.WizardPath(spec.BinDir))
        && spec.Folders is { Length: > 0 and <= 16 }
        && spec.Folders.All(p => AgentService.WizardPath(p) && WorkspaceFiles.ValidPath(p))
        && spec.Folders.Distinct(StringComparer.Ordinal).Count() == spec.Folders.Length
        && !spec.Folders.Any(path => spec.Folders.Any(p => path.StartsWith(p + "/", StringComparison.Ordinal)));

    internal static bool ValidId(string? id) => Guid.TryParseExact(id, "D", out var value)
        && value != Guid.Empty && id == value.ToString("D");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ApplicationPreset))]
internal sealed partial class PresetJson : JsonSerializerContext;

internal static class ApplicationPresets
{
    internal const int Limit = 64;
    private static string DirectoryPath => Path.Combine(DataFolders.Config, "application-presets");
    private static string FilePath(string id) => ApplicationPreset.ValidId(id)
        ? Path.Combine(DirectoryPath, id + ".bin") : throw new ApplicationPlanException("bad_request");

    internal static IEnumerable<ApplicationPreset> All()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            yield break;
        }
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*.bin").Take(Limit))
        {
            if (Read(Path.GetFileNameWithoutExtension(file)) is { } item)
            {
                yield return item;
            }
        }
    }

    internal static ApplicationPreset? Read(string id)
    {
        if (!ApplicationPreset.ValidId(id) || !File.Exists(FilePath(id)))
        {
            return null;
        }
        try
        {
            using var stream = File.OpenRead(FilePath(id));
            if (stream.Length is < 1 or > 128 * 1024)
            {
                return null;
            }
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            var preset = JsonSerializer.Deserialize(new KeyFileProtector().Unprotect(data), PresetJson.Default.ApplicationPreset);
            return preset is { Spec: not null, Storage: not null } && preset.Id == id && ApplicationPreset.Valid(preset.Spec)
                ? preset : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    internal static TaskDefinition? Resolve(ConfigStore config, string id, out string? digest)
    {
        digest = null;
        if (Read(id) is not { } preset)
        {
            return config.GetTask(id);
        }
        if (!preset.Current(config))
        {
            return null;
        }
        digest = preset.Digest;
        return preset.Template();
    }

    // Only the serialized administrative worker may create or revoke presets.
    // No overwrite, including after deletion and recreation with the same name.
    internal static void Create(ApplicationPreset preset)
    {
        Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Directory.EnumerateFiles(DirectoryPath, "*.bin").Take(Limit).Count() == Limit)
        {
            throw new ApplicationPlanException("too_large");
        }
        string path = FilePath(preset.Id);
        string temporary = path + "." + Path.GetRandomFileName();
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(new KeyFileProtector().Protect(JsonSerializer.SerializeToUtf8Bytes(preset, PresetJson.Default.ApplicationPreset)));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static void Revoke(string id) => File.Delete(FilePath(id));
}
