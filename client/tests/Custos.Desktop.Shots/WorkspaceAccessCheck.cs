using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Exercise the Linux grant editor and confirmation with a made-up site and no service.</summary>
internal static class WorkspaceAccessCheck
{
    private const string Url = "https://panel.example.org";
    private const string Key = "AAAAA-BBBBB-CCCCC-DDDDD-EEEEE";
    private const string Fingerprint = "3F2A-91C0-77DE-0B14";
    private const string Code = Key + "#" + Fingerprint;
    private const string Line = Url + "#" + Code;
    private const string Storage = "/mnt/backup";
    private const string Source = "/srv/www";
    private const string Template = "Сайт компании";
    private const string Target = "Архив проектов";

    internal static bool Run(Action<Window, string> capture)
    {
        CustosEdition.UseLinux();
        var initial = Snapshot();
        bool guards = Guards(initial);
        bool first = FirstConnection();
        bool suspended = Suspended();
        var requests = new List<ServerConnectRequest>();
        bool connection = true;
        var dialog = new WorkspaceAccessDialog(initial, (_, request) =>
        {
            connection &= request.ServerUrl == Url && request.Code == Code
                && request.ExpectedWorkspaceChangeStamp == initial.Server.WorkspaceChangeStamp;
            requests.Add(request);
            return Task.FromResult(false); // Return from confirmation to the editor.
        });
        CheckItem Check(string title) => dialog.Items.OfType<CheckItem>().Single(item => item.Title == title);
        var fields = dialog.Items.OfType<TextItem>().ToArray();
        if (fields is not [var line, var folders, var roots, var applications, var sftp])
        {
            return false;
        }

        bool empty = fields.All(item => item.Text.Length == 0) && !dialog.Items.OfType<CheckItem>().Any(item => item.On);
        Check(DesktopStrings.WorkspaceHelper).On = Check(DesktopStrings.WorkspaceDatabase).On = true;
        Check(DesktopStrings.WorkspaceCloud).On = Check(DesktopStrings.WorkspaceApplications).On = true;
        Check(DesktopStrings.WorkspaceSftp).On = true;
        line.Text = Line;
        folders.Text = Storage;
        roots.Text = Source;
        applications.Text = Template;
        sftp.Text = Target;
        dialog.Show();
        Program.Pump();
        var pane = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(view => view.Content is FormView);
        if (pane.Extent.Height > pane.Viewport.Height + 1)
        {
            // A short screen scrolls normally. Include the whole expanded form in the picture.
            double height = dialog.Bounds.Height + Math.Ceiling(pane.Extent.Height - pane.Viewport.Height);
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.MaxHeight = height;
            dialog.Height = height;
            Program.Pump();
        }
        var boxes = dialog.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible).ToArray();
        var secret = boxes.Single(box => ReferenceEquals(box.DataContext, line));
        bool masked = line.Secret && secret.Text == Line && secret.PasswordChar != '\0'
            && !dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(Key, StringComparison.Ordinal) == true);
        bool layout = boxes.Length == fields.Length && dialog.GetVisualDescendants().OfType<CheckBox>().Count(box => box.IsEffectivelyVisible) == 6
            && pane.Extent.Width <= pane.Viewport.Width + 1 && pane.Extent.Height <= pane.Viewport.Height + 1;
        if (masked && layout)
        {
            capture(dialog, "workspace-access");
        }

        var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
        var ok = buttons.Single(button => button.IsDefault);
        Click(ok);
        bool review = requests is [var sample] && Review(dialog, sample, revoke: false, capture);
        requests.Clear();

        bool Reject(TextItem field, params string[] invalid)
        {
            string original = field.Text;
            bool rejected = true;
            for (int i = 0; i < invalid.Length; i++)
            {
                field.Text = invalid[i];
                Click(ok);
                if (!dialog.IsVisible || !fields.Any(item => item.HasError) || requests.Count != 0)
                {
                    Console.Error.WriteLine($"Workspace validation failed for field {field.Label}, case {i + 1}.");
                    rejected = false;
                    break;
                }
            }
            field.Text = original;
            return rejected;
        }

        bool valid = Reject(line, "", Url, Url + "#" + Key, Url + "#bad#" + Fingerprint, Url + "#" + Key + "#bad",
            "http://panel.example.org#" + Code, "https://user@panel.example.org#" + Code, Url + "?query#" + Code,
            "https://other.example.org#" + Code, Url + "#" + Key + "#1234-5678-90AB-CDEF");
        valid &= Reject(folders, "", "relative", "/", "/etc/dovecot", "/var/lib/custos", "/srv/../etc", "/srv/\u202eapp",
            " /mnt/data", "/mnt/data ", "/mnt/ data", "/mnt/a\n/mnt/a", "/mnt/a/b\n/mnt/a", "/srv/www/media");
        valid &= Reject(roots, "", "/etc/dovecot/conf", "/srv/www\n/srv/www/data", "/mnt", "/mnt/backup", "/srv/www ");
        valid &= Reject(applications, "", " Сайт", "Сайт ", "Сайт\nСайт", Guid.Empty.ToString("D"));
        valid &= Reject(sftp, "", "Архив ", "Архив\nАрхив", "--workspace-helper", new string('я', 81));

        // Test the same boundary independently in each list. Preserve spaces within names and split CRLF once.
        string[] Eight(TextItem field)
        {
            string prefix = field.Text;
            var entries = Enumerable.Range(1, 8).Select(i => prefix + " " + i).ToArray();
            field.Text = string.Join("\r\n", entries);
            valid &= Reject(field, field.Text + "\n" + prefix + " 9");
            return entries;
        }
        var expectedFolders = Eight(folders);
        var expectedRoots = Eight(roots);
        var expectedApplications = Eight(applications);
        var expectedSftp = Eight(sftp);
        Click(ok);
        bool grant = dialog.IsVisible && requests is [var change]
            && change is { WorkspaceHelper: true, WorkspaceDatabase: true, WorkspaceCloud: true }
            && change.WorkspaceRoots?.SequenceEqual(expectedFolders) == true && change.ApplicationRoots?.SequenceEqual(expectedRoots) == true
            && change.WorkspaceApplications?.SequenceEqual(expectedApplications) == true
            && change.WorkspaceSftpTasks?.SequenceEqual(expectedSftp) == true && Applied(change);

        // Previously entered lists and checked capabilities must never leak into an explicit revocation.
        Check(DesktopStrings.WorkspaceRevoke).On = true;
        line.Text = Url + "#" + Key;
        Click(ok);
        bool revoked = line.HasError && requests.Count == 1;
        line.Text = Line;
        Click(ok);
        var off = Snapshot().Server;
        off.WorkspaceChangeStamp = "next";
        off.WorkspaceMode = "off";
        revoked &= requests is [_, { WorkspaceRoots: [], ApplicationRoots: [], WorkspaceApplications: [], WorkspaceSftpTasks: [],
            WorkspaceHelper: not true, WorkspaceDatabase: false, WorkspaceCloud: false }] && WorkspaceAccess.Applied(requests[1], off)
            && Review(dialog, requests[1], revoke: true, capture);
        line.Text = Line;
        Click(buttons.Single(button => Equals(button.Content, Strings.ButtonCancel)));
        bool canceled = !dialog.IsVisible && line.Text.Length == 0 && requests.Count == 2;
        Console.WriteLine($"Workspace access: guards={guards}, first={first}, suspended={suspended}, empty={empty}, masked={masked}, layout={layout}, validation={valid}, connection={connection}, review={review}, grant={grant}, revoked={revoked}, canceled={canceled}.");
        return guards && first && suspended && empty && masked && layout && valid && connection && review && grant && revoked && canceled;
    }

    private static bool Review(Window owner, ServerConnectRequest request, bool revoke, Action<Window, string> capture)
    {
        var dialog = new WorkspaceReviewDialog(request, replace: true);
        var closed = dialog.ShowAsync(owner);
        Program.Pump();
        var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
        var ok = buttons.Single(button => button.IsDefault);
        var consent = dialog.Items.OfType<CheckItem>().Single();
        var labels = dialog.Items.OfType<LabelItem>().Where(item => item.IsVisible).Select(item => item.Text).ToArray();
        var notes = dialog.Items.OfType<NoteItem>().Where(item => item.IsVisible).Select(item => item.Text).ToArray();
        bool safe = labels.Length >= 2 && labels[0].TrimEnd('/') == Url
            && labels[1] == Strings.Format(DesktopStrings.WorkspaceKey, Fingerprint)
            && !dialog.GetVisualDescendants().OfType<TextBox>().Any()
            && !dialog.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text?.Contains(Key, StringComparison.Ordinal) == true);
        bool contents = revoke
            ? labels.Length == 2 && notes.Contains(DesktopStrings.WorkspaceRevokeWarning)
                && notes.Contains(DesktopStrings.WorkspaceRestoreControl) && Equals(ok.Content, DesktopStrings.WorkspaceReviewRevoke)
            : notes.Contains(DesktopStrings.WorkspaceGrantWarning) && Equals(ok.Content, DesktopStrings.WorkspaceReviewReplace)
                && labels.Skip(2).SequenceEqual([DesktopStrings.WorkspacePermissions,
                    string.Join(Environment.NewLine, DesktopStrings.WorkspaceFolders, DesktopStrings.WorkspaceHelper,
                        DesktopStrings.WorkspaceDatabase, DesktopStrings.WorkspaceCloud, DesktopStrings.WorkspaceApplications, DesktopStrings.WorkspaceSftp),
                    DesktopStrings.WorkspaceStorage, Storage, DesktopStrings.WorkspaceAppRoots, Source,
                    DesktopStrings.WorkspaceAppTemplates, Template, DesktopStrings.WorkspaceSftpTasks, Target]);
        bool gated = !ok.IsEnabled && !consent.On;
        Click(ok);
        gated &= dialog.IsVisible && !closed.IsCompleted;
        if (safe && contents && gated)
        {
            capture(dialog, revoke ? "workspace-revoke" : "workspace-review");
        }
        consent.On = true;
        gated &= ok.IsEnabled;
        consent.On = false;
        gated &= !ok.IsEnabled;
        consent.On = true;
        // Cancel a replacement even after checking the box, then accept the separate revocation.
        Click(revoke ? ok : buttons.Single(button => Equals(button.Content, Strings.ButtonCancel)));
        return safe && contents && gated && closed.IsCompletedSuccessfully && closed.Result == revoke && owner.IsVisible;
    }

    private static bool FirstConnection()
    {
        static AgentSnapshot Unbound()
        {
            var snapshot = Snapshot();
            snapshot.Settings.ServerUrl = snapshot.Server.ServerUrl = snapshot.Server.ServerFingerprint = null;
            snapshot.Server.State = ServerLinkStates.Off;
            snapshot.Server.HasCode = false;
            snapshot.Server.WorkspaceMode = null;
            return snapshot;
        }
        var initial = Unbound();
        var calls = new List<ServerConnectRequest>();
        var dialog = new WorkspaceAccessDialog(initial, (_, request) =>
        {
            calls.Add(request);
            return Task.FromResult(false);
        });
        dialog.Show();
        Program.Pump();
        var ok = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
        var line = dialog.Items.OfType<TextItem>().Single(item => item.Secret);
        dialog.Items.OfType<TextItem>().Single(item => item.Label == DesktopStrings.WorkspaceStorage).Text = Storage;
        bool first = WorkspaceAccess.Current(initial, Unbound()) && !WorkspaceAccess.Current(initial, Snapshot())
            && !dialog.Items.OfType<CheckItem>().Single(item => item.Title == DesktopStrings.WorkspaceRevoke).IsVisible;
        // No pinned URL here: these addresses must fail validation even before a binding exists.
        foreach (string url in new[] { Url + "/\u202econtrol", Url + "\\control" })
        {
            line.Text = url + "#" + Code;
            Click(ok);
            first &= line.HasError && calls.Count == 0;
        }
        line.Text = Line;
        Click(ok);
        first &= calls is [{ ServerUrl: Url, Code: Code, WorkspaceRoots: [Storage], WorkspaceApplications: [], ApplicationRoots: [],
            WorkspaceSftpTasks: [], WorkspaceHelper: not true, WorkspaceCloud: false, WorkspaceDatabase: false }];
        dialog.Close();
        Program.Pump();
        return first;
    }

    private static bool Suspended()
    {
        var initial = Snapshot();
        initial.Server.WorkspaceMode = "suspended";
        initial.Settings.AllowRemoteEdit = false;
        var calls = new List<ServerConnectRequest>();
        var dialog = new WorkspaceAccessDialog(initial, (_, request) =>
        {
            calls.Add(request);
            return Task.FromResult(true);
        });
        dialog.Show();
        Program.Pump();
        var ok = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
        var revoke = dialog.Items.OfType<CheckItem>().Single(item => item.IsVisible);
        var line = dialog.Items.OfType<TextItem>().Single(item => item.IsVisible);
        line.Text = Line;
        bool limited = !ok.IsEnabled && revoke.Title == DesktopStrings.WorkspaceRevoke && line.Secret
            && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.WorkspaceSuspended)
            && dialog.Items.OfType<NoteItem>().Any(item => item.IsVisible && item.Text == DesktopStrings.WorkspaceNeedEdit);
        Click(ok);
        limited &= calls.Count == 0 && dialog.IsVisible;
        revoke.On = true;
        limited &= ok.IsEnabled;
        Click(ok);
        return limited && !dialog.IsVisible && line.Text.Length == 0 && calls is [{ WorkspaceRoots: [], WorkspaceApplications: [],
            ApplicationRoots: [], WorkspaceSftpTasks: [], WorkspaceHelper: not true, WorkspaceDatabase: false, WorkspaceCloud: false }];
    }

    private static AgentSnapshot Snapshot() => new()
    {
        ConfigRevision = 7,
        Settings = { ServerUrl = Url, AllowRemoteEdit = true },
        Server = new ServerLinkInfo
        {
            State = ServerLinkStates.Approved, ServerUrl = Url, ServerFingerprint = Fingerprint, HasCode = true,
            WorkspaceChangeStamp = "first", WorkspaceMode = "folders", WorkspaceDatabaseSupported = true,
            WorkspaceApplicationSupported = true, WorkspaceCloudSupported = true, WorkspaceSftpSupported = true,
        },
    };

    private static bool Guards(AgentSnapshot initial)
    {
        var fresh = Snapshot();
        fresh.Version++;
        bool current = WorkspaceAccess.Supported(initial.Server) && WorkspaceAccess.Current(initial, fresh)
            && !WorkspaceAccess.Current(initial, null);
        fresh.ConfigRevision++;
        current &= !WorkspaceAccess.Current(initial, fresh);
        fresh = Snapshot();
        fresh.Server.ServerUrl = "https://other.example.org";
        current &= !WorkspaceAccess.Current(initial, fresh);
        fresh = Snapshot();
        fresh.Server.WorkspaceChangeStamp = "next";
        current &= !WorkspaceAccess.Current(initial, fresh);
        fresh.Server.WorkspaceChangeStamp = null;
        current &= !WorkspaceAccess.Supported(fresh.Server) && !WorkspaceAccess.Current(initial, fresh);
        fresh = Snapshot();
        fresh.Server.WorkspaceCloudSupported = false;
        return current && !WorkspaceAccess.Supported(fresh.Server) && !WorkspaceAccess.Current(initial, fresh);
    }

    private static bool Applied(ServerConnectRequest change)
    {
        var result = Snapshot().Server;
        result.WorkspaceChangeStamp = "next";
        result.WorkspaceMode = "helper+database";
        result.WorkspaceApplicationGranted = result.WorkspaceCloudGranted = result.WorkspaceSftpGranted = true;
        bool applied = WorkspaceAccess.Applied(change, result);
        result.WorkspaceSftpGranted = false;
        applied &= !WorkspaceAccess.Applied(change, result);
        result.WorkspaceSftpGranted = true;
        result.WorkspaceMode = "suspended";
        return applied && !WorkspaceAccess.Applied(change, result);
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
    }
}
