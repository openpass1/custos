using Avalonia.Controls;
using Custos.Core.Agent;
using Custos.Core.Model;
using Custos.Core.Templates;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Build a portable description locally. The service never receives an author key or password.</summary>
internal sealed partial class TemplateAuthorDialog : FormDialog
{
    private readonly Func<bool> _isAdmin;
    private readonly Func<bool, bool, Task<string?>> _pickFile;
    private readonly Func<byte[], TemplateInspection> _inspect;
    private readonly Func<Task<bool>>? _unlock;
    private readonly CancellationToken _accessToken;
    private readonly NoteItem _issue = new(string.Empty, Tone.Error);
    private readonly TextItem _title = new(DesktopStrings.TemplateTitle) { MaxLength = 96 };
    private readonly TextItem _password = new(DesktopStrings.TemplatePassword) { Secret = true };
    private readonly TextItem _repeat = new(Strings.PasswordAgain.TrimEnd(':')) { Secret = true };
    private Action? _previous;
    private Func<Task> _advance = null!;

    internal TemplateAuthorDialog(IReadOnlyList<TaskDefinition> tasks, string? selectedTaskId, Func<bool> isAdmin,
        Func<bool, bool, Task<string?>>? pickFile = null, Func<Task<bool>>? unlock = null,
        Func<byte[], TemplateInspection>? inspect = null, CancellationToken accessToken = default)
        : base(DesktopStrings.TemplateAuthor, 840, sizable: true)
    {
        _isAdmin = isAdmin;
        _pickFile = pickFile ?? PickLocalFileAsync;
        _inspect = inspect ?? TemplateReader.Inspect;
        _unlock = unlock;
        _accessToken = accessToken;
        Back = AddButton(DesktopStrings.ApplicationBack, () =>
        {
            if (!Busy && !_accessToken.IsCancellationRequested)
            {
                ForgetPassword();
                _previous?.Invoke();
            }
            return Task.CompletedTask;
        });
        Closed += (_, _) => ForgetPassword();
        Next.IsDefault = false;
        Choose(tasks, selectedTaskId);
    }

    internal Button Next => OkButton;

    internal Button Back { get; }

    private void Page(string heading, string button, Func<Task> advance, Action? back, params FormItem[] content)
    {
        _advance = advance;
        _previous = back;
        Back.IsVisible = back is not null;
        Next.Content = button;
        AllowOk = true;
        _issue.Show(null);
        Items.Clear();
        Items.Add(new HeadingItem(heading));
        Items.Add(_issue);
        foreach (var item in content)
        {
            Items.Add(item);
        }
        Scroll.ScrollToHome();
    }

    private void RequireAdmin()
    {
        if (_accessToken.IsCancellationRequested || !_isAdmin())
        {
            ForgetPassword();
            throw new TemplateException("access");
        }
    }

    // The monitor notifies on the UI thread. A replacement connection cannot resume this dialog.
    internal void RevokeAccess()
    {
        ForgetPassword();
        Items.Clear();
        Items.Add(_issue);
        Problem(DesktopStrings.TemplateAccess);
        AllowOk = false;
        Next.IsVisible = Back.IsVisible = false;
        CancelButton.Content = Strings.ButtonClose;
    }

    private void ForgetPassword()
    {
        _password.Text = _repeat.Text = string.Empty;
        _password.Reveal = _repeat.Reveal = false;
    }

    private void Problem(string text)
    {
        _issue.Show(text);
        Scroll.ScrollToHome();
    }

    protected override async Task<bool> OkAsync()
    {
        await RunStepAsync(_advance);
        return false;
    }

    private async Task RunStepAsync(Func<Task> action)
    {
        _issue.Show(null);
        Scroll.IsEnabled = Back.IsEnabled = false;
        try
        {
            RequireAdmin();
            await action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && _accessToken.IsCancellationRequested)
        {
            RevokeAccess();
        }
        catch (TemplateException ex)
        {
            Problem(ex.Code switch
            {
                "access" => DesktopStrings.TemplateAccess,
                "unlock" => Strings.PasswordNotTyped,
                "incompatible_client" => DesktopStrings.TemplateUnsupportedVersion,
                "invalid_package" or "invalid_signature" or "unsupported_schema" => DesktopStrings.TemplateBadPackage,
                "revision_overflow" => DesktopStrings.TemplateRevisionLimit,
                "invalid_revision" => DesktopStrings.TemplateRevisionError,
                "wrong_publisher" => DesktopStrings.TemplateWrongPublisher,
                "unsupported_task" or "unsupported_source" => DesktopStrings.TemplateUnsupported,
                "unsupported_capability" => DesktopStrings.TemplateCapability,
                "invalid_selection" => DesktopStrings.TemplateSelection,
                "invalid_mask" => Strings.Format(DesktopStrings.TemplateInvalidMasks, TemplateDocument.MaxMasks),
                "invalid_template" => Strings.Format(DesktopStrings.TemplateInvalid, TemplateDocument.MaxInputs),
                "template_too_large" => DesktopStrings.TemplateLarge,
                "invalid_password" => Strings.Format(DesktopStrings.TemplatePasswordHint, TemplateSigningKey.MinimumPasswordLength),
                "invalid_signing_key" => DesktopStrings.TemplateInvalidKey,
                "signing_key_changed" => DesktopStrings.TemplateKeyChanged,
                "file_exists" => DesktopStrings.TemplateExists,
                "file_path" or "key_write_failed" or "package_write_failed" => DesktopStrings.TemplateWriteFailed,
                _ => DesktopStrings.TemplateFailed,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Picker/provider exceptions can contain private paths. Do not copy them into the interface or log.
            Problem(DesktopStrings.TemplateFailed);
        }
        finally
        {
            Scroll.IsEnabled = Back.IsEnabled = true;
        }
    }

    private void Choose(IReadOnlyList<TaskDefinition> tasks, string? selectedTaskId)
    {
        var choices = new ChoiceItem(DesktopStrings.TemplateBasis, [DesktopStrings.TemplateBlank,
            .. tasks.Select(t => TransferReview.Literal(t.Name))], width: double.NaN);
        var sources = new CheckListItem(120);
        var databases = new CheckListItem(120);
        var filesLabel = new LabelItem(Strings.PageSources, strong: true);
        var dbLabel = new LabelItem(Strings.PageDatabases, strong: true);
        var filters = new CheckItem(DesktopStrings.TemplateCopyFilters);
        var hint = new NoteItem(DesktopStrings.TemplateSelectionHint);
        var unsupported = new NoteItem(string.Empty, Tone.Warning);
        Action? resume = null;
        void Changed()
        {
            resume = null;
            filters.IsEnabled = sources.Items.Any(i => i.On);
            if (!filters.IsEnabled)
            {
                filters.Load(false);
            }
        }
        void Reload()
        {
            _issue.Show(null);
            sources.Items.Clear();
            databases.Items.Clear();
            filters.Load(false);
            var task = choices.Selected > 0 ? tasks[choices.Selected - 1] : null;
            unsupported.Show(task is null || TemplateAuthor.SupportsTask(task) ? null
                : ConfigStore.IsSnapshotTask(task) ? SnapshotWorkspace.LocalSetupHint : DesktopStrings.TemplateUnsupported);
            AllowOk = !unsupported.IsVisible;
            if (task is not null && !unsupported.IsVisible)
            {
                foreach (var source in task.Sources)
                {
                    string kind = source.Kind == SourceKinds.File ? Strings.SourceFile : Strings.SourceFolder;
                    sources.Items.Add(Part(kind, source.Path));
                }
                foreach (var db in task.DbServers)
                {
                    databases.Items.Add(Part(DbEngines.Title(db.Engine), DbEngines.Address(db)));
                }
            }
            filesLabel.IsVisible = sources.IsVisible = filters.IsVisible = sources.Items.Count != 0;
            dbLabel.IsVisible = databases.IsVisible = databases.Items.Count != 0;
            hint.IsVisible = choices.Selected > 0 && !unsupported.IsVisible;
            Changed();
        }
        CheckItem Part(string kind, string local)
        {
            string value = TransferReview.Literal(local);
            string shortName = value.Length > 56 ? "…" + value[^55..] : value;
            return new CheckItem($"{kind} · {shortName}", description: value.Length > 56 ? value : null) { OnChange = Changed };
        }
        void Start()
        {
            Page(DesktopStrings.TemplateChoose, DesktopStrings.TemplateNext, Continue, null,
                new NoteItem(DesktopStrings.TemplateIntro),
                new ButtonItem("file_open", DesktopStrings.TemplateNewRevision, () => OpenRevisionAsync(Start), ButtonLook.Outlined),
                _title, new NoteItem(DesktopStrings.TemplateTitleHint), choices,
                unsupported, hint, filesLabel, sources, dbLabel, databases, filters,
                new InfoItem("lock", DesktopStrings.TemplateLocal, DesktopStrings.TemplatePrivate));
            AllowOk = !unsupported.IsVisible;
        }

        Task Continue()
        {
            string title = _title.Text.Trim();
            if (title.Length == 0)
            {
                _title.Error = Strings.ErrorNameRequired;
                return Task.CompletedTask;
            }
            if (resume is null)
            {
                var initial = choices.Selected == 0
                    ? TemplateAuthor.Create(title, [new TemplateSource("files-1", SourceKinds.Folder, true)], [], new TemplateFilters([], [], []))
                    : TemplateAuthor.FromTask(tasks[choices.Selected - 1], title, Selected(sources), Selected(databases), filters.On);
                resume = Editor(initial, _title, Start);
            }
            resume();
            return Task.CompletedTask;
        }

        var ids = tasks.Select(t => t.Id).ToList();
        choices.Load(selectedTaskId is null ? 0 : ids.IndexOf(selectedTaskId) + 1);
        choices.OnChange = Reload;
        filters.OnChange = Changed;
        Reload();
        Start();
    }

    private async Task OpenRevisionAsync(Action back)
    {
        if (Busy)
        {
            return;
        }
        Busy = true;
        try
        {
            await RunStepAsync(async () =>
            {
                if (await PathAsync(key: false, create: false) is not { } path)
                {
                    return;
                }
                byte[] package = await TemplateReader.ReadAsync(path, _accessToken);
                RequireAdmin();
                TemplateInspection original;
                try
                {
                    original = _inspect(package);
                }
                catch (TemplateException ex) when (ex.Code is "invalid_template" or "invalid_mask")
                {
                    Problem(DesktopStrings.TemplateBadPackage);
                    return;
                }
                if (original.Definition.Revision == int.MaxValue)
                {
                    throw new TemplateException("revision_overflow");
                }
                ReviewOriginal(original, back);
            });
        }
        finally
        {
            Busy = false;
        }
    }

    private void ReviewOriginal(TemplateInspection original, Action back)
    {
        // Keep the new-template draft separate. Revisiting either page cannot change the other draft's identity.
        var title = new TextItem(DesktopStrings.TemplateTitle, original.Definition.Title) { MaxLength = 96 };
        Action? resume = null;
        ShowOriginal();

        void ShowOriginal()
        {
            Page(DesktopStrings.TemplateRevisionSource, DesktopStrings.TemplateNext, Continue, back,
                new NoteItem(DesktopStrings.TemplateRevisionHelp));
            TemplateSummary.AddTo(Items, original.Definition);
            Items.Add(new InfoItem("key", DesktopStrings.TemplatePublisher, original.Publisher));
            Items.Add(new InfoItem("description", DesktopStrings.TemplateDigest, original.Digest));
            Items.Add(title);
            Items.Add(new NoteItem(DesktopStrings.TemplateTitleHint));
        }

        Task Continue()
        {
            if (string.IsNullOrWhiteSpace(title.Text))
            {
                title.Error = Strings.ErrorNameRequired;
                return Task.CompletedTask;
            }
            resume ??= Editor(original.Definition, title, ShowOriginal, original);
            resume();
            return Task.CompletedTask;
        }
    }

    private static int[] Selected(CheckListItem list) =>
        [.. Enumerable.Range(0, list.Items.Count).Where(i => list.Items[i].On)];
}
