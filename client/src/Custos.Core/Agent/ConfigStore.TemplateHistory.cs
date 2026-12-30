using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Agent;

public sealed partial class ConfigStore
{
    private const string TemplateHistoryFormat = "custos.template-history/1";

    // Bind emits the task in signed slot order. From this point on the order of local rows is immaterial.
    private static Dictionary<string, string> InitialSlotIds(TemplateDefinition definition, TaskDefinition task)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < definition.Sources.Count; i++)
        {
            ids.Add(definition.Sources[i].Slot, task.Sources[i].Id);
        }
        for (int i = 0; i < definition.Databases.Count; i++)
        {
            ids.Add(definition.Databases[i].Slot, task.DbServers[i].Id);
        }
        if (ids.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
        {
            throw new ConfigException(Messages.NotAllowed);
        }
        return ids;
    }

    private Dictionary<string, ProtectedTemplateHistory> WithTemplateHistory(TemplateHistoryEntry entry)
    {
        EnsureCredentialWritesAllowed();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entry, TemplateHistoryJson.Default.TemplateHistoryEntry);
        try
        {
            // Never mutate the live dictionary before the replacement of tasks.json succeeds.
            var history = new Dictionary<string, ProtectedTemplateHistory>(_tasks.TemplateHistory ?? [], StringComparer.Ordinal);
            history[entry.Link.TemplateId.ToString()] = new(Convert.ToBase64String(_protector.Protect(bytes)));
            return history;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigException(Messages.TemplateCheckUnavailable, ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private Dictionary<string, ProtectedTemplateHistory>? WithoutTemplateHistory(string id)
    {
        if (_tasks.TemplateHistory is null || _tasks.TemplateLinks is null)
        {
            return null;
        }
        var history = new Dictionary<string, ProtectedTemplateHistory>(_tasks.TemplateHistory, StringComparer.Ordinal);
        foreach (var link in _tasks.TemplateLinks)
        {
            if (link is not null && string.Equals(link.TaskId, id, StringComparison.OrdinalIgnoreCase))
            {
                history.Remove(link.TemplateId.ToString());
            }
        }
        return history;
    }

    private sealed record InstalledTemplate(TemplateHistoryEntry History, TrustedTemplate Current, TrustedTemplate? Previous);

    // A readable but unrelated encrypted value grants no authority. The contents must corroborate the
    // outer task link, and both signed packages must still be supported by this service.
    private InstalledTemplate? ReadTemplateHistory(TemplateTaskLink link, string version, ProtectedTemplateHistory? stored)
    {
        if (stored is not { FromBackup: false, Data.Length: > 0 })
        {
            return null;
        }
        try
        {
            byte[] bytes = _protector.Unprotect(Convert.FromBase64String(stored.Data));
            TemplateHistoryEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize(bytes, TemplateHistoryJson.Default.TemplateHistoryEntry);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
            if (entry is not { Format: TemplateHistoryFormat, SlotIds: not null } || entry.Link != link
                || entry.AppliedRevision < link.TaskRevision || entry.MaxRevision < link.Revision
                || (entry.PreviousPackage is null) != (entry.Before is null)
                || (entry.PreviousPackage is null) != (entry.Applied is null))
            {
                return null;
            }
            var current = TemplateReader.Inspect(entry.Package, version).Trust(link.Publisher);
            if (current.Definition.Id != link.TemplateId || current.Definition.Revision != link.Revision
                || current.Digest != link.Digest)
            {
                return null;
            }
            TrustedTemplate? previous = null;
            if (entry.PreviousPackage is { } package)
            {
                previous = TemplateReader.Inspect(package, version).Trust(link.Publisher);
                if (previous.Definition.Id != link.TemplateId || previous.Definition.Revision >= link.Revision
                    || entry.MaxRevision != link.Revision)
                {
                    return null;
                }
            }
            return new(entry, current, previous);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException
            or JsonException or TemplateException or NotSupportedException)
        {
            return null;
        }
    }
}
