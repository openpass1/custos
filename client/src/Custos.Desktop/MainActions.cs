using System.Globalization;
using Avalonia;
using Avalonia.Platform.Storage;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Core.Transfer;
using Custos.Gui;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Desktop;

/// <summary>
/// What the buttons of the main window do: the same requests to the service as the window of Custos.exe (MainForm).
/// Several selected tasks are switched on or off, run, stopped and deleted together; editing and cloning take one.
/// </summary>
internal sealed class MainActions(MainWindow window, MainViewModel vm)
{
    private ServiceMonitor Monitor => vm.Monitor;

    public async Task ControlSystemServiceAsync(SystemServiceAction action)
    {
        if (!vm.CanControlSystemService)
        {
            return;
        }

        vm.SystemServiceBusy = true;
        try
        {
            if (action is SystemServiceAction.Stop or SystemServiceAction.Restart)
            {
                bool restart = action == SystemServiceAction.Restart;
                string text = restart ? DesktopStrings.SystemServiceRestartConfirm : Strings.ServiceStopConfirm;
                if (Monitor.IsConnected && Monitor.Snapshot?.Current is { } current)
                {
                    text += Environment.NewLine + Environment.NewLine + Strings.Format(Strings.ServiceStopRunning, current.TaskName);
                }

                if (!await Dialogs.Ask(window, text, restart ? DesktopStrings.SystemServiceRestart : Strings.MenuServiceStop))
                {
                    return;
                }
            }

            if (await DesktopPlatform.Current.ControlSystemServiceAsync(action))
            {
                vm.Snack(DesktopStrings.SystemServiceDone);
            }
        }
        finally
        {
            vm.SystemServiceBusy = false;
        }
    }

    // The windows for changes ask for the program password before they open, not after a whole task was filled in.
    public async Task CreateAsync()
    {
        if (!vm.CanEdit || (!vm.IsDemo && !await Monitor.EnsureUnlockedAsync()))
        {
            return;
        }

        await OpenEditorAsync(new EditorModel(Monitor, EditorModel.NewTask(Monitor.Snapshot), isNew: true, vm.IsDemo));
    }

    public Task EditAsync() => EditAsync(null);

    public async Task ProfilesAsync()
    {
        if (!vm.ShowsProfiles)
        {
            return;
        }
        var hello = Monitor.Status.Hello;
        bool Admin() => vm.CanManageProfiles && ReferenceEquals(hello, Monitor.Status.Hello);
        var dialog = new ProfileDialog(Admin() ? Request : null, Monitor);
        if (await dialog.ShowAsync(window, Monitor))
        {
            await Dialogs.Show(window, dialog.Unchanged ? DesktopStrings.ProfilesUnchanged : DesktopStrings.ProfilesInstalled);
        }

        async Task<ProfileResponse> Request(ProfileRequest request)
        {
            if (!Admin() || !await Monitor.EnsureUnlockedAsync() || !Admin())
            {
                throw new ServiceUnavailableException(DesktopStrings.ProfilesUnavailable);
            }
            // Never replay an approval after a password prompt or a service restart.
            return await Monitor.RequestAsync(ProfileRequest.Method, request,
                ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse, TimeSpan.FromSeconds(30), retryAfterUnlock: false);
        }
    }

    public async Task AnalyzeStorageAsync()
    {
        if (vm.CanAnalyzeStorage && await Monitor.EnsureUnlockedAsync() && vm.CanAnalyzeStorage)
        {
            var dialog = new StorageDialog(request => Monitor.RequestAsync(StorageQuery.Method, request,
                StorageJson.Default.StorageQuery, StorageJson.Default.StorageObservation, TimeSpan.FromSeconds(30)));
            await dialog.ShowAsync(window, Monitor);
        }
    }

    public async Task AuthorTemplateAsync()
    {
        var hello = Monitor.Status.Hello;
        bool Admin() => vm.CanAuthorTemplate && ReferenceEquals(hello, Monitor.Status.Hello);
        if (Admin() && await Monitor.EnsureUnlockedAsync() && Admin() && Monitor.Snapshot is { } snapshot)
        {
            // Only the program unlock uses the service. Signing and key management stay in this process.
            using var access = new CancellationTokenSource();
            var wizard = new TemplateAuthorDialog(snapshot.Tasks, vm.SelectedDefinition?.Id, Admin,
                unlock: Monitor.EnsureUnlockedAsync, accessToken: access.Token);
            void CheckSession(object? sender, EventArgs e)
            {
                if (!access.IsCancellationRequested && !Admin())
                {
                    access.Cancel();
                    wizard.RevokeAccess();
                }
            }
            Monitor.StatusChanged += CheckSession;
            Monitor.SnapshotChanged += CheckSession;
            try
            {
                await wizard.ShowAsync(window, Monitor);
            }
            finally
            {
                Monitor.StatusChanged -= CheckSession;
                Monitor.SnapshotChanged -= CheckSession;
            }
        }
    }

    public async Task OpenTemplateAsync()
    {
        if (!vm.CanOpenTemplate)
        {
            return;
        }
        var hello = vm.CanExportTasks && Monitor.Snapshot is not null ? Monitor.Status.Hello : null;
        bool Admin() => hello is not null && vm.CanExportTasks && Monitor.Snapshot is not null
            && ReferenceEquals(hello, Monitor.Status.Hello);
        var wizard = new TemplateRecipientDialog(Monitor, Admin, Monitor.EnsureUnlockedAsync,
            request => Monitor.RequestAsync(PipeProtocol.Methods.TemplatePreview, request,
                IpcJsonContext.Default.TemplatePreviewRequest, IpcJsonContext.Default.TemplatePreviewResult,
                TimeSpan.FromMinutes(6), retryAfterUnlock: false),
            request => Monitor.RequestAsync(PipeProtocol.Methods.TemplateApply, request,
                IpcJsonContext.Default.TemplateApplyRequest, IpcJsonContext.Default.TaskSaveResult,
                TimeSpan.FromMinutes(6), retryAfterUnlock: false),
            status: request => Monitor.RequestAsync(PipeProtocol.Methods.TemplateStatus, request,
                IpcJsonContext.Default.TemplateStatusRequest, IpcJsonContext.Default.TemplateStatusResult,
                TimeSpan.FromSeconds(30), retryAfterUnlock: false));
        void CheckSession(object? sender, EventArgs e)
        {
            if (hello is not null && !Admin())
            {
                wizard.RevokeAccess();
            }
        }
        Monitor.StatusChanged += CheckSession;
        Monitor.SnapshotChanged += CheckSession;
        try
        {
            if (await wizard.ShowAsync(window, Monitor) && wizard.SavedId is { } id)
            {
                vm.SelectWhenShown(id);
                vm.Snack(wizard.ChangedTask ? DesktopStrings.TemplateChangeSaved : DesktopStrings.TemplateCreated);
            }
        }
        finally
        {
            Monitor.StatusChanged -= CheckSession;
            Monitor.SnapshotChanged -= CheckSession;
        }
    }

    public async Task CreateApplicationAsync()
    {
        if (vm.CanPlanApplication && await Monitor.EnsureUnlockedAsync())
        {
            await PlanApplicationAsync(null);
        }
    }

    private async Task PlanApplicationAsync(string? taskId)
    {
        if (!vm.CanPlanApplication)
        {
            return;
        }
        bool presets = taskId is null && Monitor.Snapshot?.ApplicationPresetSupported == true;
        var dialog = new ApplicationWizardDialog(taskId, request => Monitor.RequestAsync(ApplicationWizardRequest.Method,
            request, ApplicationWizardJson.Default.ApplicationWizardRequest, ApplicationWizardJson.Default.ApplicationWizardResult,
            TimeSpan.FromMinutes(2)), template => Monitor.Snapshot?.Tasks.FirstOrDefault(t =>
                t.Id == template.Id && t.Revision == template.Revision) is { } basis
                    ? TaskDescriber.ScheduleWithCatchUp(basis.Schedule) : null,
            presets ? new EditorContext(Monitor) : null,
            presets ? request => Monitor.RequestAsync(ApplicationPresetRequest.Method, request,
                ApplicationPresetJson.Default.ApplicationPresetRequest, ApplicationPresetJson.Default.ApplicationPresetResult,
                TimeSpan.FromMinutes(1)) : null,
            presetSchedules: Monitor.Snapshot?.ApplicationPresetScheduleSupported == true);
        if (await dialog.ShowAsync(window, Monitor) && dialog.SavedId is { } id)
        {
            vm.SelectWhenShown(id);
            vm.Snack(Strings.Format(DesktopStrings.ApplicationSaved, Strings.ToolRun));
        }
    }

    public Task ConfigurePathsAsync() => EditAsync(Strings.PageDestinations);

    public Task ConfigureArchiveAsync() => EditAsync(Strings.PageArchive);

    public async Task MigrateSnapshotAsync()
    {
        if (vm.Card is not { CanMigrateSnapshot: true } card || !vm.CanEditOne || !await Monitor.EnsureUnlockedAsync()
            || Monitor.Snapshot?.Tasks.FirstOrDefault(t => Describe.SameId(t.Id, card.TaskId)) is not
                { Sources: [{ Kind: SourceKinds.Ssh, SnapshotGrantId: null } bash] } old)
        {
            return;
        }
        if (await SnapshotSourceDialog.OpenAsync(window, Monitor, bash) is not { Source: not null, Selected: { } connection })
        {
            return;
        }

        var draft = connection.CreateDraft(vm.UniqueName(Strings.Format(DesktopStrings.SnapshotDraft, old.Name)));
        var editor = new EditorModel(Monitor, draft, isNew: true);
        editor.Open(Strings.PageDestinations);
        await OpenEditorAsync(editor);
    }

    public Task ManageSnapshotCopiesAsync() => vm.Card is { CanManageSnapshotCopies: true } card
        ? SnapshotRotationDialog.OpenAsync(window, Monitor, card.TaskId, vm.Snack) : Task.CompletedTask;

    public async Task ReviewSnapshotAsync()
    {
        if (vm.Card is not { CanReviewSnapshot: true } card || !vm.CanEditOne || !await Monitor.EnsureUnlockedAsync()
            || Monitor.Snapshot?.Tasks.FirstOrDefault(t => Describe.SameId(t.Id, card.TaskId)) is not
                { Sources: [{ SnapshotGrantId: not null }] } task)
        {
            return;
        }

        await SnapshotWorkspace.RetryAsync(window, Monitor, task, vm.Snack);
    }

    private async Task EditAsync(string? page)
    {
        if (vm.SelectedDefinition is not { } task)
        {
            return;
        }

        if (!vm.CanEdit)
        {
            vm.Snack(Strings.ToolAdminsOnly);
            return;
        }

        if (!vm.IsDemo && !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        // Keep the task that was selected when the editor was requested, updating its revision after unlock.
        if (Monitor.Snapshot?.Tasks.FirstOrDefault(t => Describe.SameId(t.Id, task.Id)) is { } current)
        {
            if (current.Application is { } application)
            {
                if (ApplicationPolicy.IsLogical(application))
                {
                    await PlanApplicationAsync(current.Id);
                }
                return;
            }
            var editor = new EditorModel(Monitor, current, isNew: false, vm.IsDemo);
            if (page is not null)
            {
                editor.Open(page);
            }

            await OpenEditorAsync(editor);
        }
    }

    /// <summary>A copy of the selected task, switched off, with a name of its own; it is selected once it is there.</summary>
    public async Task CloneAsync()
    {
        if (vm.SelectedDefinition is not { } task || !vm.CanClone || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        if (Monitor.Snapshot?.Tasks.FirstOrDefault(t => Describe.SameId(t.Id, task.Id)) is not { Application: null } current)
        {
            return;
        }

        var copy = current.Clone();
        copy.Id = TaskDefinition.NewId();
        copy.Name = vm.UniqueName(Strings.Format(Strings.CloneName, current.Name));
        copy.Enabled = false;
        copy.Revision = 0;
        copy.UpdatedAt = null;
        copy.UpdatedBy = null;
        foreach (var source in copy.Sources)
        {
            source.Id = TaskDefinition.NewId();
        }

        foreach (var destination in copy.Destinations)
        {
            destination.Id = TaskDefinition.NewId();
        }

        foreach (var server in copy.DbServers)
        {
            server.Id = TaskDefinition.NewId();
        }

        if (Core.CustosEdition.IsLinux)
        {
            LinuxEditorPaths.NormalizeShares(copy);
        }

        if (copy.Sources.Any(s => s.SnapshotGrantId is not null))
        {
            await OpenEditorAsync(new EditorModel(Monitor, copy, isNew: true));
            return;
        }

        var result = await Monitor.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = copy },
            IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult);
        vm.SelectWhenShown(result.Task.Id);
    }

    public async Task TestAsync()
    {
        if (!vm.CanTest || vm.SelectedTask is not { } selected || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        if (await SnapshotWorkspace.CheckSourceAsync(window, Monitor, selected.TaskId))
        {
            return;
        }
        var result = await Monitor.RequestAsync(PipeProtocol.Methods.TaskTest, new TaskRequest { TaskId = selected.TaskId },
            IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
        if (!result.Ok)
        {
            await Dialogs.Show(window, result.Message ?? Strings.ProblemNoAnswer);
            return;
        }

        if (vm.SelectedTask?.TaskId == selected.TaskId)
        {
            vm.ShowSelectedJournal();
        }

        vm.Snack(DesktopStrings.TaskTestQueued);
    }

    public async Task DeleteAsync()
    {
        var tasks = vm.SelectedDefinitions;
        if (tasks.Count == 0 || !vm.CanDelete)
        {
            return;
        }

        string question = tasks.Count == 1 ? Strings.Format(Strings.ConfirmDelete, tasks[0].Name) : Strings.Format(Strings.ConfirmDeleteMany, tasks.Count);
        if (!await Dialogs.Ask(window, question, Strings.ToolDelete) || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        foreach (var task in tasks)
        {
            await Monitor.RequestAsync(PipeProtocol.Methods.TaskDelete, new TaskRequest { TaskId = task.Id },
                IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
        }
    }

    /// <summary>Switches the selected tasks on (when one of them is off) or off, with one request.</summary>
    public async Task ToggleAsync()
    {
        bool enabled = vm.ToggleOn;
        var tasks = vm.SelectedDefinitions.Where(t => t.Enabled != enabled).ToList();
        if (tasks.Count == 0 || !vm.CanEdit || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        var issues = new List<string>();
        var applicationTasks = tasks.Where(t => t.Application is not null).ToList();
        if (applicationTasks.Count > 0)
        {
            issues.Add(string.Join(", ", applicationTasks.Select(t => t.Name)) + Environment.NewLine + DesktopStrings.ApplicationToggle);
            tasks = tasks.Except(applicationTasks).ToList();
        }
        var snapshotTasks = tasks.Where(t => t.Sources.Any(s => s.SnapshotGrantId is not null)).ToList();
        if (snapshotTasks.Count > 0)
        {
            if (vm.Selection.Count == 1 && Monitor.Status.Hello?.IsAdmin == true)
            {
                var change = snapshotTasks[0].Clone();
                change.Enabled = enabled;
                await OpenEditorAsync(new EditorModel(Monitor, change, isNew: false));
                return;
            }
            issues.Add(string.Join(", ", snapshotTasks.Select(t => t.Name)) + Environment.NewLine + DesktopStrings.SnapshotToggle);
            tasks = tasks.Except(snapshotTasks).ToList();
        }
        if (enabled && Core.CustosEdition.IsLinux)
        {
            var incompatible = tasks.Where(LinuxEditorPaths.HasUnsupportedPath).ToList();
            if (incompatible.Count > 0)
            {
                issues.Add(string.Join(", ", incompatible.Select(task => task.Name)) + "\n" + DesktopStrings.LinuxTaskUnsupportedPaths);
                tasks = tasks.Except(incompatible).ToList();
            }
        }

        if (tasks.Count > 0)
        {
            var ids = tasks.Select(task => task.Id).ToList();
            var result = await Monitor.RequestAsync(PipeProtocol.Methods.TasksEnable, new TasksEnableRequest { TaskIds = ids, Enabled = enabled },
                IpcJsonContext.Default.TasksEnableRequest, IpcJsonContext.Default.TasksEnableResult);
            issues.AddRange(result.Problems);
        }

        if (issues.Count > 0)
        {
            await Dialogs.Show(window, Strings.TasksNotChanged + "\n\n" + string.Join("\n", issues));
        }
    }

    /// <summary>The selected tasks that neither run nor wait, one after another in the order of the list: the
    /// service queues them.</summary>
    public async Task RunAsync()
    {
        var snapshot = Monitor.Snapshot;
        var current = snapshot?.Current;
        // Count the original selection, even if every other task in it is already running.
        bool individual = vm.Selection.Count == 1;
        var tasks = vm.SelectedDefinitions.Where(t => !IsWaiting(t, snapshot) && !(current is not null && Describe.SameId(t.Id, current.TaskId))).ToList();
        var messages = new List<string>();
        foreach (var task in tasks)
        {
            var request = TaskRequest.ForRun(task, individual);
            if (request is null)
            {
                messages.Add(Strings.Format(DesktopStrings.ApplicationSkipped, task.Name));
                continue;
            }

            if (request.Approval is not null)
            {
                if (Monitor.Status.Hello?.IsAdmin != true)
                {
                    vm.Snack(DesktopStrings.ApplicationManual);
                    return;
                }

                if (!await Dialogs.Ask(window, Strings.Format(DesktopStrings.ApplicationConfirm, task.Name, task.Application!.Kind), Strings.ToolRun))
                {
                    return;
                }
            }

            var result = await Monitor.RequestAsync(PipeProtocol.Methods.TaskRun, request,
                IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult);
            if (!result.Ok && result.Message is { } message)
            {
                messages.Add(tasks.Count == 1 ? message : task.Name + ": " + message);
            }
        }

        if (messages.Count == 1)
        {
            vm.Snack(messages[0]);
        }
        else if (messages.Count > 1)
        {
            await Dialogs.Show(window, string.Join("\n", messages));
        }
    }

    /// <summary>Stops the selected tasks that run or wait; with nothing selected, the run in progress.</summary>
    public async Task StopAsync()
    {
        var snapshot = Monitor.Snapshot;
        var current = snapshot?.Current;
        var tasks = vm.SelectedDefinitions;
        List<string?> ids = tasks.Count == 0
            ? [null]
            : [.. tasks.Where(t => IsWaiting(t, snapshot) || (current is not null && Describe.SameId(t.Id, current.TaskId))).Select(t => (string?)t.Id)];
        foreach (string? taskId in ids)
        {
            await Monitor.RunControlAsync(PipeProtocol.Methods.RunStop, taskId);
        }
    }

    public async Task PauseAsync()
    {
        if (Monitor.Snapshot?.Current is { } current)
        {
            await Monitor.RunControlAsync(vm.IsPaused ? PipeProtocol.Methods.RunResume : PipeProtocol.Methods.RunPause, current.TaskId);
        }
    }

    /// <summary>
    /// The theme of the CUSTOS settings: one for all users of the computer, so it is saved in the service like the
    /// rest of the settings (administrators, and the program password when one is set).
    /// </summary>
    public async Task SetThemeAsync(string theme)
    {
        if (!vm.ShowsSettings)
        {
            return;
        }

        if (vm.IsDemo)
        {
            vm.SetDemoTheme(theme);
            return;
        }

        if (Monitor.Snapshot?.Settings is not { } current || current.Theme == theme)
        {
            return;
        }

        if (!Monitor.CanEdit)
        {
            vm.Snack(DesktopStrings.ThemeAdminsOnly);
            return;
        }

        if (!await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        // A copy: the snapshot keeps what the service said until it says otherwise.
        var json = IpcJsonContext.Default.AgentSettings;
        var settings = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(current, json), json)!;
        settings.Theme = theme;
        await Monitor.RequestAsync(PipeProtocol.Methods.SettingsSave, new SettingsSaveRequest { Settings = settings },
            IpcJsonContext.Default.SettingsSaveRequest, IpcJsonContext.Default.OkResult);
    }

    /// <summary>«Импорт заданий из файла»: a file of «Экспорт заданий» (section 9a), all its tasks.</summary>
    public async Task ImportAsync()
    {
        if (!vm.CanImportTasks || Monitor.Snapshot is not { } snapshot || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.ImportFileTitle,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("CUSTOS") { Patterns = ["*.json"] }, FilePickerFileTypes.All],
        });
        if ((files.Count > 0 ? files[0].TryGetLocalPath() : null) is not { } path)
        {
            return;
        }

        ExportFile file;
        try
        {
            file = TaskExport.Read(await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is ExportException or IOException or UnauthorizedAccessException)
        {
            await Dialogs.Show(window, Strings.Format(Strings.ImportFileCannotRead, ex.Message));
            return;
        }

        if (await TaskTransferDialog.ImportAsync(window, snapshot, file, allowAccounts: true) is not { } build)
        {
            return;
        }

        var unsupportedPaths = new List<string>();
        if (Core.CustosEdition.IsLinux)
        {
            foreach (var task in build.Request.Tasks)
            {
                LinuxEditorPaths.NormalizeShares(task);
                if (LinuxEditorPaths.HasUnsupportedPath(task))
                {
                    task.Enabled = false;
                    unsupportedPaths.Add(task.Name);
                }
            }
        }

        await Monitor.RequestAsync(PipeProtocol.Methods.TasksImport, build.Request, IpcJsonContext.Default.TasksImportRequest, IpcJsonContext.Default.OkResult);
        string text = TransferReview.Completed(build);

        if (unsupportedPaths.Count > 0)
        {
            text += "\n\n" + Strings.Format(DesktopStrings.LinuxImportUnsupportedPaths, string.Join(", ", unsupportedPaths));
        }

        await Dialogs.Show(window, text);
    }

    /// <summary>«Экспорт заданий в файл»: all tasks, with the passwords when an export password is given. The stored
    /// passwords leave the service only this way: administrators only (section 9a).</summary>
    public async Task ExportAsync()
    {
        if (!vm.CanExportTasks || Monitor.Snapshot is not { } snapshot || !await Monitor.EnsureUnlockedAsync())
        {
            if (vm.ShowsTaskManagement && Monitor.IsConnected && Monitor.Status.Hello?.IsAdmin != true)
            {
                vm.Snack(Strings.ToolAdminsOnly);
            }

            return;
        }

        if (await TaskTransferDialog.ExportAsync(window, snapshot) is not { } request)
        {
            return;
        }

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Strings.ExportTitle,
            SuggestedFileName = string.Create(CultureInfo.InvariantCulture, $"custos-tasks-{Safe(snapshot.ComputerName)}-{DateTime.Today:yyyy-MM-dd}.json"),
            DefaultExtension = "json",
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        var result = await Monitor.RequestAsync(PipeProtocol.Methods.TasksExport, request, IpcJsonContext.Default.TasksExportRequest, IpcJsonContext.Default.TasksExportResult);
        try
        {
            await File.WriteAllTextAsync(path, result.Content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.Show(window, Strings.Format(Strings.ExportCannotWrite, ex.Message));
            return;
        }

        string text = Strings.Format(request.Password is null ? Strings.ExportDone : Strings.ExportDoneSecrets, result.Tasks, path);
        if (result.Unreadable.Count > 0)
        {
            text += "\n\n" + Strings.Format(Strings.ExportUnreadable, string.Join(", ", result.Unreadable));
        }

        await Dialogs.Show(window, text);

        static string Safe(string name) => new([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
    }

    /// <summary>«Импорт из Cobian Backup»: the tasks of Cobian Backup 11, added switched off.</summary>
    public async Task CobianImportAsync()
    {
        if (!vm.ShowsCobianImport || !vm.CanImportTasks || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        await new CobianImportDialog(Monitor).ShowAsync(window);
    }

    /// <summary>«Восстановить»: administrators only, with the program password when one is set (section 6.11).</summary>
    public async Task RestoreAsync()
    {
        var taskId = vm.RestoreTaskId;
        var hello = Monitor.Status.Hello;
        bool Admin() => !vm.IsDemo && vm.CanRestore && hello is { IsAdmin: true }
            && ReferenceEquals(hello, Monitor.Status.Hello);
        if (!vm.CanRestore || (!vm.IsDemo && (!await Monitor.EnsureUnlockedAsync() || !Admin())))
        {
            return;
        }

        if (vm.IsDemo || CustosEdition.IsLegacy || CustosEdition.IsMac)
        {
            await new RestoreDialog(Monitor, taskId).ShowAsync(window, Monitor);
            return;
        }

        var recovery = new RecoveryActions(Admin, Monitor.EnsureUnlockedAsync,
            request => Monitor.RequestAsync(PipeProtocol.Methods.RecoveryExport, request,
                IpcJsonContext.Default.RecoveryExportRequest, IpcJsonContext.Default.RecoveryExportResult,
                TimeSpan.FromMinutes(5), retryAfterUnlock: false),
            request => Monitor.RequestAsync(PipeProtocol.Methods.RecoveryPreview, request,
                IpcJsonContext.Default.RecoveryRequest, IpcJsonContext.Default.RecoveryPreviewResult,
                TimeSpan.FromMinutes(5), retryAfterUnlock: false),
            request => Monitor.RequestAsync(PipeProtocol.Methods.RecoveryStart, request,
                IpcJsonContext.Default.RecoveryRequest, IpcJsonContext.Default.RestoreStartResult,
                TimeSpan.FromMinutes(10), retryAfterUnlock: false));
        var dialog = new RestoreDialog(Monitor, taskId, recovery);
        void CheckSession(object? sender, EventArgs e)
        {
            if (!Admin())
            {
                dialog.RevokeAccess();
            }
        }
        Monitor.StatusChanged += CheckSession;
        Monitor.SnapshotChanged += CheckSession;
        try
        {
            await dialog.ShowAsync(window, Monitor);
        }
        finally
        {
            Monitor.StatusChanged -= CheckSession;
            Monitor.SnapshotChanged -= CheckSession;
        }
    }

    /// <summary>«Обновить»: the service downloads the version from GitHub, checks it and installs it.</summary>
    public async Task InstallUpdateAsync()
    {
        if (!vm.ShowsSettings || Monitor.Snapshot?.ProgramUpdate is not { Available: true, ManagedByPackage: false, ManagedBySite: false, Latest: not null } update
            || !await Dialogs.Ask(window, Strings.Format(Strings.UpdateAsk, Describe.UpdateVersion(update)), Strings.UpdateInstall, Strings.ButtonCancel)
            || !await Monitor.EnsureUnlockedAsync())
        {
            return;
        }

        var result = await Monitor.RequestAsync(PipeProtocol.Methods.ProgramUpdate, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.OkResult, TimeSpan.FromMinutes(15));
        await Dialogs.Show(window, result.Ok ? result.Message ?? Strings.UpdateInstalling : result.Message ?? Strings.ProblemNoAnswer);
    }

    /// <summary>«Все настройки»: everyone may look; the window asks for the program password before a change is sent.</summary>
    public async Task SettingsAsync()
    {
        if (!vm.CanOpenSettings)
        {
            return;
        }

        var dialog = new SettingsDialog(Monitor, vm.Ui);
        if (await dialog.ShowAsync(window, Monitor) && dialog.LanguageChanged && Application.Current is App app)
        {
            app.RefreshInterfaceLanguage();
        }
    }

    private async Task OpenEditorAsync(EditorModel model)
    {
        var editor = new EditorWindow(model);
        ScreenFit.Limit(editor, window);

        await editor.ShowDialog(window);
        if (editor.Saved is not { } saved)
        {
            return;
        }

        if (model.IsDemo && Monitor.Snapshot is { } snapshot)
        {
            // The made-up tasks have no service: the window keeps the change itself.
            int index = snapshot.Tasks.FindIndex(t => t.Id == saved.Id);
            if (index >= 0)
            {
                snapshot.Tasks[index] = saved;
            }
            else
            {
                snapshot.Tasks.Add(saved);
            }

            Monitor.SimulateSnapshot(snapshot);
        }

        vm.SelectWhenShown(saved.Id);
    }

    /// <summary>Whether the task waits in the queue.</summary>
    private static bool IsWaiting(TaskDefinition task, AgentSnapshot? snapshot) =>
        snapshot?.States.FirstOrDefault(s => Describe.SameId(s.TaskId, task.Id))?.Queued == true;
}
