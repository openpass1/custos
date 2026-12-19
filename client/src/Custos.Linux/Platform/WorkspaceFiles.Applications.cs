using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Service.Agent;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

internal static partial class WorkspaceFiles
{
    // The Dovecot configuration directory is the only explicit exception for /etc.
    // Never use this predicate to validate a storage root, list or write request.
    internal static bool ValidApplicationRoot(string? path) => (path == "/etc/dovecot" || ValidPath(path))
        && AgentService.WizardPath(path);

    internal static string? ApplicationVolumeId(WorkspaceGrant grant, string path) =>
        grant is { Revoked: false, Application: { } scope } ? VolumeId(scope.Roots, path, application: true) : null;

    private static bool TemplateId(string? value) => Guid.TryParseExact(value, "D", out var id)
        && id != Guid.Empty && id.ToString("D") == value;

    // A UUID always means an id. A missing, noncanonical or mistyped UUID must
    // never fall through to a task deliberately named after that id.
    internal static string? ApplicationSelector(string? value)
    {
        if (value is null || !AgentService.WizardText(value) || value.StartsWith('-')
            || value.EnumerateRunes().Any(r => r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format))
        {
            return null;
        }
        if (Guid.TryParse(value, out var id))
        {
            string canonical = id.ToString("D");
            return id != Guid.Empty && value.Equals(canonical, StringComparison.OrdinalIgnoreCase) ? canonical : null;
        }
        return value is { Length: >= 24 } && value[8] == '-' && value[13] == '-' && value[18] == '-' && value[23] == '-'
            ? null : value;
    }

    internal static bool ApplicationScopeValid(WorkspaceGrant grant) =>
        grant is { Revoked: false, Roots.Count: > 0 and <= 8,
            Application: { Roots.Count: > 0 and <= 8, Templates.Count: > 0 and <= 8 } scope }
        && scope.Roots.TrueForAll(r => r is { Identity.Length: 64 } && r.Identity.All(char.IsAsciiHexDigitLower)
            && ValidApplicationRoot(r.Path) && !grant.Roots.Exists(d => Below(r.Path, d.Path) || Below(d.Path, r.Path)))
        && scope.Templates.TrueForAll(t => t is { Revision: >= 0, Digest.Length: 64 }
            && t.Digest.All(char.IsAsciiHexDigitLower) && TemplateId(t.Id));

    // No implicit grant when upgrading an existing client. A modern CLI sends both empty
    // lists when replacing a grant without applications. Reject a partial list from IPC.
    internal static WorkspaceGrant? GrantApplications(WorkspaceGrant grant, List<string>? templates,
        List<string>? roots, ConfigStore config)
    {
        if ((templates is null && roots is null) || (templates is [] && roots is []))
        {
            return grant with { Application = null };
        }
        if (grant is not { Revoked: false, Roots.Count: > 0 and <= 8 }
            || templates is not { Count: > 0 and <= 8 } || roots is not { Count: > 0 and <= 8 })
        {
            return null;
        }

        try
        {
            var mounts = MountTable.Read();
            var sources = new List<WorkspaceAnchor>();
            foreach (string path in roots.Order(StringComparer.Ordinal))
            {
                if (!ValidApplicationRoot(path) || sources.Exists(a => Below(path, a.Path))
                    || grant.Roots.Exists(a => Below(path, a.Path) || Below(a.Path, path)))
                {
                    return null;
                }
                using var handle = Pin(mounts, path, path, null, out string identity, application: true);
                sources.Add(new WorkspaceAnchor(path, identity));
            }

            var tasks = new List<WorkspaceTemplate>();
            List<TaskDefinition>? index = null;
            long revision = config.ConfigRevision;
            foreach (string selector in templates)
            {
                if (ApplicationSelector(selector) is not { } id)
                {
                    return null;
                }
                if (!TemplateId(id))
                {
                    // Resolve a name exactly once, at local enrollment only. Even a
                    // later task with the same name cannot inherit the permission.
                    index ??= [.. config.GetTasks(), .. ApplicationPresets.All().Select(p => p.Template())];
                    if (index.Where(t => t.Name == selector).Take(2).ToArray() is not [var match])
                    {
                        return null;
                    }
                    id = match.Id;
                }
                if (!TemplateId(id) || tasks.Exists(t => t.Id == id)
                    || PinTemplate(grant, mounts, config, id) is not { } item)
                {
                    return null;
                }
                tasks.Add(item);
            }
            tasks.Sort((x, y) => string.CompareOrdinal(x.Id, y.Id));
            return revision == config.ConfigRevision
                ? grant with { Application = new WorkspaceApplicationGrant(sources, tasks) } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Reconstruct from local data only. Replaying a signed request never authorizes a
    // replacement directory, a new credential under the same id, or a changed template.
    internal static bool ApplicationsValid(WorkspaceGrant grant, ConfigStore config) =>
        grant.Application is { } scope && ApplicationScopeValid(grant)
        && GrantApplications(grant, [.. scope.Templates.Select(t => t.Id)], [.. scope.Roots.Select(r => r.Path)], config)
            is { Application: { } current }
        && current.Roots.SequenceEqual(scope.Roots) && current.Templates.SequenceEqual(scope.Templates);

    private static WorkspaceTemplate? PinTemplate(WorkspaceGrant grant, MountTable mounts, ConfigStore config, string id)
    {
        if (ApplicationPresets.Resolve(config, id, out var preset) is not { } task
            || task.Id != id || !AgentService.WizardTemplate(task, null))
        {
            return null;
        }

        var digest = new StringBuilder(JsonSerializer.Serialize(task, ConfigJsonContext.Default.TaskDefinition));
        if (preset is not null)
        {
            digest.Append('\0').Append(preset);
        }
        foreach (var server in task.DbServers)
        {
            if (server.CredentialId is { } account)
            {
                if (config.ApplicationAccountStamp(account) is not { } stamp)
                {
                    return null;
                }
                digest.Append('\0').Append(stamp);
            }
        }
        foreach (var target in task.Destinations)
        {
            string path = Path.TrimEndingDirectorySeparator(target.Path);
            if (grant.Roots.Find(a => Below(path, a.Path)) is not { } anchor)
            {
                return null;
            }
            using var handle = Pin(mounts, path, anchor.Path, anchor.Identity, out string identity);
            digest.Append('\0').Append(ApplicationIdentity(handle, identity));
        }
        return new WorkspaceTemplate(id, task.Revision, Hash(digest.ToString()));
    }

    internal static string? PresetFolder(string path, bool testWrite = false)
    {
        try
        {
            using var handle = Pin(MountTable.Read(), path, path, null, out string identity);
            return testWrite && Probe(handle, "", path, identity).Status != CommandStatuses.Done
                ? null : ApplicationIdentity(handle, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Inode numbers can be reused after deletion. Include creation time on filesystems
    // that expose it. ctime would instead change on every normal directory update.
    private static string ApplicationIdentity(SafeFileHandle folder, string identity) =>
        Native.DirectoryCreated(folder) is { } time
            ? Hash(string.Create(CultureInfo.InvariantCulture, $"{identity}\0{time.Seconds}\0{time.Nanoseconds}")) : identity;
}

internal static unsafe partial class Native
{
    internal static (long Seconds, uint Nanoseconds)? DirectoryCreated(SafeFileHandle folder)
    {
        const uint birthTime = 0x800; // STATX_BTIME. stx_btime is at byte 80 on Linux x64 and arm64.
        byte* buffer = stackalloc byte[256];
        if (statx((int)folder.DangerousGetHandle(), "", AtEmptyPath, birthTime, buffer) != 0)
        {
            throw new IOException();
        }
        return (*(uint*)buffer & birthTime) == 0 ? null : (*(long*)(buffer + 80), *(uint*)(buffer + 88));
    }
}
