using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Gui;
using Custos.Linux.Analysis;

namespace Custos.Desktop.Shots;

/// <summary>Exercise the form through its normal controls without probing the CI worker's disk layout.</summary>
internal static class StorageCheck
{
    internal static bool Run(Action<Window, string> capture)
    {
        const long gib = 1L << 30;
        var local = new VolumeFact(12, "/srv", "/", "ext4", "8:1", "local", "vg0/data", "lvm",
            "eligible", "lvm_metadata", 20 * gib, 4 * gib);
        var nested = new VolumeFact(34, "/srv/shop/media", "/", "btrfs", "8:2", "media", null, "btrfs",
            "unknown", "subvolumes_unverified");
        var blocked = local with { MountId = 56, MountPoint = "/var/lib", Volume = "vg1/sql", Snapshot = "blocked",
            Reason = "vg_space", GroupFreeBytes = 0, BudgetBytes = 0 };
        var selected = new StorageInventory("found", "selected",
            [new("/srv/shop", "found", "/srv/shop", 12, []), new("/var/lib", "found", "/var/lib", 56, [])],
            [local, nested, blocked]);
        var response = new StorageObservation(1, "metadata", DesktopClock.Fixed!.Value, selected, false, false);
        var requests = new List<StorageQuery>();
        bool offline = false;
        Task<StorageObservation> Send(StorageQuery request)
        {
            requests.Add(request);
            return offline ? throw new ServiceUnavailableException(Strings.ProblemNoConnection) : Task.FromResult(response);
        }
        var window = new StorageDialog(Send);
        window.Show();
        Program.Pump();
        var paths = window.Items.OfType<TextItem>().Single();
        void Submit()
        {
            var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEnabled && Equals(b.Content, DesktopStrings.StorageCheck));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Program.Pump();
        }
        string[] Details() => [.. window.Items.OfType<InfoItem>().Select(row => row.Detail ?? "")];

        bool valid = true;
        foreach (var invalid in new[] { "relative", "/srv/../etc", "/srv\tapp", "/a/./b", new string('/', 4097),
            string.Join('\n', Enumerable.Range(1, 17).Select(i => "/path" + i)) })
        {
            paths.Text = invalid;
            Submit();
            valid &= paths.HasError && requests.Count == 0;
        }

        paths.Text = "/srv/shop\r\n/var/lib\n/srv/shop";
        Submit();
        bool found = requests.Single().Paths is ["/srv/shop", "/var/lib"] && !paths.HasError && Details().Length == 5
            && Details().Any(t => t.Contains(DesktopStrings.StorageEligible, StringComparison.Ordinal))
            && Details().Contains(DesktopStrings.StorageBtrfs)
            && Details().Any(t => t.Contains(DesktopStrings.StorageBlocked, StringComparison.Ordinal));
        paths.Text = "/srv/shop\n/var/lib";
        Submit();
        capture(window, "storage-paths");
        const string literal = "/srv/Новая папка\\имя ";
        paths.Text = literal;
        bool cleared = Details().Length == 0;
        response = response with { Storage = selected with
        {
            Paths = [new(literal, "found", "/srv/target", 12, [])],
            Volumes = [local with { MountPoint = "/srv/\u202Eexample", Snapshot = "unknown" }],
        }};
        Submit();
        bool literalPath = requests.Last().Paths is [literal] && Details().Single(t => t.Length > 0).StartsWith(
            DesktopStrings.StorageUncertain, StringComparison.Ordinal)
            && window.Items.OfType<InfoItem>().Last().Title.Contains("\\u202E", StringComparison.Ordinal);
        paths.Text = "";
        response = response with { Storage = selected with { Scope = "overview", Volumes = [local, nested, blocked] } };
        Submit();
        bool overview = requests.Last().Paths.Length == 0 && Details().Length == 3;
        var many = Enumerable.Range(1, 13).Select(i => local with { MountId = (uint)i, MountPoint = "/data/" + i }).ToArray();
        response = response with { Storage = response.Storage with { Volumes = many } };
        Submit();
        overview &= Details().Length == 12;
        window.Items.OfType<ButtonItem>().Single().Press();
        Program.Pump();
        overview &= Details().Length == 13 && !window.Items.OfType<ButtonItem>().Any();
        offline = true;
        Submit();
        cleared &= !paths.ReadOnly && Details().Length == 0 && window.IsVisible;
        offline = false;
        response = response with { SchemaVersion = 2 };
        Submit();
        cleared &= Details().Length == 0;
        response = response with { SchemaVersion = 1, Storage = selected with { State = "unknown", Scope = "overview" } };
        Submit();
        bool uncertain = Details().Length == 0 && window.Items.OfType<NoteItem>().Any(item => item.Text == DesktopStrings.StorageUnknown);
        window.Close();
        Program.Pump();
        Console.WriteLine($"Storage: validation={valid}, selected and nested mounts={found}, literal paths={literalPath}, overview={overview}, stale results cleared={cleared}, unknown={uncertain}.");
        return valid && found && literalPath && overview && cleared && uncertain;
    }
}
