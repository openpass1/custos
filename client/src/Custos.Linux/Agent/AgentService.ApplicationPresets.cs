using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    internal async Task<ApplicationPresetResult> ApplicationPresetAsync(ApplicationPresetRequest request, CancellationToken closing)
    {
        try
        {
            return await ApplicationWorkerAsync(token =>
            {
                token.ThrowIfCancellationRequested();
                switch (request)
                {
                    case { Action: "list", Id: null, Spec: null }:
                        return new ApplicationPresetResult(true)
                        {
                            Presets = [.. ApplicationPresets.All().Select(p => p.Summary).OrderBy(p => p.Name, StringComparer.Ordinal)],
                        };
                    case { Action: "remove", Id: { } id, Spec: null } when ApplicationPresets.Read(id) is { } existing:
                        lock (_bindingLock)
                        {
                            ApplicationPresets.Revoke(id);
                            _link?.WorkspacePresetsChanged();
                        }
                        PublishSnapshot();
                        return new ApplicationPresetResult(true) { Presets = [existing.Summary] };
                    case { Action: "add", Id: null, Spec: { } spec } when ApplicationPreset.Valid(spec):
                        return AddPreset(spec, token);
                    default:
                        return new ApplicationPresetResult(false, "bad_request");
                }
            }, TimeSpan.FromSeconds(30), closing).ConfigureAwait(false);
        }
        catch (ApplicationPlanException ex)
        {
            return new(false, ex.Reason);
        }
        catch (AgentRequestException)
        {
            return new(false, "busy");
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            return new(false, "expired");
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException
            or ArgumentException or CryptographicException or JsonException)
        {
            return new(false, "failed");
        }
    }

    private ApplicationPresetResult AddPreset(ApplicationPresetSpec spec, CancellationToken token)
    {
        long revision = _config.ConfigRevision;
        if (_config.GetTasks().Exists(t => t.Name == spec.Name) || ApplicationPresets.All().Any(p => p.Spec.Name == spec.Name))
        {
            return new(false, "duplicate");
        }
        string[] storage = [.. spec.Folders.Select(path => WorkspaceFiles.PresetFolder(path, testWrite: true)
            ?? throw new ApplicationPlanException("storage"))];
        var preset = new ApplicationPreset(TaskDefinition.NewId(), spec, _config.ApplicationAccountStamp(spec.AccountId), storage);
        var server = preset.Template().DbServers.Single();
        var login = spec.AccountId is null ? null : _config.GetCredential(spec.AccountId);
        var mounts = LinuxInventory.ReadMountTable(token);
        if (spec.BinDir is null && mounts is not null)
        {
            // Skip Debian's pg_wrapper links in favour of the actual versioned utilities.
            server.BinDir = DbFinder.ToolFolder(spec.Engine, file => DbFinder.WorkspaceTool(file, mounts),
                (path, pattern) => DbFinder.TrustedDirectory(path, mounts) ? Directory.EnumerateDirectories(path, pattern) : []) ?? "";
        }
        if (spec.AccountId is not null && (preset.AccountStamp is null || login?.Id != spec.AccountId || string.IsNullOrWhiteSpace(login.User))
            || DatabaseAssessment.Metadata(server, login, mounts, token)
                is not { Configuration: "valid", Tools: { State: "found", Directory: { } folder } }
            || spec.BinDir is not null && spec.BinDir != folder || !ApplicationPreset.TrustedTools(folder, spec.Engine))
        {
            return new(false, "database");
        }
        server.BinDir = folder;
        try
        {
            var account = login is null ? null : Platform.GetDbAccount(login.Id);
            var info = Platform.CreateDbClient(server, account).Inspect(token);
            var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
            if (info.Databases.Where(n => comparer.Equals(n, spec.Database)).Take(2).ToArray() is not [var name]
                || name != spec.Database)
            {
                return new(false, "database");
            }
        }
        catch (Exception ex) when (ex is DbException or BackupException or ConfigException)
        {
            token.ThrowIfCancellationRequested();
            return new(false, "database");
        }

        preset = preset with { Spec = spec with { BinDir = folder } };
        token.ThrowIfCancellationRequested();
        if (revision != _config.ConfigRevision || !preset.Current(_config))
        {
            return new(false, "changed");
        }
        lock (_bindingLock)
        {
            ApplicationPresets.Create(preset);
            _link?.WorkspacePresetsChanged();
        }
        PublishSnapshot();
        return new(true) { Presets = [preset.Summary] };
    }

    private bool CurrentPreset(string id, string digest) => ApplicationPresets.Read(id) is { } preset
        && preset.Digest == digest && preset.Current(_config);
}
