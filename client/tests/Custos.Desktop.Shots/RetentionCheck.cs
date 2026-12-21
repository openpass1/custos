using Custos.Core;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop.Shots;

/// <summary>Exercise the editor with existing tasks delivered by the panel, including hidden settings.</summary>
internal static class RetentionCheck
{
    public static bool Run(ServiceMonitor monitor)
    {
        var task = new TaskDefinition
        {
            Name = "Retention", BackupType = BackupTypes.Mirror, MirrorMode = MirrorModes.Safe,
            Sources = [new TaskSource { Path = Path.GetFullPath("data") }],
            Destinations = [new TaskDestination { Path = Path.GetFullPath("copies") }],
        };
        bool mirror = true;
        foreach (int days in new[] { 0, 100_000, 100_001 })
        {
            task.Retention.SafeMirrorDays = days;
            var model = new EditorModel(monitor, task, isNew: false, demo: true);
            var basic = model.Pages.OfType<BasicPage>().Single();
            basic.Items.OfType<TextItem>().Single(field => field.Multiline).Text = "Updated";
            var fields = basic.Items.OfType<RowItem>().SelectMany(row => row.Items).ToArray();
            var keep = fields.OfType<NumberItem>().Single(field => field.Min == 0);
            mirror &= keep.Value == days && model.Collect() is { Comment: "Updated" } saved && saved.Retention.SafeMirrorDays == days;
            basic.Items.OfType<RadioItem>().Single(r => r.Title == Strings.MirrorExact).On = true;
            mirror &= !keep.IsEnabled && model.Collect() is { MirrorMode: MirrorModes.Exact } exact && exact.Retention.SafeMirrorDays == days;
            fields.OfType<RadioItem>().Single(r => r.Title == Strings.MirrorSafe).On = true;
            keep.Text = "30";
            mirror &= keep.IsEnabled && model.Collect() is { MirrorMode: MirrorModes.Safe, Retention.SafeMirrorDays: 30 };
            keep.Text = "0";
            mirror &= model.Collect()?.Retention.SafeMirrorDays == 0;
        }

        task.BackupType = BackupTypes.Full;
        task.MirrorMode = null;
        task.Retention = new RetentionOptions
        {
            Mode = RetentionModes.Count, KeepFull = 10_000, MaxAgeDays = 100_000,
            Gfs = new GfsOptions { Daily = 10_001, Weekly = 10_000, Monthly = 9_999 },
        };
        var editor = new EditorModel(monitor, task, isNew: false, demo: true);
        var retention = editor.Pages.OfType<RetentionPage>().Single();
        bool limits = editor.Collect()?.Retention is
            { Mode: RetentionModes.Count, KeepFull: 10_000, Gfs: { Daily: 10_001, Weekly: 10_000, Monthly: 9_999 } };
        var age = retention.Items.OfType<RowItem>().Single(row => row.Items.OfType<RadioItem>().Any(r => r.Title == Strings.RetentionAge));
        age.Items.OfType<RadioItem>().Single().On = true;
        limits &= editor.Collect()?.Retention is { Mode: RetentionModes.Age, MaxAgeDays: 100_000 };
        var maxAge = age.Items.OfType<NumberItem>().Single();
        maxAge.Text = "0";
        limits &= editor.Collect() is null;
        maxAge.Text = "41";
        limits &= editor.Collect()?.Retention is { Mode: RetentionModes.Age, MaxAgeDays: 41, KeepFull: 10_000 };
        retention.Items.OfType<RadioItem>().Single(r => r.Title == Strings.RetentionGfs).On = true;
        limits &= editor.Collect()?.Retention is { Mode: RetentionModes.Gfs, Gfs.Daily: 10_001 };
        Console.WriteLine($"Retention (Linux={CustosEdition.IsLinux}): safe mirror={mirror}, policy changes={limits}.");
        return mirror && limits;
    }
}
