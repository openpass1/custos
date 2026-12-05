using Custos.Core.Model;

namespace Custos.Gui.Tests;

public sealed class PathEditorTests
{
    [Theory]
    [InlineData(false, "ru-RU")]
    [InlineData(true, "en-US")]
    public void Adding_sources_keeps_each_picked_path_once_with_its_own_id(bool files, string culture) => Sta.Run(culture, () =>
    {
        using var monitor = Samples.Monitor();
        using var tips = new ToolTip();
        using var dialog = new SourceDialog(new EditorContext(monitor, tips), new TaskSource(), allowMultiple: true);
        dialog.Show();
        if (files)
        {
            Sta.Find<RadioButton>(dialog).Single(b => b.Text == Strings.SourceFile).Checked = true;
        }

        string[] paths = files ? [@"D:\Отчёты\апрель;май.pdf", @"D:\Отчёты\июнь.pdf"] : [@"D:\Data", @"D:\Photo"];
        dialog.SetPickedPaths([paths[0], paths[1], paths[0]]);
        dialog.SetPickedPaths([]); // cancelling a second browse keeps the first selection
        ((Button)dialog.AcceptButton!).PerformClick();
        Sta.Pump();

        Assert.Equal(DialogResult.OK, dialog.DialogResult);
        Assert.Equal(paths, dialog.Sources.Select(s => s.Path));
        Assert.Equal(2, dialog.Sources.Select(s => s.Id).Distinct().Count());
        Assert.All(dialog.Sources, s => Assert.Equal(files ? SourceKinds.File : SourceKinds.Folder, s.Kind));
    });

    [Fact]
    public void Editing_a_source_retains_its_id_and_shared_account() => Sta.Run("en-US", () =>
    {
        using var monitor = Samples.Monitor();
        using var tips = new ToolTip();
        var source = Samples.Office().Sources.Single(s => s.Kind == SourceKinds.Unc);
        using var dialog = new SourceDialog(new EditorContext(monitor, tips), source);
        dialog.Show();
        dialog.SetPickedPaths([@"\\server\share\new", @"\\server\share\other"]);
        ((Button)dialog.AcceptButton!).PerformClick();
        Sta.Pump();

        var edited = Assert.Single(dialog.Sources);
        Assert.Equal(source.Id, edited.Id);
        Assert.Equal(source.CredentialId, edited.CredentialId);
        Assert.Equal(@"\\server\share\new", edited.Path);
    });

    [Theory]
    [InlineData("ru-RU")]
    [InlineData("en-US")]
    public void Shortening_is_opt_in_and_saves_from_another_page(string culture) => Sta.Run(culture, () =>
    {
        using var monitor = Samples.Monitor();
        using var editor = new TaskEditorForm(monitor, Samples.Office(), isNew: false, page: Strings.PageDestinations);
        editor.Show();
        Sta.Pump();
        var destinations = editor.Pages.OfType<DestinationsPage>().Single();
        var shorten = Sta.Find<CheckBox>(destinations).Single(c => c.Text == Strings.ShortenPaths);
        Assert.True(shorten.Visible);
        Assert.False(shorten.Checked);
        shorten.Checked = true;
        editor.SelectPage(editor.Pages[0]);
        var saved = editor.Collect(out string? error);
        Assert.Null(error);
        Assert.True(saved!.Layout.ShortenIncompatiblePaths);
    });

    [Theory]
    [InlineData(BackupTypes.Full, ArchiveFormats.Zip)]
    [InlineData(BackupTypes.Mirror, ArchiveFormats.None)]
    public void Archives_and_mirrors_offer_no_shortening(string type, string format) => Sta.Run("en-US", () =>
    {
        using var monitor = Samples.Monitor();
        var task = Samples.Photos();
        task.BackupType = type;
        task.Archive.Format = format;
        using var editor = new TaskEditorForm(monitor, task, isNew: false, page: Strings.PageArchive);
        editor.Show();
        Sta.Pump();
        Assert.True(editor.Pages.OfType<ArchivePage>().Single().Visible);
        var destinations = editor.Pages.OfType<DestinationsPage>().Single();
        editor.SelectPage(destinations);
        Assert.False(Sta.Find<CheckBox>(destinations).Single(c => c.Text == Strings.ShortenPaths).Visible);
    });
}
