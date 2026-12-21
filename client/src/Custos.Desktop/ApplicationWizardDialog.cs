using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Scheduling;
using Custos.Core.Text;
using Custos.Gui;
using static Custos.Desktop.SnapshotWorkspace;

namespace Custos.Desktop;

/// <summary>The Linux service owns discovery, the template, the comparison and approval.
/// Only a short-lived confirmation of the displayed plan can cross the save boundary.</summary>
internal sealed partial class ApplicationWizardDialog : FormDialog
{
    private readonly string? _taskId;
    private readonly Func<ApplicationWizardRequest, Task<ApplicationWizardResult>> _send;
    private readonly Func<ApplicationWizardTemplate, string?>? _describeSchedule;
    private readonly bool _presetSchedules;
    private readonly Button _back;
    private readonly TextItem _roots;
    private readonly NoteItem _issue = new(string.Empty, Tone.Error);
    private Func<Task<bool>> _advance = null!;
    private Action? _previous;

    internal ApplicationWizardDialog(string? taskId, Func<ApplicationWizardRequest, Task<ApplicationWizardResult>> send,
        Func<ApplicationWizardTemplate, string?>? describeSchedule = null, EditorContext? presetContext = null,
        Func<ApplicationPresetRequest, Task<ApplicationPresetResult>>? addPreset = null, bool presetSchedules = false)
        : base(DesktopStrings.ApplicationTitle, 700, sizable: true)
    {
        _taskId = taskId;
        _send = send;
        _describeSchedule = describeSchedule;
        _presetSchedules = presetSchedules;
        _presetContext = presetContext;
        _addPreset = addPreset;
        _back = AddButton(DesktopStrings.ApplicationBack, () =>
        {
            if (!Busy)
            {
                _previous?.Invoke();
            }
            return Task.CompletedTask;
        });
        _roots = new TextItem(DesktopStrings.ApplicationRoots)
        {
            Multiline = true, Lines = 2, Placeholder = DesktopStrings.ApplicationDefaultRoots,
            ActionIcon = "folder_open", ActionTip = Strings.ButtonBrowse, Action = PickRootsAsync,
        };
        Search();
    }

    internal string? SavedId { get; private set; }

    private void Page(string heading, string button, Func<Task<bool>> advance, Action? back, params FormItem[] content)
    {
        _previous = back;
        _advance = advance;
        _back.IsVisible = back is not null;
        OkButton.Content = button;
        OkButton.IsDefault = true;
        AllowOk = true;
        Items.Clear();
        Items.Add(new HeadingItem(heading));
        _issue.Show(null);
        Items.Add(_issue);
        foreach (var item in content)
        {
            Items.Add(item);
        }
        Scroll.ScrollToHome();
        ShowError(null);
    }

    protected override async Task<bool> OkAsync()
    {
        _back.IsEnabled = false;
        Scroll.IsEnabled = false;
        _issue.Show(null);
        try
        {
            return await _advance();
        }
        finally
        {
            Scroll.IsEnabled = true;
            _back.IsEnabled = true;
        }
    }

    private async Task<ApplicationWizardResult> SendAsync(ApplicationWizardRequest request)
    {
        var label = OkButton.Content;
        OkButton.Content = DesktopStrings.ApplicationWait;
        try
        {
            return await _send(request);
        }
        catch (PasswordNotTypedException)
        {
            return new ApplicationWizardResult { Code = "password" };
        }
        catch (ServiceUnavailableException)
        {
            // A lost save response does not imply the task was not created.
            return new ApplicationWizardResult { Code = request.Action == "save" ? "unknown_save" : "unavailable" };
        }
        finally
        {
            OkButton.Content = label;
        }
    }

    private void Search()
    {
        Page(DesktopStrings.ApplicationSearch, DesktopStrings.ApplicationFind, DiscoverAsync, null,
            new NoteItem(DesktopStrings.ApplicationSearchHint), _roots,
            new InfoItem("description", DesktopStrings.ApplicationTemplate,
                _taskId is not null ? DesktopStrings.ApplicationKeepTemplate
                : _addPreset is null ? DesktopStrings.ApplicationPrepare : DesktopStrings.ApplicationPresetHint));
        if (_taskId is null && _addPreset is not null && _presetContext is not null)
        {
            if (_newPreset is { } saved)
            {
                Items.Add(new InfoItem("database", DesktopStrings.ApplicationPresetSaved, $"{Literal(saved.Name)} · {saved.Id}"));
            }
            Items.Add(new ButtonItem("add", DesktopStrings.ApplicationPresetAdd, () =>
            {
                PresetPage(_presetContext, _addPreset);
                return Task.CompletedTask;
            }));
        }
    }

    private async Task PickRootsAsync()
    {
        var folders = await PickFoldersAsync(this, DesktopStrings.ApplicationRoots, null, multiple: true);
        if (folders.Count == 0)
        {
            return;
        }
        if (folders.Count > 8 || folders.Any(folder => folder.Any(char.IsControl)))
        {
            _roots.Error = DesktopStrings.ApplicationInvalidRoots;
            return;
        }
        _roots.Text = string.Join(Environment.NewLine, folders);
    }

    private async Task<bool> DiscoverAsync()
    {
        string[] roots = _roots.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(root => root.TrimEnd('/')).Distinct(StringComparer.Ordinal).ToArray();
        if (roots.Length > 8 || roots.Any(root => !root.StartsWith('/') || root.Contains("//", StringComparison.Ordinal)
            || root.Split('/').Any(piece => piece is "." or "..") || root.Any(char.IsControl)
            || PathVariables.HasVariables(root) || Encoding.UTF8.GetByteCount(root) > 1024))
        {
            _roots.Error = DesktopStrings.ApplicationInvalidRoots;
            return false;
        }
        _roots.Error = null;
        var result = await SendAsync(new ApplicationWizardRequest
        {
            Action = "discover", Roots = roots, IncludePresetSchedules = _presetSchedules ? true : null,
        });
        if (result is not { Ok: true, Discovery: { } discovery })
        {
            Problem(result.Code);
            return false;
        }
        var tasks = discovery.Tasks.Where(t => _taskId is null || t.Id == _taskId).ToArray();
        if (_taskId is not null && tasks.Length == 0)
        {
            _issue.Show(DesktopStrings.ApplicationNotLocal);
        }
        else if (discovery.Sites.Length == 0 && tasks.Length == 0 || discovery.Templates.Length == 0)
        {
            string reason = discovery.Templates.Length != 0 ? DesktopStrings.ApplicationNotFound
                : _addPreset is null ? DesktopStrings.ApplicationNoTemplate : DesktopStrings.ApplicationPresetRequired;
            _issue.Show(reason + (discovery.Partial ? " " + DesktopStrings.ApplicationPartial : string.Empty));
        }
        else
        {
            Choose(discovery, tasks);
        }
        return false;
    }

    private void Choose(ApplicationWizardDiscovery discovery, ApplicationWizardTask[] tasks)
    {
        var sites = discovery.Sites;
        var templates = discovery.Templates;
        bool allowNew = _taskId is null && sites.Length > 0;
        var actions = tasks.Select(t => Strings.Format(DesktopStrings.ApplicationReplace, Literal(t.Name))).ToList();
        if (allowNew)
        {
            actions.Insert(0, Strings.NewTaskName);
        }

        var action = new ChoiceItem(DesktopStrings.ApplicationAction, actions, width: double.NaN) { IsVisible = tasks.Length > 0 };
        var site = new ChoiceItem(DesktopStrings.ApplicationSite, [.. sites.Select(s => Site(s.Kind, s.Root))], width: double.NaN);
        var selected = new InfoItem("dns", "");
        var warning = new NoteItem("", Tone.Caution);
        var template = new ChoiceItem(DesktopStrings.ApplicationTemplate,
            [DesktopStrings.ApplicationChooseTemplate, .. templates.Select(t => Literal(t.Name))], width: double.NaN);
        var fixedTemplate = new InfoItem("description", DesktopStrings.ApplicationTemplate);
        var name = new TextItem(Strings.EditorName);
        var schedule = new SegmentsItem(Strings.PageSchedule, [Strings.ScheduleManual, Strings.ScheduleDaily], 0);
        var time = new TextItem(Strings.ScheduleTimes.TrimEnd(':'), width: 140) { Placeholder = "02:00" };
        var dailyHint = new NoteItem(DesktopStrings.ApplicationDailyHint);
        ApplicationWizardTask? Existing() => allowNew && action.Selected == 0 ? null : tasks[action.Selected - (allowNew ? 1 : 0)];
        ApplicationWizardTemplate? Basis(ApplicationWizardTask? task) => task is null
            ? templates.ElementAtOrDefault(template.Selected - 1) : templates.FirstOrDefault(t => t.Id == task.TemplateId);
        void ShowTime()
        {
            time.IsVisible = dailyHint.IsVisible = schedule.IsVisible && schedule.Selected == 1;
            time.Error = null;
        }
        void LoadSchedule()
        {
            var task = Existing();
            schedule.IsVisible = _presetSchedules && Basis(task)?.CanSchedulePreset == true
                && ApplicationPolicy.AllowsRemoteProfile(task?.Kind ?? sites[site.Selected].Kind)
                && (task is null || task.PresetSchedule is not null);
            string? slot = task?.PresetSchedule;
            time.Text = slot is null or ScheduleTypes.Manual ? "" : slot;
            schedule.Load(time.Text.Length == 0 ? 0 : 1);
            ShowTime();
        }
        void Refresh()
        {
            var task = Existing();
            site.IsVisible = task is null;
            var found = task is null ? sites[site.Selected] : sites.FirstOrDefault(s => s.Root == task.Root && s.Kind == task.Kind);
            string root = task?.Root ?? found!.Root;
            string kind = task?.Kind ?? found!.Kind;
            selected.Title = found is null ? Literal(kind) : Profile(kind, found.ProfileRevision, found.External);
            selected.Detail = Literal(root);
            warning.Show(found is null ? DesktopStrings.ApplicationMissing : !found.Ready ? DesktopStrings.ApplicationUnverified : null);
            name.Text = task?.Name ?? $"{DisplayName(kind)} · {Literal(Path.GetFileName(root))}";
            name.Error = null;
            template.IsVisible = task is null;
            template.Load(_newPreset is { } preset ? Array.FindIndex(templates, t => t.Id == preset.Id) + 1
                : templates.Length == 1 ? 1 : 0);
            template.Error = null;
            fixedTemplate.IsVisible = task is not null;
            fixedTemplate.Detail = task is not null && templates.FirstOrDefault(t => t.Id == task.TemplateId) is { } basis
                ? Literal(basis.Name) : null;
            LoadSchedule();
        }
        schedule.OnChange = ShowTime;
        template.OnChange = LoadSchedule;
        action.OnChange = Refresh;
        site.OnChange = Refresh;
        Refresh();
        void ShowChoice()
        {
            Page(DesktopStrings.ApplicationSelect, DesktopStrings.ApplicationPreview, PlanAsync, Search,
                new NoteItem(Strings.Format(DesktopStrings.ApplicationSearched, string.Join(", ", discovery.Roots.Select(Literal)))),
                new NoteItem(DesktopStrings.ApplicationPartial, Tone.Caution) { IsVisible = discovery.Partial },
                action, site, selected, warning, template, fixedTemplate, name, new NoteItem(DesktopStrings.ApplicationTemplateHint));
            if (_presetSchedules)
            {
                Items.Add(schedule);
                Items.Add(time);
                Items.Add(dailyHint);
            }
        }
        ShowChoice();

        async Task<bool> PlanAsync()
        {
            string title = name.Text.Trim();
            name.Error = title.Length == 0 ? Strings.ErrorNameRequired
                : title.Any(char.IsControl) || Encoding.UTF8.GetByteCount(title) > 160 ? DesktopStrings.ApplicationInvalidName : null;
            var task = Existing();
            var basis = Basis(task);
            template.Error = basis is null ? DesktopStrings.ApplicationChooseTemplate : null;
            if (task is not null && basis is null)
            {
                Problem("changed");
            }
            if (name.HasError || basis is null)
            {
                return false;
            }
            string? selectedSchedule = schedule.IsVisible ? ScheduleTypes.Manual : null;
            if (time.IsVisible)
            {
                if (ScheduleCalculator.ParseTime(time.Text) is not { } slot)
                {
                    time.Error = Strings.Format(Strings.ErrorBadTime, time.Text);
                    return false;
                }
                selectedSchedule = slot.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            }
            var request = new ApplicationWizardRequest
            {
                Action = "plan", Name = title, Kind = task?.Kind ?? sites[site.Selected].Kind, Root = task?.Root ?? sites[site.Selected].Root,
                TemplateId = basis.Id, TemplateRevision = basis.Revision, ReplaceId = task?.Id, ReplaceRevision = task?.Revision,
                PresetSchedule = selectedSchedule,
            };
            var result = await SendAsync(request);
            if (result is { Ok: true, Plan: { } plan } && plan.Name == title && plan.Kind == request.Kind && plan.Root == request.Root
                && plan.PresetSchedule == selectedSchedule && (selectedSchedule is null || !plan.Manual && plan.Enabled
                    && plan.Schedule == (selectedSchedule == ScheduleTypes.Manual ? "manual" : "scheduled")))
            {
                Review(plan, basis, task, ShowChoice);
            }
            else
            {
                if (result.Code is "changed" or "expired")
                {
                    Search();
                }
                Problem(result.Code);
            }
            return false;
        }
    }

    private void Review(ApplicationWizardPlan plan, ApplicationWizardTemplate basis, ApplicationWizardTask? previous, Action back)
    {
        string operation = previous is null ? $"{Strings.NewTaskName} · {Literal(plan.Name)}"
            : plan.Name == previous.Name ? Strings.Format(DesktopStrings.ApplicationReplace, Literal(previous.Name))
            : Strings.Format(DesktopStrings.ApplicationRename, Literal(previous.Name), Literal(plan.Name));
        string schedule = plan.Manual ? DesktopStrings.ApplicationManual
            : plan.PresetSchedule is { } time && time != ScheduleTypes.Manual
                ? TaskDescriber.ScheduleWithCatchUp(new() { Type = ScheduleTypes.Daily, Times = [time], CatchUp = false })
            : plan.Schedule == "scheduled" ? _describeSchedule?.Invoke(basis) ?? DesktopStrings.ApplicationScheduled : Strings.ScheduleManual;
        List<FormItem> items =
        [
            new InfoItem("description", operation,
                $"{Profile(plan.Kind, plan.ProfileRevision, plan.External)} · {Literal(plan.Root)}"),
            new NoteItem(string.Join(" · ", plan.Changes.Select(Change)), Tone.Plain),
        ];
        if (plan.Blocked is { } blocked)
        {
            items.Add(new NoteItem(Message(blocked), Tone.Warning));
        }
        if (plan.Sources.Length > 0)
        {
            items.Add(new InfoItem("folder", Strings.CardSources, Sources(plan)));
        }
        else if (plan.PreviousSources is { Length: > 0 } old)
        {
            items.Add(new InfoItem("folder", DesktopStrings.ApplicationPreviousSources, Lines(old)));
        }
        string? oldDb = plan.PreviousDatabase is { } db ? Database(plan.PreviousEngine, db) : null;
        if (plan.Database is { } database)
        {
            string current = Database(plan.Engine, database);
            items.Add(new InfoItem("database", DesktopStrings.ApplicationDb,
                oldDb is null || oldDb == current ? current : Strings.Format(DesktopStrings.ApplicationCompared, oldDb, current)));
        }
        else if (oldDb is not null)
        {
            items.Add(new InfoItem("database", DesktopStrings.ApplicationPreviousDb, oldDb));
        }
        items.Add(new InfoItem("hard_drive", Strings.Format(DesktopStrings.ApplicationTargets, Literal(basis.Name)), Lines(plan.Destinations)));
        items.Add(new InfoItem("schedule", plan.Enabled ? Strings.EditorEnabled : DesktopStrings.ApplicationDisabled, schedule));
        if (plan.ProfileSha256.Length > 0)
        {
            AddFingerprints(items, plan);
        }
        if (plan.Blocked is not null || plan.Confirmation is not { Length: 64 } token || !token.All(char.IsAsciiHexDigitLower)
            || plan.ProfileSha256.Length != 64 || !plan.ProfileSha256.All(char.IsAsciiHexDigitUpper)
            || string.IsNullOrEmpty(plan.Database) || string.IsNullOrEmpty(plan.Engine)
            || plan.Schedule is not ("manual" or "scheduled") || plan.Destinations.Length == 0 || plan.Sources.Length == 0)
        {
            if (plan.Blocked is null)
            {
                items.Add(new NoteItem(DesktopStrings.ApplicationFailed, Tone.Error));
            }
            Page(DesktopStrings.ApplicationCheck, DesktopStrings.ApplicationBack, () =>
            {
                back();
                return Task.FromResult(false);
            }, null, [.. items]);
            return;
        }

        if (plan.Kind != "carbonio")
        {
            items.Add(new NoteItem(DesktopStrings.ApplicationLogicalWarning, Tone.Warning));
        }
        var consent = new CheckItem(DesktopStrings.ApplicationConsent);
        items.Add(consent);
        Page(DesktopStrings.ApplicationCheck, previous is null ? DesktopStrings.ApplicationSave : DesktopStrings.ApplicationUpdate,
            SaveAsync, back, [.. items]);
        // An Enter key used for preview cannot approve a plan.
        OkButton.IsDefault = false;
        AllowOk = false;
        consent.OnChange = () => AllowOk = consent.On;
        async Task<bool> SaveAsync()
        {
            if (!consent.On)
            {
                ShowError(DesktopStrings.SnapshotConsent);
                return false;
            }
            var result = await SendAsync(new ApplicationWizardRequest { Action = "save", Confirmation = token });
            if (result is { Ok: true, TaskId: { } id } && Guid.TryParseExact(id, "D", out _) && (previous is null || id == previous.Id))
            {
                SavedId = id;
                return true;
            }
            // Never replay a one-use confirmation, even after a timeout.
            Search();
            Problem(result.Code);
            return false;
        }
    }

    private void Problem(string? code)
    {
        _issue.Show(Message(code));
        Scroll.ScrollToHome();
    }

    private static string Lines(string[] paths) => string.Join(Environment.NewLine, paths.Select(Literal));

    private static string Sources(ApplicationWizardPlan plan)
    {
        if (plan.PreviousSources is not { Length: > 0 } old)
        {
            return Lines(plan.Sources);
        }
        var current = plan.Sources.Select(path => old.Contains(path, StringComparer.Ordinal) ? Literal(path)
            : Strings.Format(DesktopStrings.ApplicationAdded, Literal(path)));
        var removed = old.Except(plan.Sources, StringComparer.Ordinal)
            .Select(path => Strings.Format(DesktopStrings.ApplicationRemoved, Literal(path)));
        return string.Join(Environment.NewLine, current.Concat(removed));
    }

    private static void AddFingerprints(List<FormItem> items, ApplicationWizardPlan plan)
    {
        var digest = new InfoItem("description", DesktopStrings.ApplicationFingerprint, Literal(plan.ProfileSha256)) { IsVisible = false };
        var previous = plan.PreviousProfileSha256 is { } old && old != plan.ProfileSha256
            ? new InfoItem("description", Strings.Format(DesktopStrings.ApplicationPreviousProfile, plan.PreviousProfileRevision),
                Literal(old)) { IsVisible = false } : null;
        ButtonItem? toggle = null;
        toggle = new ButtonItem("arrow_drop_down", DesktopStrings.ApplicationShowDigest, Toggle, ButtonLook.Text);
        items.Add(toggle);
        if (previous is not null)
        {
            items.Add(previous);
        }
        items.Add(digest);
        Task Toggle()
        {
            digest.IsVisible = !digest.IsVisible;
            if (previous is not null)
            {
                previous.IsVisible = digest.IsVisible;
            }
            toggle!.Text = digest.IsVisible ? DesktopStrings.ApplicationHideDigest : DesktopStrings.ApplicationShowDigest;
            return Task.CompletedTask;
        }
    }

    private static string Database(string? engine, string name) =>
        $"{engine switch { "mariadb" => "MariaDB", "mysql" => "MySQL", "postgresql" => "PostgreSQL", _ => Literal(engine ?? "") }} · {Literal(name)}";

    private static string DisplayName(string kind) => kind switch
    {
        "wordpress" => "WordPress", "dovecot" => "Dovecot", "nextcloud" => "Nextcloud", _ => Literal(kind),
    };

    private static string Site(string kind, string root) => $"{DisplayName(kind)} · {Literal(root)}";

    private static string Profile(string kind, int revision, bool external) =>
        Strings.Format(external ? DesktopStrings.ApplicationExternal : DesktopStrings.ApplicationBuiltIn, DisplayName(kind), revision);

    private static string Change(string code) => code switch
    {
        "new" => DesktopStrings.ApplicationNew,
        "profile" => DesktopStrings.ApplicationProfileChanged,
        "sources" => DesktopStrings.ApplicationSourcesChanged,
        "database" => DesktopStrings.ApplicationDbChanged,
        "storage" => DesktopStrings.ApplicationStorageChanged,
        "schedule" => DesktopStrings.ApplicationScheduleChanged,
        "settings" => DesktopStrings.ApplicationSettingsChanged,
        "unchanged" => DesktopStrings.ApplicationUnchanged,
        "missing" => DesktopStrings.ApplicationMissing,
        _ => DesktopStrings.ApplicationUnverified,
    };

    private static string Message(string? code) => code switch
    {
        "not_allowed" => Strings.ToolAdminsOnly,
        "password" => Strings.PasswordNotTyped,
        "expired" => DesktopStrings.ApplicationExpired,
        "changed" => DesktopStrings.ApplicationChanged,
        "busy" => DesktopStrings.ApplicationBusy,
        "database" => DesktopStrings.ApplicationDatabaseError,
        "storage" => DesktopStrings.ApplicationStorageError,
        "unavailable" => DesktopStrings.ApplicationUnavailable,
        "outside" => DesktopStrings.ApplicationOutside,
        "local_only" => DesktopStrings.ApplicationLocal,
        "too_large" => DesktopStrings.ApplicationLimit,
        "unknown_save" => DesktopStrings.ApplicationUnknownSave,
        _ => DesktopStrings.ApplicationFailed,
    };
}
