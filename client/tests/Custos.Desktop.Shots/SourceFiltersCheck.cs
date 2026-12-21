using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop.Shots;

internal static class SourceFiltersCheck
{
    public static bool Run(ServiceMonitor monitor)
    {
        string root = CustosEdition.IsLinux ? "/srv/data/" : @"C:\Data\";
        var task = new TaskDefinition
        {
            Name = "File masks", Sources = [new TaskSource { Path = root }],
            Destinations = [new TaskDestination { Path = Path.GetFullPath("copies") }],
            Filters = new TaskFilters
            {
                Include = ["*.txt", "annual;*.pdf"], Exclude = ["private;*.txt", "*.tmp"], ExcludeDirs = ["Old;files", "Cache"],
            },
        };
        var model = new EditorModel(monitor, task, isNew: false, demo: true);
        model.Pages.OfType<BasicPage>().Single().Items.OfType<TextItem>().Single(t => t.Multiline).Text = "Updated";
        bool preserved = model.Collect() is { Comment: "Updated" } saved
            && saved.Filters.Include.SequenceEqual(task.Filters.Include)
            && saved.Filters.Exclude.SequenceEqual(task.Filters.Exclude)
            && saved.Filters.ExcludeDirs.SequenceEqual(task.Filters.ExcludeDirs);

        var sources = model.Pages.OfType<SourcesPage>().Single();
        var exclude = sources.Items.OfType<TextItem>().Single(t => t.Text.StartsWith("private;", StringComparison.Ordinal));
        exclude.Text += Environment.NewLine + "new;*.txt";
        sources.AddExcludedFolder(root + "Private;Archive");
        sources.AddExcludedFolder(root + "Private;Archive");
        var filters = model.Collect()!.Filters;
        var filter = new FileFilter(filters);
        bool Includes(string name) => filter.IncludesFile(name, name, root + name, 0);
        bool Folder(string name) => filter.IncludesFolder(name, name, root + name, 0);
        bool edited = exclude.Multiline && filters.Exclude.SequenceEqual(["private;*.txt", "*.tmp", "new;*.txt"])
            && filters.ExcludeDirs.SequenceEqual(["Old;files", "Cache", root + "Private;Archive"])
            && !Includes("private;key.txt") && !Includes("new;note.txt") && !Includes("other.pdf")
            && Includes("annual;2026.pdf") && Includes("note.txt") && !Folder("Old;files")
            && !Folder("Private;Archive") && Folder("Archive");
        if (CustosEdition.IsLinux)
        {
            sources.AddExcludedFolder(root + "private;archive");
            edited &= model.Collect()!.Filters.ExcludeDirs.SequenceEqual(["Old;files", "Cache", root + "Private;Archive", root + "private;archive"]);
        }

        task.Filters.Include = ["*.txt"];
        var compact = new EditorModel(monitor, task, isNew: false, demo: true);
        var include = compact.Pages.OfType<SourcesPage>().Single().Items.OfType<TextItem>().Single(t => t.Text == "*.txt");
        include.Text = "*.txt; *.pdf";
        bool ordinary = !include.Multiline && compact.Collect()!.Filters.Include.SequenceEqual(["*.txt", "*.pdf"]);
        Console.WriteLine($"Source filters (Linux={CustosEdition.IsLinux}): preserved={preserved}, edited={edited}, compact={ordinary}.");
        return preserved && edited && ordinary;
    }
}
