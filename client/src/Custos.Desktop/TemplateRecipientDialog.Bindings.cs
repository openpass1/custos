using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

internal sealed partial class TemplateRecipientDialog
{
    // Created only after independent publisher confirmation and the program unlock.
    private EditorContext _context = null!;
    private readonly List<Func<TemplateDatabaseBinding?>> _databases = [];

    private void Bind(byte[] package, TrustedTemplate template, string expectedPublisher, Action back)
    {
        if (_monitor.Snapshot is not { } initial)
        {
            RevokeAccess();
            return;
        }
        // A saved account can keep its ID and display name when another administrator replaces its secret.
        // Only a new account saved through this editor accounts for one configuration revision.
        long revision = initial.ConfigRevision;
        _context = new EditorContext(_monitor) { Owner = this, IsNew = true };
        _context.CredentialsChanged += (_, _) => revision++;
        _databases.Clear();
        var rules = template.Definition;
        bool mixed = rules.Consistency == "quiesce";
        bool roles = rules.Databases.Any(slot => DbEngines.IsSqlDump(slot.Engine));
        var name = new TextItem(DesktopStrings.TemplateTaskName, rules.Title) { MaxLength = 200 };
        var targets = new List<TaskDestination>();
        var schedule = new SchedulePage(_context);
        schedule.LoadFrom(new TaskDefinition { Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false } });

        // Build every input exactly once, in signed order. Back from the next step preserves local values.
        var sources = new List<Func<TemplateFileBinding?>>();
        var fields = new List<FormItem>();
        Page(DesktopStrings.TemplateInputs, DesktopStrings.TemplateNext, ReadInputsAsync, back);
        int start = Items.Count;
        Items.Add(name);
        Items.Add(new NoteItem(DesktopStrings.TemplateBindingHelp));
        Items.Add(new NoteItem(DesktopStrings.TemplateDatabaseCreate, Tone.Caution));
        foreach (var source in rules.Sources)
        {
            sources.Add(AddSource(source));
        }
        foreach (var database in rules.Databases)
        {
            AddDatabase(database);
        }
        fields.AddRange(Items.Skip(start));

        bool Current()
        {
            if (!HasAccess || _monitor.Snapshot is not { } snapshot)
            {
                RevokeAccess();
                return false;
            }
            if (snapshot.ConfigRevision == revision)
            {
                return true;
            }
            if (snapshot.ConfigRevision < revision)
            {
                // The reply to a successful account save arrived before its snapshot.
                Problem(DesktopStrings.TemplateAccountPending);
                return false;
            }
            Bind(package, template, expectedPublisher, back);
            Problem(DesktopStrings.TemplateChanged);
            return false;
        }

        void Inputs()
        {
            Page(DesktopStrings.TemplateInputs, DesktopStrings.TemplateNext, ReadInputsAsync, back);
            foreach (var field in fields)
            {
                Items.Add(field);
            }
        }

        Task ReadInputsAsync()
        {
            if (!Current())
            {
                return Task.CompletedTask;
            }
            name.Error = string.IsNullOrWhiteSpace(name.Text) || name.Text.Any(char.IsControl) ? Strings.ErrorNameRequired : null;
            var files = sources.Select(read => read()).OfType<TemplateFileBinding>().ToList();
            var databases = _databases.Select(read => read()).OfType<TemplateDatabaseBinding>().ToList();
            if (name.HasError || files.Count != sources.Count || databases.Count != _databases.Count)
            {
                Problem(DesktopStrings.TemplateBindingProblem);
                return Task.CompletedTask;
            }
            _context.SetShape(name.Text.Trim(), BackupTypes.Full);
            Destinations();
            return Task.CompletedTask;

            void Destinations()
            {
                // Keep the choices on Back, but require fresh authorization for every preview.
                var check = new CheckItem(DesktopStrings.TemplateCheckConsent);
                var pause = new CheckItem(DesktopStrings.TemplatePauseConsent);
                var global = new CheckItem(DesktopStrings.TemplateRolesConsent);
                Page(DesktopStrings.TemplateTargets, DesktopStrings.TemplateCheck, PreviewAsync, Inputs);
                Items.Add(new NoteItem(DesktopStrings.TemplateDatabaseCreate, Tone.Caution));
                AddTargets(targets, () => check.On = false);
                Items.Add(new HeadingItem(Strings.PageSchedule));
                if (mixed)
                {
                    Items.Add(new NoteItem(DesktopStrings.TemplateManual, Tone.Warning));
                    Items.Add(pause);
                }
                else
                {
                    schedule.Shown();
                    foreach (var field in schedule.Items)
                    {
                        Items.Add(field);
                    }
                }
                if (roles)
                {
                    Items.Add(new NoteItem(DesktopStrings.TemplateRoles, Tone.Warning));
                    Items.Add(global);
                }
                Items.Add(new HeadingItem(DesktopStrings.TemplateServiceCheck));
                Items.Add(new NoteItem(DesktopStrings.TemplateCheckHelp));
                Items.Add(check);
                check.OnChange = pause.OnChange = global.OnChange = () => AllowOk = Ready();
                AllowOk = false;

                bool Ready() => check.On && (!mixed || pause.On) && (!roles || global.On);

                async Task PreviewAsync()
                {
                    if (!Ready() || !Current())
                    {
                        return;
                    }
                    if (targets.Count == 0)
                    {
                        Problem(Strings.ErrorNoDestinations);
                        return;
                    }
                    var input = new TemplateBindings
                    {
                        Name = name.Text.Trim(), Sources = files, Databases = databases, Destinations = [.. targets],
                        QuiesceConfirmed = mixed && pause.On, GlobalRolesConfirmed = roles && global.On,
                    };
                    if (!mixed)
                    {
                        var scratch = new TaskDefinition();
                        if (schedule.SaveTo(scratch) is { } problem)
                        {
                            Problem(problem);
                            return;
                        }
                        input.Schedule = scratch.Schedule;
                    }
                    // Local syntax checks only. The IPC request cannot carry arbitrary task options.
                    var draft = TemplateRecipient.Bind(template, input);
                    if (!await UnlockAsync() || !Current())
                    {
                        return;
                    }

                    check.On = false;
                    var result = await _preview(new TemplatePreviewRequest(package, expectedPublisher, input, revision));
                    if (Current())
                    {
                        ShowPlan(result, draft, rules, Current, Destinations);
                    }
                }
            }
        }
    }

    private Func<TemplateFileBinding?> AddSource(TemplateSource source)
    {
        bool folder = source.Kind == SourceKinds.Folder;
        string type = !folder ? Strings.SourceFile : source.Recursive ? DesktopStrings.TemplateTree : DesktopStrings.TemplateFlat;
        Items.Add(new InfoItem("folder", source.Slot, type));
        TextItem field = null!;
        field = new TextItem(source.Slot)
        {
            ActionIcon = "folder_open",
            ActionTip = Strings.ButtonBrowse,
            Action = async () =>
            {
                if (await PickBindingAsync(source.Slot, folder, field.Text) is { } path && HasAccess)
                {
                    field.Text = path;
                }
            },
        };
        Items.Add(field);
        AccountPicker? account = null;
        if (folder)
        {
            account = new AccountPicker(_context, () => this, Strings.DestinationAccount.TrimEnd(':', ' '));
            if (CustosEdition.IsLinux)
            {
                account.SetKind(CredentialKinds.Windows, Strings.AccountNone);
            }
            account.SelectionChanged += () => account.Choice.Error = null;
            var row = new RowItem(account.Choice, AccountButton(account, CredentialKinds.Windows)) { IsVisible = false };
            field.OnChange = () =>
            {
                account.SelectedId = null;
                account.Choice.Error = null;
                row.IsVisible = BackupEngine.IsNetworkPath(field.Text);
            };
            Items.Add(row);
        }

        return () =>
        {
            bool network = BackupEngine.IsNetworkPath(field.Text);
            field.Error = string.IsNullOrWhiteSpace(field.Text) || field.Text.Any(char.IsControl)
                || PathVariables.HasVariables(field.Text) || (network ? !folder : !Path.IsPathFullyQualified(field.Text))
                ? DesktopStrings.TemplateSourceProblem : null;
            return field.HasError ? null : new TemplateFileBinding(source.Slot, field.Text, network ? account?.SelectedId : null);
        };
    }

    private async Task<string?> PickBindingAsync(string label, bool folder, string? start)
    {
        if (Busy || !HasAccess)
        {
            return null;
        }
        Busy = true;
        try
        {
            if (!await UnlockAsync())
            {
                return null;
            }
            // Never use a manually entered server as the picker's starting folder.
            if (start is not null && BackupEngine.IsNetworkPath(start))
            {
                start = null;
            }
            return _pickBinding is not null ? await _pickBinding(label, folder, start)
                : folder ? await PickFolderAsync(this, label, start) : await PickFileAsync(this, label, start);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_revoked)
            {
                Problem(DesktopStrings.TemplatePickFailed);
            }
            return null;
        }
        finally
        {
            Busy = false;
        }
    }

    // Reuse the editor's destination cards and dialog without exposing its layout or archive controls.
    private void AddTargets(List<TaskDestination> targets, Action changed)
    {
        var cards = new CardsItem(Strings.ErrorNoDestinations);
        var cloud = new NoteItem(DesktopStrings.TemplateCloudZip);
        var plain = new NoteItem(DesktopStrings.TemplatePlainConnection, Tone.Warning);
        Items.Add(cards);
        Items.Add(new ButtonItem("add", Strings.DestinationAddTitle, () => EditAsync(null)));
        Items.Add(cloud);
        Items.Add(plain);
        Refresh();

        void Refresh()
        {
            cards.Fill(targets.Select(target => DestinationsPage.Card(target, _context, () => Safe.Run(() => EditAsync(target)), () =>
            {
                if (!Busy && HasAccess && targets.Remove(target))
                {
                    changed();
                    Refresh();
                }
            })));
            cloud.IsVisible = targets.Any(d => DestinationKinds.IsCloudDrive(d.Kind));
            plain.IsVisible = targets.Any(d => DestinationDialog.PlainConnection(d.Kind, d.Host, d.Endpoint, d.Port));
        }

        async Task EditAsync(TaskDestination? target)
        {
            if (Busy || !HasAccess)
            {
                return;
            }
            Busy = true;
            try
            {
                if (!await UnlockAsync())
                {
                    return;
                }
                var existing = target ?? new TaskDestination { Kind = DestinationKinds.Local };
                TaskDestination? selected;
                if (_editDestination is not null)
                {
                    selected = await _editDestination(existing, target is null);
                }
                else
                {
                    var dialog = new DestinationDialog(_context, existing, target is null, forTemplate: true);
                    selected = await dialog.ShowAsync(this, _monitor) ? dialog.Destination : null;
                }
                if (selected is null || !HasAccess)
                {
                    return;
                }
                if (target is null)
                {
                    targets.Add(selected);
                }
                else
                {
                    targets[targets.IndexOf(target)] = selected;
                }
                changed();
                Refresh();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_revoked)
                {
                    Problem(DesktopStrings.TemplateTargetProblem);
                }
            }
            finally
            {
                Busy = false;
            }
        }
    }
}
