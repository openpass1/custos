using System.Text;
using Avalonia.Platform.Storage;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class RestoreDialog
{
    private async Task ExportReceiptAsync(RecoveryActions actions, RestoreSetInfo set, int revision)
    {
        if (ExportRequest(set) is not { } request)
        {
            return;
        }
        var result = await actions.Export(request);
        if (!Current(revision, set))
        {
            return;
        }
        var receipt = RecoveryFile.Read(result.Receipt);
        MatchReceipt(set, receipt);
        await SaveFileAsync(actions, set, revision, RecoveryFile.Write(receipt), receipt: true);
    }

    // Enter checked mode before unlocking or reading the receipt. Even if the service has lost
    // the receipt, a failed trial must never leave an ordinary restore to the original files armed.
    private Task TrialAsync()
    {
        if (Busy || _workingRecovery || _running || _searching || !HasAccess()
            || Chosen() is not { } set || ExportRequest(set) is not { } request)
        {
            return Task.CompletedTask;
        }
        _target.Load(null);
        BeginCheckedRestore();
        return RunRecoveryAsync(async (actions, chosen, revision) =>
        {
            var result = await actions.Export(request);
            UseReceipt(chosen, revision, result.Receipt, fromHistory: true);
        });
    }

    private async Task OpenReceiptAsync(RecoveryActions actions, RestoreSetInfo set, int revision)
    {
        if (!CanCheck(set))
        {
            return;
        }
        string? selected = await PickAsync(actions, receipt: true, save: false);
        if (!Current(revision, set) || selected is null)
        {
            return;
        }

        // From here on a failed read must not leave the ordinary start button armed.
        BeginCheckedRestore();
        revision = _revision;
        byte[] bytes = await Task.Run(() => RecoveryFile.ReadLocal(selected));
        UseReceipt(set, revision, bytes, fromHistory: false);
    }

    private void BeginCheckedRestore()
    {
        _checked = true;
        _toFolder.Load();
        _existing.Load(0);
        _dumps.Load(null);
        SetChanged();
    }

    private void UseReceipt(RestoreSetInfo set, int revision, byte[] bytes, bool fromHistory)
    {
        if (!Current(revision, set))
        {
            return;
        }
        var receipt = RecoveryFile.Read(bytes);
        MatchReceipt(set, receipt);
        _receipt = bytes;
        _consent.Title = fromHistory ? DesktopStrings.RecoveryTrialConsent : DesktopStrings.RecoveryConsent;
        var last = receipt.Sets[^1];
        _receiptInfo.Show(Strings.Format(DesktopStrings.RecoveryLoaded, last.SetName, receipt.Sets.Count,
            last.ManifestSha256), Tone.Plain);
    }

    private void MatchReceipt(RestoreSetInfo set, RecoveryBundle receipt)
    {
        var last = receipt.Sets[^1];
        // A different machine can locate this set by path or store without the original task or destination.
        if (last.RunId != set.Header.RunId || last.TaskId != set.Header.TaskId || last.SetName != set.Header.SetName
            || last.Storage != set.Storage || _byTask.On && (ExportRequest(set) is not { } request
                || !Describe.SameId(last.DestinationId, request.DestinationId)))
        {
            throw new InvalidDataException(Messages.RecoveryUnverified);
        }
    }

    private Task SavePlanAsync(RecoveryActions actions, RestoreSetInfo set, int revision) =>
        _instructions is { } text
            ? SaveFileAsync(actions, set, revision, Encoding.UTF8.GetBytes(text), receipt: false)
            : Task.CompletedTask;

    private async Task SaveFileAsync(RecoveryActions actions, RestoreSetInfo set, int revision, byte[] content, bool receipt)
    {
        string? selected = await PickAsync(actions, receipt, save: true);
        if (!Current(revision, set) || selected is null)
        {
            return;
        }
        string path = OutputPath(selected, receipt ? RecoveryFile.Extension : ".txt");
        string parent = Path.GetDirectoryName(path)!;
        if (_checked && LocalPath(_target.Value)
            && PathNames.Comparer.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(_target.Value))))
        {
            _recoveryIssue.Show(DesktopStrings.RecoveryKeepEmpty, Tone.Error);
            return;
        }
        bool unlocked = await actions.Unlock();
        if (!Current(revision, set))
        {
            return;
        }
        if (!unlocked)
        {
            _recoveryIssue.Show(Strings.PasswordNotTyped, Tone.Error);
            return;
        }
        string? cleanup = null;
        try
        {
            // Publish only a complete file while the same administrator still owns this dialog.
            CheckOutputDirectory(parent);
            string temp = Path.Combine(parent, Path.GetRandomFileName());
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            await using (var output = new FileStream(temp, options))
            {
                cleanup = temp;
                await output.WriteAsync(content);
                output.Flush(flushToDisk: true);
            }
            if (!Current(revision, set))
            {
                return;
            }
            CheckOutputDirectory(parent);
            File.Move(temp, path, overwrite: false);
            cleanup = null;
            _recoveryIssue.Show(receipt ? DesktopStrings.RecoveryExported : DesktopStrings.RecoverySaved, Tone.Ok);
        }
        finally
        {
            if (cleanup is not null)
            {
                try { File.Delete(cleanup); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void CheckOutputDirectory(string path)
    {
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
        {
            throw new IOException(DesktopStrings.RecoveryFileError);
        }
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(DesktopStrings.RecoveryFileError);
            }
        }
    }

    private static bool LocalPath(string path) => Path.IsPathFullyQualified(path) && !BackupEngine.IsNetworkPath(path)
        && !path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith("//", StringComparison.Ordinal)
        && (!OperatingSystem.IsWindows() || path[0] is not ('/' or '\\') && !path.AsSpan(2).Contains(':'))
        && !path.Any(Hidden);

    private static string OutputPath(string selected, string extension)
    {
        if (!LocalPath(selected))
        {
            throw new IOException(DesktopStrings.RecoveryFileError);
        }
        string path = Path.GetFullPath(selected);
        if (!Path.HasExtension(path))
        {
            path += extension;
        }
        if (!extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase)
            || OperatingSystem.IsWindows() && !FilePathLimits.IsWindowsCompatibleName(Path.GetFileName(path)))
        {
            throw new IOException(DesktopStrings.RecoveryFileError);
        }
        return path;
    }

    private async Task<string?> PickAsync(RecoveryActions actions, bool receipt, bool save)
    {
        if (actions.PickFile is { } pick)
        {
            return await pick(receipt, save);
        }

        string extension = receipt ? RecoveryFile.Extension : ".txt";
        var type = new FilePickerFileType(receipt ? DesktopStrings.RecoveryReceipt : DesktopStrings.RecoveryPlan)
        {
            Patterns = ["*" + extension],
        };
        IStorageFile? selected;
        if (save)
        {
            selected = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = receipt ? DesktopStrings.RecoveryExport : DesktopStrings.RecoverySave,
                SuggestedFileName = (receipt ? "backup" : "restore") + extension,
                FileTypeChoices = [type],
                DefaultExtension = extension[1..],
                ShowOverwritePrompt = false,
            });
        }
        else
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = DesktopStrings.RecoveryOpen, AllowMultiple = false, FileTypeFilter = [type],
            });
            selected = files.Count > 0 ? files[0] : null;
        }
        using (selected)
        {
            return selected is null ? null : selected.TryGetLocalPath() ?? string.Empty;
        }
    }
}
