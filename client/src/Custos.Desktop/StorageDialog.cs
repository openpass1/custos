using Custos.Core.Backup;
using Custos.Core.Text;
using Custos.Gui;
using Custos.Linux.Analysis;
using static Custos.Desktop.SnapshotWorkspace;

namespace Custos.Desktop;

/// <summary>Local, on-demand mount inventory. A metadata estimate is never a successful snapshot test.</summary>
internal sealed class StorageDialog : FormDialog
{
    private readonly TextItem _paths;
    private readonly Func<StorageQuery, Task<StorageObservation>> _check;

    internal StorageDialog(Func<StorageQuery, Task<StorageObservation>> check)
        : base(DesktopStrings.StorageTitle, 700, sizable: true)
    {
        _check = check;
        _paths = new TextItem(DesktopStrings.StoragePaths)
        {
            Multiline = true, Lines = 3, Placeholder = DesktopStrings.StoragePlaceholder,
            ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse, Action = PickAsync,
            OnChange = ClearReport,
        };
        Items.Add(new NoteItem(DesktopStrings.StorageScope));
        Items.Add(_paths);
        CancelButton.Content = Strings.ButtonClose;
        OkButton.Content = DesktopStrings.StorageCheck;
    }

    private void ClearReport()
    {
        // Never show estimates for a previous selection after edits or a failed refresh.
        while (Items.Count > 2)
        {
            Items.RemoveAt(Items.Count - 1);
        }
        ShowError(null);
    }

    private async Task PickAsync()
    {
        var folders = await PickFoldersAsync(this, DesktopStrings.StoragePaths, null, multiple: true);
        if (folders.Count == 0)
        {
            return;
        }
        // Validate before joining. A newline in a literal filename must not add another request.
        if (folders.Count > StorageQuery.MaxPaths || !folders.All(StorageQuery.ValidPath))
        {
            ClearReport();
            _paths.Error = Strings.Format(DesktopStrings.StorageInvalid, StorageQuery.MaxPaths);
            return;
        }
        _paths.Text = string.Join(Environment.NewLine, folders);
    }

    protected override async Task<bool> OkAsync()
    {
        ClearReport();
        // Quotes, spaces, case and backslashes are significant in Linux names.
        string[] paths = _paths.Text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length > StorageQuery.MaxPaths || !paths.All(StorageQuery.ValidPath))
        {
            _paths.Error = Strings.Format(DesktopStrings.StorageInvalid, StorageQuery.MaxPaths);
            return false;
        }
        _paths.Error = null;
        Scroll.IsEnabled = false;
        OkButton.Content = DesktopStrings.ApplicationWait;
        try
        {
            var report = await _check(new StorageQuery(paths));
            if (report is not { SchemaVersion: 1, Mode: "metadata", SnapshotCreated: false, DatabaseConnectionAttempted: false,
                    Storage: { Paths: not null, Volumes: not null } storage }
                || report.ObservedAt == default || storage.Scope != (paths.Length == 0 ? "overview" : "selected")
                || storage.Volumes.Length > 256 || storage.Paths.Length > StorageQuery.MaxPaths
                || storage.Paths.Any(p => p?.Path is null)
                || storage.Volumes.Any(v => v?.MountPoint is null || v.FileSystem is null)
                || paths.Length > 0 && !paths.SequenceEqual(storage.Paths.Select(p => p.Path), StringComparer.Ordinal))
            {
                ShowError(DesktopStrings.StorageInvalidReply);
                return false;
            }
            Items.Add(new HeadingItem(Strings.Format(DesktopStrings.StorageResult, report.ObservedAt.ToLocalTime().ToString("g", Strings.UiCulture))));
            if (storage.State != "found")
            {
                Items.Add(new NoteItem(DesktopStrings.StorageUnknown, Tone.Warning));
                return false;
            }

            // In overview mode the CLI's suggested application paths are not user selections.
            if (paths.Length != 0)
            {
                foreach (var fact in storage.Paths)
                {
                    string resolved = fact.Resolved is not null && fact.Resolved != fact.Path ? " → " + Literal(fact.Resolved) : "";
                    string mount = fact.MountId is { } id ? $"  ·  #{id}" : "";
                    string? issue = fact.State switch
                    {
                        "found" when fact.MountId is not null => null,
                        "not_found" => DesktopStrings.StorageMissing,
                        "unsupported" => DesktopStrings.StorageRemote,
                        "link_limit" => DesktopStrings.StorageLinkLimit,
                        _ => DesktopStrings.StorageInaccessible,
                    };
                    Items.Add(new InfoItem(issue is null ? "folder" : "warning", Literal(fact.Path) + resolved + mount, issue));
                }
            }
            if (storage.Volumes.Length == 0)
            {
                Items.Add(new NoteItem(DesktopStrings.StorageNoVolumes));
            }
            else
            {
                AppendVolumes(storage.Volumes, 0);
            }
        }
        catch (PasswordNotTypedException)
        {
            // The operator dismissed the password prompt. Leave the paths editable.
        }
        finally
        {
            Scroll.IsEnabled = true;
            OkButton.Content = DesktopStrings.StorageCheck;
        }
        return false;
    }

    private void AppendVolumes(VolumeFact[] volumes, int start)
    {
        int end = Math.Min(start + 12, volumes.Length);
        for (int i = start; i < end; i++)
        {
            var volume = volumes[i];
            string method = volume.Method switch
            {
                SnapshotMethods.Lvm => " · LVM",
                SnapshotMethods.Zfs => " · ZFS",
                _ => "",
            };
            string source = volume.Volume is { Length: > 0 } name ? " · " + Literal(name) : "";
            string title = $"#{volume.MountId}  {Literal(volume.MountPoint)} · {Literal(volume.FileSystem)}{method}{source}";
            string detail = Explain(volume);
            if (volume.BudgetBytes is >= 0 and long budget)
            {
                detail += Environment.NewLine + Strings.Format(DesktopStrings.StorageBudget, Sizes.Format(budget));
            }
            if (volume.GroupFreeBytes is >= 0 and long free)
            {
                detail += Environment.NewLine + Strings.Format(DesktopStrings.StorageAvailable, Sizes.Format(free));
            }
            string icon = volume.Snapshot switch
            {
                "blocked" or "review" => "warning",
                "unknown" => "info",
                _ => "hard_drive",
            };
            Items.Add(new InfoItem(icon, title, detail));
        }
        if (end < volumes.Length)
        {
            Items.Add(new ButtonItem(null, Strings.Format(DesktopStrings.StorageMore, volumes.Length - end), () =>
            {
                Items.RemoveAt(Items.Count - 1);
                AppendVolumes(volumes, end);
                return Task.CompletedTask;
            }));
        }
    }

    private static string Explain(VolumeFact volume) => (volume.Snapshot, volume.Reason) switch
    {
        ("eligible", "lvm_metadata") when volume.Method == SnapshotMethods.Lvm && volume.BudgetBytes > 0 => DesktopStrings.StorageEligible,
        ("review", "low_space") => DesktopStrings.StorageLow,
        ("blocked", "vg_space") => DesktopStrings.StorageBlocked,
        ("blocked", "tool_missing") => DesktopStrings.StorageTools,
        ("blocked", "zfs_bind") => DesktopStrings.StorageBind,
        ("unknown", "subvolumes_unverified") => DesktopStrings.StorageBtrfs,
        ("unknown", "pool_unverified") => DesktopStrings.StorageZfs,
        ("unknown", "thin_pool_unverified") => DesktopStrings.StorageThin,
        ("unknown", "lvm_unverified") => DesktopStrings.StorageLvm,
        ("unsupported", "non_local") => DesktopStrings.StorageRemote,
        ("unsupported", "plain") => DesktopStrings.StoragePlain,
        ("unsupported", "snapshot_source") => DesktopStrings.StorageSource,
        _ => DesktopStrings.StorageUncertain,
    };
}
