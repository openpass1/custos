using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // The local administrator has approved probing these bindings. A draft belongs
    // only to this request, never to the saved-task test queue or the Monitor.
    internal TemplatePreviewResult CheckTemplateTask(TaskDefinition task, CancellationToken token, out string digest)
    {
        token.ThrowIfCancellationRequested();
        digest = string.Empty;
        if (!SourceVolumesEnabled)
        {
            return new(Messages.PathCheckUnsupported, null);
        }

        var draft = task.Clone();
        if (draft.Application is not null || ConfigStore.IsSnapshotTask(draft) || ConfigStore.IsWorkspaceDatabaseTask(draft)
            || draft.Sources.Count != 0 && !CanMeasureSourceVolume(draft)
            || draft.Destinations.Exists(d => !DestinationKinds.IsSupported(d.Kind)))
        {
            return new(Messages.NotAllowed, null);
        }

        var work = new SourceVolumeWork(draft, new SourceVolumeInfo(null), manual: true) { IncludePreview = true };
        using var check = new TaskPathCheck(draft, includePreview: true, template: true);
        long? total = null;
        try
        {
            if (draft.Destinations.Exists(d => d.Kind == DestinationKinds.Usb))
            {
                // Resolve all removable targets before any trial writes so a USB
                // alias cannot duplicate a folder or land under a selected source.
                var resolved = draft.Clone();
                work.TemplateUsbRoots = new(StringComparer.Ordinal);
                foreach (var target in resolved.Destinations.Where(d => d.Kind == DestinationKinds.Usb))
                {
                    token.ThrowIfCancellationRequested();
                    target.Path = DestinationStores.ResolveRoot(Platform, target);
                    target.Kind = DestinationKinds.Local;
                    target.UsbLabel = null;
                    work.TemplateUsbRoots.Add(target.Id, target.Path);
                }
                TemplatePaths.ValidateLocal(resolved, token);
            }
            total = MeasureSourceVolume(work, check, token);
        }
        catch (TemplateException)
        {
            check.Unavailable(draft.Name, Messages.TemplateBindingsInvalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or BackupException or ConfigException or ArgumentException or NotSupportedException or OverflowException)
        {
            check.Unavailable(draft.Name, ex.Message);
        }
        token.ThrowIfCancellationRequested();
        return check.CompleteTemplatePreview(total, out digest);
    }

    // UNC paths can only be checked after logon. This must run inside the source
    // or destination session so the entire path is resolved as the selected user.
    private static void CheckTemplateFolder(string path, bool mayCreate)
    {
        string full = Path.GetFullPath(path);
        string current = Path.GetPathRoot(full)!;
        foreach (string part in full[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                {
                    throw new BackupException(Messages.SourceNotRegular);
                }
            }
            catch (Exception ex) when (mayCreate && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
        }
        if (!Directory.Exists(full))
        {
            throw new BackupException(Messages.SourceNotRegular);
        }
    }

    // Some remote writers replace the requested name and some also use a temporary
    // sibling. Check both names before opening the writer and verify the trial
    // contents before removing it. Never try to clean up an unfamiliar object.
    private static void ProbeTemplateRemote(DestinationStore store)
    {
        store.Cancellation.ThrowIfCancellationRequested();
        store.CreateFolder(store.Root);
        string path = store.Combine(store.Root, DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N") + ".tmp");
        RequireFree(path);
        RequireFree(path + BackupEngine.TempSuffix);
        byte[] marker = RandomNumberGenerator.GetBytes(16);
        using (var writer = store.BeginWrite(path, BackupEngine.TempSuffix, StoreWriteMode.Stream))
        {
            writer.Stream.Write(marker);
            writer.Close();
            if (!writer.VisibleWhenClosed)
            {
                RequireFree(path);
            }
            writer.Commit();
        }

        try
        {
            using (var read = store.OpenRead(path))
            {
                foreach (byte value in marker)
                {
                    if (value != read.ReadByte())
                    {
                        throw new StoreException(Messages.PathProbeReadFailed);
                    }
                }
                if (read.ReadByte() != -1)
                {
                    throw new StoreException(Messages.PathProbeReadFailed);
                }
            }
            store.DeleteFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StoreException(Messages.Format(Messages.PathProbeCleanupFailed, path, ex.Message), ex);
        }

        void RequireFree(string candidate)
        {
            if (store.FileExists(candidate) || store.FolderExists(candidate))
            {
                throw new StoreException(Messages.Format(Messages.CopyPathCollision, candidate));
            }
        }
    }

    private sealed partial class TaskPathCheck
    {
        private readonly IncrementalHash? _templateDigest;
        public bool IsTemplate => _templateDigest is not null;

        // The text contains bounded examples and rounded sizes. Compare the entire
        // selection, including logical names and exact lengths, across the two checks.
        // This is local to one service process and does not read any file contents.
        public void RecordSelection(string kind, string original, string logical, long size = 0)
        {
            if (_templateDigest is null)
            {
                return;
            }

            static void Field(IncrementalHash hash, string value)
            {
                Span<byte> length = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
                hash.AppendData(length);
                hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
            }

            Field(_templateDigest, kind);
            Field(_templateDigest, original);
            Field(_templateDigest, logical);
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, size);
            _templateDigest.AppendData(bytes);
        }

        public TemplatePreviewResult CompleteTemplatePreview(long? bytes, out string digest)
        {
            // A database-only task has no source byte count until the first export.
            _result.Incomplete |= _task.Sources.Count != 0 && bytes is null
                || _checkedDestinations != _task.Destinations.Count || _missingDatabases != 0
                || _selectedDatabases < _task.DbServers.Count;
            bool complete = !IncompleteSelection;
            digest = complete ? Convert.ToHexString(_templateDigest!.GetHashAndReset()) : string.Empty;
            return new TemplatePreviewResult(PreviewText(bytes), complete ? string.Empty : null);
        }
    }
}
