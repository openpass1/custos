using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core;
using Custos.Gui;
using Custos.Linux.Profiles;

namespace Custos.Desktop.Shots;

/// <summary>Exercise signed profile inspection and approval with an ephemeral key and a scripted local agent.</summary>
internal static class ProfileCheck
{
    private static readonly string Approval = new('A', 64);
    private static readonly string[] BuiltIn = ["wordpress", "dovecot", "nextcloud", "carbonio"];

    internal static bool Run(Action<Window, string> capture)
    {
        CustosEdition.UseLinux();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = Source(2, "documents");
        byte[] key = signer.ExportSubjectPublicKeyInfo();
        byte[] signature = signer.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        byte[] Package(byte[] bytes) => Encoding.UTF8.GetBytes($$"""
            {"schema":1,"key":"{{Convert.ToBase64String(key)}}","profile":"{{Convert.ToBase64String(bytes)}}","signature":"{{Convert.ToBase64String(signature)}}"}
            """);

        byte[] package = Package(source);
        var signed = SignedProfile.Verify(package);
        bool local = Inspect(package, signed);
        // The extra space leaves the JSON valid but changes the signed bytes.
        bool guards = Guards(package, Package([.. source, 32]), signed, capture);
        bool responses = Responses(package, signed);
        bool cancel = Install(package, signed, null, capture, cancel: true);
        bool first = Install(package, signed, null, capture);
        bool uncertain = Install(package, signed, null, capture, failure: "malformed")
            && Install(package, signed, null, capture, failure: "profile_storage");
        byte[] previous = Source(1, "archive");
        bool update = Install(package, signed, previous, capture);
        bool history = History(signed, previous);
        Console.WriteLine($"Signed profiles: local={local}, guards={guards}, responses={responses}, canceled={cancel}, installed={first}, updated={update}, history={history}, uncertain={uncertain}.");
        return local && guards && responses && cancel && first && update && history && uncertain;
    }

    private static byte[] Source(int revision, string folder) => Encoding.UTF8.GetBytes($$"""
        {
          "schema":1, "id":"office-example", "revision":{{revision}}, "name":"Office",
          "operations":[
            {"op":"database.json","version":1,"path":"config/service.json",
             "keys":{"engine":"driver","host":"dbhost","port":"dbport","name":"dbname"} },
            {"op":"include.directory","version":1,"path":"{{folder}}"},
            {"op":"capture.logical","version":1}
          ],
          "restore":{"en":"Restore the database and files together.","ru":"Восстановите базу и файлы вместе."}
        }
        """);

    private static bool Inspect(byte[] package, SignedProfile signed)
    {
        var dialog = new ProfileDialog(null);
        dialog.Show();
        bool loaded = dialog.LoadPackage([.. package]);
        Program.Pump();
        string text = VisibleText(dialog);
        bool local = BuiltIn.All(id => ProfileCatalog.Find(id) is not null)
            && loaded && text.Contains(signed.Profile.Id, StringComparison.Ordinal)
            && text.Contains(signed.Publisher, StringComparison.Ordinal)
            && text.Contains(signed.Profile.Digest, StringComparison.Ordinal)
            && !Default(dialog).IsVisible && dialog.Items.OfType<ButtonItem>().Count() == 1
            && !dialog.Items.OfType<TextItem>().Any(item => item.IsVisible && item.IsEnabled && !item.ReadOnly);
        dialog.Close();
        Program.Pump();
        return local;
    }

    private static bool Guards(byte[] package, byte[] corrupt, SignedProfile signed, Action<Window, string> capture)
    {
        int calls = 0;
        var dialog = new ProfileDialog(_ =>
        {
            calls++;
            return Task.FromResult(new ProfileResponse("error", Error: "invalid_request"));
        });
        dialog.Show();
        Program.Pump();
        var ok = Default(dialog);
        bool valid = !ok.IsEnabled;
        valid &= dialog.LoadPackage([.. package]);
        Program.Pump();
        var trust = Fingerprint(dialog);
        valid &= trust.IsVisible && trust.IsEnabled && trust.Text.Length == 0 && !ok.IsEnabled;
        if (valid)
        {
            Capture(dialog, "profile-inspect", capture);
        }

        // A well-formed file digest must never substitute for the independently supplied key fingerprint.
        trust.Text = signed.Profile.Digest;
        Click(ok);
        valid &= !ok.IsEnabled && trust.HasError && calls == 0 && dialog.IsVisible;
        trust.Text = signed.Publisher;
        valid &= ok.IsEnabled;
        valid &= !dialog.LoadPackage(corrupt);
        Click(ok);
        valid &= !ok.IsEnabled && trust.Text.Length == 0 && calls == 0 && dialog.OwnedWindows.Count == 0
            && !VisibleText(dialog).Contains(signed.Profile.Id, StringComparison.Ordinal);
        dialog.Close();
        Program.Pump();
        return valid;
    }

    private static bool Responses(byte[] package, SignedProfile signed)
    {
        var entry = ProfileEntry.Describe(signed);
        var preview = new ProfileResponse("preview", [entry], signed.Source, Approval: Approval);
        ProfileResponse[] replies =
        [
            preview with { Source = [.. signed.Source, 32] },
            preview with { Items = [entry with { Publisher = entry.Sha256 }] },
            preview with { Previous = signed.Source },
            preview with { Approval = "invalid" },
            new("installed", [entry], signed.Source), // No approval was sent.
            new("unchanged", [entry], signed.Source),
        ];
        foreach (var reply in replies)
        {
            var requests = new List<ProfileRequest>();
            var dialog = new ProfileDialog(request =>
            {
                requests.Add(request);
                return Task.FromResult(reply);
            });
            dialog.Show();
            bool loaded = dialog.LoadPackage([.. package]);
            Fingerprint(dialog).Text = signed.Publisher;
            Program.Pump();
            Click(Default(dialog));
            if (!loaded || requests is not [var sent] || !Matches(sent, package, signed, null)
                || dialog.OwnedWindows.Count != 0 || dialog.Unchanged != (reply.State == "unchanged")
                || dialog.IsVisible == dialog.Unchanged
                || VisibleText(dialog).Contains(Approval, StringComparison.Ordinal))
            {
                return false;
            }
            if (dialog.IsVisible)
            {
                dialog.Close();
                Program.Pump();
            }
        }
        return true;
    }

    private static bool Install(byte[] package, SignedProfile signed, byte[]? previous, Action<Window, string> capture,
        bool cancel = false, string? failure = null)
    {
        var requests = new List<ProfileRequest>();
        var entry = ProfileEntry.Describe(signed);
        var dialog = new ProfileDialog(request =>
        {
            requests.Add(request);
            if (request.Accept is not null && failure is not null)
            {
                if (failure == "malformed")
                {
                    throw new InvalidDataException(Approval);
                }
                return Task.FromResult(new ProfileResponse("error", Error: failure));
            }
            return Task.FromResult(request.Accept is null
                ? new ProfileResponse("preview", [entry], signed.Source, previous, Approval)
                : new ProfileResponse("installed", [entry], signed.Source));
        });
        dialog.Show();
        byte[] selected = [.. package];
        bool loaded = dialog.LoadPackage(selected);
        Array.Clear(selected); // Both requests must use the verified snapshot.
        Fingerprint(dialog).Text = signed.Publisher;
        Program.Pump();
        var ok = Default(dialog);
        bool ready = loaded && ok.IsEnabled && requests.Count == 0;
        Click(ok);
        if (!ready || requests is not [var preview] || !Matches(preview, package, signed, null)
            || dialog.OwnedWindows.Count != 1 || dialog.OwnedWindows.Single() is not ProfileReviewDialog review)
        {
            return false;
        }

        var accept = Default(review);
        var consent = review.Items.OfType<CheckItem>().Single();
        string text = VisibleText(review);
        bool details = text.Contains(signed.Profile.Digest, StringComparison.Ordinal)
            && text.Contains("documents", StringComparison.Ordinal)
            && text.Contains("archive", StringComparison.Ordinal) == (previous is not null)
            && !text.Contains(Approval, StringComparison.Ordinal) && !VisibleText(dialog).Contains(Approval, StringComparison.Ordinal);
        bool gated = !ok.IsEnabled && !accept.IsEnabled && !consent.On;
        Click(accept);
        gated &= review.IsVisible && requests.Count == 1;
        if (previous is not null && details && gated)
        {
            Capture(review, "profile-review", capture);
        }
        consent.On = true;
        gated &= accept.IsEnabled;
        consent.On = false;
        gated &= !accept.IsEnabled;
        consent.On = true;
        Click(cancel ? review.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.ButtonCancel)) : accept);
        bool done = !review.IsVisible && dialog.OwnedWindows.Count == 0 && dialog.IsVisible == (cancel || failure is not null);
        if (failure is not null)
        {
            string message = VisibleText(dialog);
            bool safe = Fingerprint(dialog).Text.Length == 0 && !ok.IsEnabled
                && message.Contains(DesktopStrings.ProfilesUnverified, StringComparison.Ordinal)
                && !message.Contains(Approval, StringComparison.Ordinal);
            dialog.Close();
            Program.Pump();
            return gated && details && done && safe && requests.Count == 2;
        }
        if (cancel)
        {
            dialog.Close();
            Program.Pump();
            return gated && details && done && requests.Count == 1;
        }
        return gated && details && done && requests is [_, var install] && Matches(install, package, signed, Approval);
    }

    private static bool History(SignedProfile signed, byte[] previous)
    {
        var current = ProfileEntry.Describe(signed);
        var old = ProfileReader.Parse(previous);
        var prior = current with { Revision = old.Revision, Sha256 = old.Digest };
        var replies = new Queue<ProfileResponse>([
            new("listed", [current, current]), // A duplicate revision must not open the selector.
            new("listed", [current, prior]),
            new("shown", [current], signed.Source),
            new("shown", [prior], [.. previous, 32]), // Same fields, different source digest.
            new("shown", [prior], previous),
        ]);
        var requests = new List<ProfileRequest>();
        var dialog = new ProfileDialog(request =>
        {
            requests.Add(request);
            return Task.FromResult(replies.Dequeue());
        });
        dialog.Show();
        Program.Pump();
        var open = dialog.Items.OfType<ButtonItem>().Single(item => item.Text == DesktopStrings.ProfilesHistory);
        open.Press();
        Program.Pump();
        if (dialog.OwnedWindows.Count != 0 || requests.Count != 1)
        {
            return false;
        }
        open.Press();
        Program.Pump();
        if (dialog.OwnedWindows.SingleOrDefault() is not ProfileHistoryDialog history)
        {
            return false;
        }
        var choice = history.Items.OfType<ChoiceItem>().Single();
        var view = Default(history);
        bool valid = choice.Options.Count == 2 && choice.Selected == 0 && view.IsEnabled;
        Click(view);
        valid &= VisibleText(history).Contains(current.Sha256, StringComparison.Ordinal);
        choice.Selected = 1;
        Program.Pump();
        valid &= !VisibleText(history).Contains(current.Sha256, StringComparison.Ordinal);
        Click(view);
        valid &= !VisibleText(history).Contains("archive", StringComparison.Ordinal)
            && VisibleText(history).Contains(DesktopStrings.ProfilesBadResponse, StringComparison.Ordinal);
        Click(view);
        valid &= history.IsVisible && VisibleText(history).Contains(prior.Sha256, StringComparison.Ordinal)
            && VisibleText(history).Contains("archive", StringComparison.Ordinal);
        history.Close();
        Program.Pump();
        dialog.Close();
        Program.Pump();
        return valid && requests.SequenceEqual([
            new ProfileRequest("list"), new("list"), new("show", current.Id, current.Revision),
            new("show", prior.Id, prior.Revision), new("show", prior.Id, prior.Revision),
        ]);
    }

    private static bool Matches(ProfileRequest request, byte[] package, SignedProfile signed, string? accept) =>
        request.IsValid() && request.Action == "install" && request.Accept == accept && request.Trust == signed.Publisher
        && request.Package?.SequenceEqual(package) == true;

    private static TextItem Fingerprint(ProfileDialog dialog) => dialog.Items.OfType<TextItem>().Single(item => !item.ReadOnly);

    private static Button Default(Window window) => window.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);

    private static string VisibleText(Window window) => string.Join('\n', window.GetVisualDescendants().Where(v => v.IsEffectivelyVisible)
        .Select(v => v switch { TextBlock label => label.Text, TextBox field => field.Text, _ => null }));

    private static void Capture(Window dialog, string name, Action<Window, string> capture)
    {
        var pane = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(view => view.Content is FormView);
        if (pane.Extent.Height > pane.Viewport.Height + 1)
        {
            // Include the entire comparison even when the headless screen requires scrolling.
            double height = dialog.Bounds.Height + Math.Ceiling(pane.Extent.Height - pane.Viewport.Height);
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.MaxHeight = height;
            dialog.Height = height;
            Program.Pump();
        }
        capture(dialog, name);
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Program.Pump();
    }
}
