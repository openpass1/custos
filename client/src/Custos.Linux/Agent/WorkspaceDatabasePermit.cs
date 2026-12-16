using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Databases;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

// Stored outside tasks.json. The task signature covers the stamped revision, exact order of databases,
// every destination and all schedule and export settings. Restore can check it while the source is offline.
internal sealed record WorkspaceDatabasePermit(string Revision, string TaskHash, string[] Selection, string[] Volumes)
{
    internal static string Hash(TaskDefinition task) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(task, ConfigJsonContext.Default.TaskDefinition)));
}

internal sealed class WorkspaceDatabaseVault(string directory, ISecretProtector protector)
{
    private readonly string _folder = Path.Combine(directory, "workspace-databases");

    private string Location(TaskDefinition task)
    {
        if (!WorkspaceDatabasePolicy.IsTask(task))
        {
            throw new WorkspaceDatabaseException("not_allowed");
        }
        return Path.Combine(_folder, task.WorkspaceDatabaseId + ".permission");
    }

    internal WorkspaceDatabasePermit Read(TaskDefinition task)
    {
        try
        {
            using var stream = File.OpenRead(Location(task));
            if (stream.Length is < 1 or > 16 * 1024)
            {
                throw new WorkspaceDatabaseException("not_allowed");
            }
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            var result = JsonSerializer.Deserialize<WorkspaceDatabasePermit>(protector.Unprotect(data));
            return result is { Selection: not null, Volumes: not null }
                && WorkspaceDatabasePolicy.IsInstanceId(result.Revision)
                && result.TaskHash == WorkspaceDatabasePermit.Hash(task)
                && result.Selection.Length == task.DbServers[0].Include.Count && result.Volumes.Length == task.Destinations.Count
                ? result : throw new WorkspaceDatabaseException("not_allowed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            throw new WorkspaceDatabaseException("not_allowed");
        }
    }

    internal void Create(TaskDefinition task, WorkspaceDatabasePermit permit)
    {
        string final = Location(task);
        Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = final + "." + Path.GetRandomFileName();
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(permit)));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, final);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal void Forget(TaskDefinition task)
    {
        if (WorkspaceDatabasePolicy.IsTask(task))
        {
            try { File.Delete(Location(task)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
