using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core.Ipc;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Drive the real buttons with a scripted local service. No real directories or credentials are opened.</summary>
internal static class ApplicationWizardCheck
{
    internal static bool Run(Action<Window, string> capture)
    {
        var template = new ApplicationWizardTemplate
        {
            Id = Guid.NewGuid().ToString("D"), Revision = 7, Name = "Сайты",
        };
        var other = template with { Id = Guid.NewGuid().ToString("D"), Revision = 4, Name = "Облако" };
        var site = new ApplicationWizardSite { Kind = "wordpress", Root = "/srv/www/shop", ProfileRevision = 1, Ready = true };
        var task = new ApplicationWizardTask
        {
            Id = Guid.NewGuid().ToString("D"), Revision = 12, Name = "Магазин", Root = site.Root, Kind = site.Kind, TemplateId = template.Id,
        };
        var discovery = new ApplicationWizardDiscovery
        {
            Roots = ["/srv/www"], Sites = [site, site with { Kind = "nextcloud", Root = "/srv/www/cloud" }],
            Tasks = [task], Templates = [template, other],
        };
        var plan = new ApplicationWizardPlan
        {
            Name = "Витрина", Root = site.Root, Kind = site.Kind, ProfileRevision = 1,
            ProfileSha256 = "3C74C0E9A07D1112A78D40D9D4693ED6A616F0BD24D72D2E6C405F4A4DC336EE",
            Sources = [site.Root, "/srv/shop-media"], Destinations = ["/mnt/backup/shop"], Engine = "mariadb", Database = "shop",
            Enabled = true, Schedule = "scheduled", Changes = ["new"], Confirmation = new string('b', 64),
        };
        var original = plan with { Name = task.Name };
        var saved = new ApplicationWizardResult { Ok = true, TaskId = Guid.NewGuid().ToString("D") };
        var requests = new List<ApplicationWizardRequest>();
        Task<ApplicationWizardResult> Send(ApplicationWizardRequest request)
        {
            requests.Add(request);
            return Task.FromResult(request.Action switch
            {
                "discover" => new ApplicationWizardResult { Ok = true, Discovery = discovery },
                "plan" => new ApplicationWizardResult { Ok = true, Plan = plan },
                "save" => saved,
                _ => throw new InvalidOperationException(request.Action),
            });
        }

        ApplicationWizardDialog Open(string? id = null)
        {
            var window = new ApplicationWizardDialog(id, Send, basis => basis == template ? "Ежедневно в 23:00" : null);
            window.Show();
            Program.Pump();
            return window;
        }
        var dialog = Open();
        var roots = dialog.Items.OfType<TextItem>().Single();
        capture(dialog, "CUSTOS-6.6-desktop-search");
        roots.Text = "/srv/../etc";
        Click(dialog, DesktopStrings.ApplicationFind);
        bool valid = roots.HasError && requests.Count == 0;
        roots.Text = "/srv/www/";
        Click(dialog, DesktopStrings.ApplicationFind);
        valid &= requests.Single() is { Action: "discover", Roots: ["/srv/www"], OperatorId: null, IncludePresetSchedules: null }
            && !dialog.Items.OfType<SegmentsItem>().Any();
        var name = dialog.Items.OfType<TextItem>().Single();
        var basis = dialog.Items.OfType<ChoiceItem>().Single(c => c.Label == DesktopStrings.ApplicationTemplate);
        name.Text = new string('Я', 81);
        Click(dialog, DesktopStrings.ApplicationPreview);
        valid &= name.HasError && basis.HasError && requests.Count == 1;
        basis.Selected = 1;
        name.Text = plan.Name;
        Program.Pump();
        capture(dialog, "CUSTOS-6.6-desktop-choose");
        Click(dialog, DesktopStrings.ApplicationPreview);
        bool create = requests.Last() == new ApplicationWizardRequest
        {
            Action = "plan", Kind = site.Kind, Root = site.Root, Name = plan.Name, TemplateId = template.Id, TemplateRevision = template.Revision,
        };
        var save = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, DesktopStrings.ApplicationSave));
        create &= WarnsBeforeConsent(dialog) && !save.IsEnabled && !save.IsDefault && save.Opacity < 1;
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
        create &= requests.Count == 2 && dialog.SavedId is null && dialog.IsVisible;
        var consent = dialog.Items.OfType<CheckItem>().Single();
        consent.On = true;
        create &= save.IsEnabled && save.Opacity == 1;
        consent.On = false;
        create &= !save.IsEnabled;
        consent.On = true;
        Click(dialog, DesktopStrings.ApplicationBack);
        dialog.Items.OfType<ChoiceItem>().Single(c => c.Label == DesktopStrings.ApplicationSite).Selected = 1;
        basis.Selected = 2;
        name.Text = "Файловое облако";
        plan = plan with
        {
            Name = name.Text, Root = discovery.Sites[1].Root, Kind = "nextcloud", Manual = true, Schedule = "manual",
            Sources = [discovery.Sites[1].Root], Destinations = ["/mnt/backup/cloud"], Confirmation = new string('c', 64),
        };
        Click(dialog, DesktopStrings.ApplicationPreview);
        create &= WarnsBeforeConsent(dialog) && !dialog.Items.OfType<CheckItem>().Single().On
            && requests.Last() == new ApplicationWizardRequest
            {
                Action = "plan", Kind = plan.Kind, Root = plan.Root, Name = plan.Name, TemplateId = other.Id, TemplateRevision = other.Revision,
            }
            && dialog.Items.OfType<InfoItem>().Any(item => item.Detail == DesktopStrings.ApplicationManual)
            && dialog.Items.OfType<InfoItem>().All(item => item.Detail != original.Destinations.Single());
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Click(dialog, DesktopStrings.ApplicationSave);
        create &= !dialog.IsVisible && dialog.SavedId == saved.TaskId && requests.Last() == new ApplicationWizardRequest
        {
            Action = "save", Confirmation = plan.Confirmation,
        };

        dialog = Open(task.Id);
        Click(dialog, DesktopStrings.ApplicationFind);
        bool fixedTemplate = dialog.Items.OfType<ChoiceItem>().All(c => !c.IsVisible || c.Label != DesktopStrings.ApplicationTemplate)
            && dialog.Items.OfType<InfoItem>().Any(item => item.IsVisible && item.Detail == template.Name);
        plan = original with { Changes = ["sources", "database"], PreviousSources = [site.Root, "/srv/media-2025"], PreviousEngine = "mariadb", PreviousDatabase = "shop_2025" };
        Click(dialog, DesktopStrings.ApplicationPreview);
        bool update = fixedTemplate && WarnsBeforeConsent(dialog) && requests.Last().TemplateId == template.Id
            && requests.Last().ReplaceId == task.Id && requests.Last().ReplaceRevision == task.Revision
            && dialog.Items.OfType<InfoItem>().Any(item => item.Title == Strings.CardSources && item.Detail == string.Join(Environment.NewLine,
                site.Root, Strings.Format(DesktopStrings.ApplicationAdded, "/srv/shop-media"), Strings.Format(DesktopStrings.ApplicationRemoved, "/srv/media-2025")))
            && dialog.Items.OfType<InfoItem>().Any(item => item.Detail == Strings.Format(DesktopStrings.ApplicationCompared, "MariaDB · shop_2025", "MariaDB · shop"))
            && dialog.Items.OfType<InfoItem>().Any(item => item.Detail == plan.Destinations.Single());
        capture(dialog, "CUSTOS-6.6-desktop-review");
        var digest = dialog.Items.OfType<InfoItem>().Single(item => item.Detail == plan.ProfileSha256);
        var toggle = dialog.Items.OfType<ButtonItem>().Single();
        update &= !digest.IsVisible;
        toggle.Press();
        update &= digest.IsVisible;
        toggle.Press();
        update &= !digest.IsVisible;
        saved = new ApplicationWizardResult { Code = "expired" };
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Click(dialog, DesktopStrings.ApplicationUpdate);
        update &= dialog.IsVisible && dialog.SavedId is null && dialog.Items.OfType<NoteItem>().Any(n => n.Text == DesktopStrings.ApplicationExpired);
        discovery = discovery with { Sites = [], Partial = true };
        Click(dialog, DesktopStrings.ApplicationFind);
        plan = plan with { Changes = ["missing"], Sources = [], Database = null, Engine = null, Confirmation = null, Blocked = "unavailable" };
        Click(dialog, DesktopStrings.ApplicationPreview);
        bool blocked = !dialog.Items.OfType<CheckItem>().Any()
            && dialog.Items.OfType<NoteItem>().Any(n => n.Text == DesktopStrings.ApplicationUnavailable)
            && dialog.Items.OfType<NoteItem>().All(n => n.Text != DesktopStrings.ApplicationLogicalWarning);
        Click(dialog, DesktopStrings.ApplicationBack);
        plan = plan with { Sources = [site.Root], Changes = ["unchanged"], Blocked = null };
        Click(dialog, DesktopStrings.ApplicationPreview);
        blocked &= !dialog.Items.OfType<CheckItem>().Any() && requests.Count(r => r.Action == "save") == 2;
        Click(dialog, DesktopStrings.ApplicationBack);
        plan = original with { Changes = ["unchanged"], Confirmation = new string('d', 64) };
        saved = new ApplicationWizardResult { Ok = true, TaskId = task.Id };
        Click(dialog, DesktopStrings.ApplicationPreview);
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Click(dialog, DesktopStrings.ApplicationUpdate);
        update &= !dialog.IsVisible && dialog.SavedId == task.Id && requests.Last() == new ApplicationWizardRequest
        {
            Action = "save", Confirmation = plan.Confirmation,
        };
        using var monitor = new ServiceMonitor();
        ApplicationPresetRequest? added = null;
        var preset = template with { Revision = 1, CanSchedulePreset = true };
        dialog = new ApplicationWizardDialog(null, Send, presetContext: new EditorContext(monitor), addPreset: request =>
        {
            added = request;
            return Task.FromResult(new ApplicationPresetResult(true) { Presets = [preset] });
        }, presetSchedules: true);
        discovery = discovery with { Templates = [other, preset], Sites = [site, site with { Kind = "nextcloud" }], Tasks = [] };
        dialog.Show();
        Program.Pump();
        dialog.Items.OfType<ButtonItem>().Single().Press();
        Program.Pump();
        var fields = dialog.Items.OfType<TextItem>().ToArray();
        fields.Single(f => f.Label == DesktopStrings.ApplicationPresetName).Text = preset.Name;
        fields.Single(f => f.Label == DesktopStrings.ApplicationDb).Text = "shop";
        fields.Single(f => f.Label == Strings.PageDestinations).Text = "/srv/backup/one\n/srv/backup/two";
        Click(dialog, DesktopStrings.ApplicationPresetSave);
        bool setup = added is null;
        dialog.Items.OfType<RowItem>().SelectMany(r => r.Items).OfType<NumberItem>().Single().Text = "3411";
        Program.Pump();
        capture(dialog, "CUSTOS-6.7-desktop-preset");
        Click(dialog, DesktopStrings.ApplicationPresetSave);
        setup &= added is { Action: "add", Spec: { Database: "shop", Port: 3411, Host: "127.0.0.1",
            Folders: ["/srv/backup/one", "/srv/backup/two"], AccountId: null } };
        Click(dialog, DesktopStrings.ApplicationFind);
        var selectedTemplate = dialog.Items.OfType<ChoiceItem>().Single(c => c.Label == DesktopStrings.ApplicationTemplate);
        setup &= selectedTemplate.Selected == 2 && requests.Last().IncludePresetSchedules == true;
        var schedule = dialog.Items.OfType<SegmentsItem>().Single();
        var time = dialog.Items.OfType<TextItem>().Single(t => t.Label != Strings.EditorName);
        bool daily = schedule.IsVisible && schedule.Selected == 0 && !time.IsVisible;
        schedule.Selected = 1;
        time.Text = "04:15";
        selectedTemplate.Selected = 1;
        daily &= !schedule.IsVisible && !time.IsVisible;
        selectedTemplate.Selected = 2;
        var chosenSite = dialog.Items.OfType<ChoiceItem>().Single(c => c.Label == DesktopStrings.ApplicationSite);
        chosenSite.Selected = 1;
        daily &= !schedule.IsVisible && !time.IsVisible;
        chosenSite.Selected = 0;
        daily &= schedule.IsVisible && schedule.Selected == 0 && !time.IsVisible;
        var title = dialog.Items.OfType<TextItem>().Single(t => t.Label == Strings.EditorName).Text;
        plan = original with { Name = title, PresetSchedule = "manual", Schedule = "manual" };
        Click(dialog, DesktopStrings.ApplicationPreview);
        daily &= requests.Last().PresetSchedule == "manual" && dialog.Items.OfType<InfoItem>().Any(i => i.Detail == Strings.ScheduleManual);
        Click(dialog, DesktopStrings.ApplicationBack);
        schedule.Selected = 1;
        time.Text = "25:30";
        int before = requests.Count;
        Click(dialog, DesktopStrings.ApplicationPreview);
        daily &= time.IsVisible && time.HasError && requests.Count == before;
        time.Text = "3:27";
        Click(dialog, DesktopStrings.ApplicationPreview);
        // A service silently discarding the slot must never offer a confirmation.
        daily &= requests.Last().PresetSchedule == "03:27" && !dialog.Items.OfType<CheckItem>().Any();
        plan = plan with { PresetSchedule = "03:27", Schedule = "scheduled" };
        Click(dialog, DesktopStrings.ApplicationPreview);
        daily &= dialog.Items.OfType<InfoItem>().Any(i => i.Detail?.Contains("03:27", StringComparison.Ordinal) == true);
        dialog.Items.OfType<CheckItem>().Single().On = true;
        Click(dialog, DesktopStrings.ApplicationSave);
        daily &= !dialog.IsVisible && requests.Last() == new ApplicationWizardRequest { Action = "save", Confirmation = plan.Confirmation };

        discovery = discovery with { Tasks = [task with { PresetSchedule = "03:27" }] };
        dialog = new ApplicationWizardDialog(task.Id, Send, presetSchedules: true);
        dialog.Show();
        Program.Pump();
        Click(dialog, DesktopStrings.ApplicationFind);
        daily &= dialog.Items.OfType<SegmentsItem>().Single() is { IsVisible: true, Selected: 1 }
            && dialog.Items.OfType<TextItem>().Any(t => t.IsVisible && t.Text == "03:27");
        dialog.Close();
        Console.WriteLine($"Application wizard: inputs={valid}, create and confirm only once={create}, comparison and expiry={update}, refused or incomplete={blocked}, first preset={setup}, schedule={daily}.");
        return valid && create && update && blocked && setup && daily;
    }

    private static bool WarnsBeforeConsent(ApplicationWizardDialog dialog) =>
        dialog.Items.TakeWhile(item => item is not CheckItem).OfType<NoteItem>()
            .Any(note => note.IsVisible && note.Text == DesktopStrings.ApplicationLogicalWarning);

    private static void Click(Window window, string label)
    {
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsVisible && b.IsEnabled && Equals(b.Content, label));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
    }
}
