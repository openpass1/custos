using Avalonia.Controls;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Transfer;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>Review the exact tasks before requesting passwords or writing anything.</summary>
internal sealed class TaskTransferDialog : FormDialog
{
    internal CheckItem Details { get; } = new(Strings.TransferSettings);
    internal CheckItem? Extra { get; }
    internal CheckItem? Secrets { get; }
    internal CheckItem? Trust { get; }
    internal CheckItem? Replace { get; }
    internal CheckItem? BindAccounts { get; }
    internal CheckItem? KeepEnabled { get; }

    internal TaskTransferDialog(AgentSnapshot snapshot, TasksExportRequest selection) : base(Strings.ExportTitle, 700, sizable: true)
    {
        OkButton.IsDefault = false;
        OkButton.Content = Strings.ExportSave;
        Items.Add(new NoteItem(Strings.TransferWarning, Tone.Warning));
        var selected = snapshot.Tasks.Where(t => selection.TaskIds.Contains(t.Id)).ToList();
        Items.Add(new LabelItem(Strings.Format(Strings.ExportChosen, selected.Count, snapshot.Tasks.Count), strong: true));
        ShowTasks(selected.Select(t => (t, (ImportItem?)null)), snapshot.Credentials);
        // Only a fully portable list can offer a whole-machine migration.
        if (selected.Count == snapshot.Tasks.Count)
        {
            var used = TaskExport.UsedCredentialIds(selected);
            Extra = OfferExtra([.. snapshot.Credentials.Where(c => TaskExport.IsListed(c.Kind) && !used.Contains(c.Id))]);
        }
        Secrets = new CheckItem(Strings.ExportProtect);
        Items.Add(Secrets);
        var note = new NoteItem(Strings.ExportNoSecretsNote);
        Items.Add(note);
        Secrets.OnChange = () => note.Text = Secrets.On ? Strings.ExportSecretsNote : Strings.ExportNoSecretsNote;
    }

    internal TaskTransferDialog(AgentSnapshot snapshot, TaskImport plan, bool allowAccounts) : base(Strings.ImportFileTitle, 700, sizable: true)
    {
        OkButton.IsDefault = false;
        OkButton.Content = Strings.ImportButton;
        Items.Add(new NoteItem(Strings.TransferWarning, Tone.Warning));
        Items.Add(new NoteItem(Strings.ImportFileNote));
        Items.Add(new LabelItem(Strings.Format(Strings.ImportFileFound, plan.Items.Count), strong: true));
        ShowTasks(plan.Items.Select(i => (i.Task, (ImportItem?)i)), snapshot.Credentials.Concat(plan.File.Credentials));
        if (allowAccounts)
        {
            Extra = OfferExtra(plan.SpareAccounts);
            if (plan.File.Secrets is not null)
            {
                Secrets = new CheckItem(Strings.ImportOpenSecrets, on: true);
                Items.Add(Secrets);
            }
        }
        Items.Add(new NoteItem(Strings.ImportDisabled));
        KeepEnabled = new CheckItem(Strings.ImportEnabled);
        Items.Add(KeepEnabled);
        bool incompatible = plan.Items.Any(i => i.IncompatibleAccount);
        int replaced = plan.Items.Count(i => i.Here is not null);
        if (replaced > 0)
        {
            Replace = new CheckItem(Strings.Format(Strings.ImportReplace, replaced)) { OnChange = CheckConsent };
            Items.Add(Replace);
        }
        if (!incompatible && plan.Items.Any(i => i.LocalAccounts.Count > 0))
        {
            BindAccounts = new CheckItem(Strings.TransferBindAccounts) { OnChange = CheckConsent };
            Items.Add(BindAccounts);
        }
        Trust = new CheckItem(Strings.ImportTrust) { OnChange = CheckConsent };
        Items.Add(Trust);
        CheckConsent();

        void CheckConsent() => AllowOk = !incompatible && Trust?.On == true && Replace?.On != false && BindAccounts?.On != false;
    }

    protected override Task<bool> OkAsync() => Task.FromResult(AllowOk);

    private void ShowTasks(IEnumerable<(TaskDefinition Task, ImportItem? Import)> tasks, IEnumerable<Credential> accounts)
    {
        Items.Add(Details);
        foreach (var (task, importing) in tasks)
        {
            bool caution = importing?.Here is not null || importing?.LocalAccounts.Count > 0;
            Items.Add(new NoteItem(TransferReview.Summary(task, importing), caution ? Tone.Caution : Tone.Plain));
            var settings = new NoteItem(string.Empty) { IsVisible = false };
            Items.Add(settings);
            Details.OnChange += () => settings.Show(Details.On ? TransferReview.Settings(task, accounts) : null);
        }
    }

    private CheckItem? OfferExtra(IReadOnlyList<Credential> extra)
    {
        if (extra.Count == 0)
        {
            return null;
        }
        var option = new CheckItem(Strings.Format(Strings.TransferExtra, extra.Count));
        Items.Add(option);
        Items.Add(new NoteItem(string.Join(", ", extra.Select(c => TransferReview.Literal(c.DisplayName)))));
        return option;
    }

    internal static async Task<TasksExportRequest?> ExportAsync(Window window, AgentSnapshot snapshot)
    {
        if (await SnapshotWorkspace.ExportAsync(window, snapshot) is not { } request)
        {
            return null;
        }
        var review = new TaskTransferDialog(snapshot, request);
        if (!await review.ShowAsync(window))
        {
            return null;
        }
        request.AllAccounts = review.Extra?.On == true;
        if (review.Secrets?.On == true)
        {
            request.Password = await Dialogs.NewPassword(window, Strings.ExportPasswordTitle, null, minLength: TaskExport.MinPasswordLength);
            if (request.Password is null)
            {
                return null;
            }
        }
        return request;
    }

    internal static async Task<ImportBuild?> ImportAsync(Window window, AgentSnapshot snapshot, ExportFile file, bool allowAccounts)
    {
        TaskImport Plan(ExportSecrets? opened) => new(file, opened, snapshot.Tasks, snapshot.Credentials, snapshot.ConfigRevision);
        var plan = Plan(null);
        if (plan.Items.Count == 0)
        {
            await Dialogs.Show(window, Strings.Format(Strings.ImportFileFound, 0));
            return null;
        }
        var review = new TaskTransferDialog(snapshot, plan, allowAccounts);
        if (!await review.ShowAsync(window))
        {
            return null;
        }
        while (review.Secrets?.On == true && plan.SecretsLocked)
        {
            string? password = await Dialogs.AskText(window, Strings.ExportPasswordTitle, Strings.ExportPasswordAsk, secret: true);
            if (password is null)
            {
                return null;
            }
            try
            {
                plan = Plan(TaskExport.Open(file, password));
            }
            catch (ExportException ex)
            {
                await Dialogs.Show(window, ex.Message);
            }
        }

        // Cancel aborts the entire import. An empty answer leaves the affected tasks switched off.
        var typed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in allowAccounts ? plan.AccountsToAsk(plan.Items) : [])
        {
            string? secret = await Dialogs.AskText(window, Strings.AccountPassword.TrimEnd(':'),
                TransferReview.Literal(account.Credential.DisplayName) + " — "
                + Strings.Format(Strings.ImportAccountTasks, string.Join(", ", account.TaskNames.Select(TransferReview.Literal))),
                secret: true, note: Strings.ImportFileAccounts);
            if (secret is null)
            {
                return null;
            }
            typed[account.Credential.Id] = secret;
        }
        return plan.Build(plan.Items, typed, new Dictionary<string, string>(), spare: review.Extra?.On == true,
            keepEnabled: review.KeepEnabled?.On == true);
    }
}
