using System.Diagnostics;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Gui;

/// <summary>A compact result above the task details, with the full list in the journal and text report.</summary>
internal sealed class PathCheckView : TableLayoutPanel
{
    private readonly LinkLabel _openPreview = Link(Strings.TaskPreviewOpen);
    private readonly Label _counts = Detail();
    private readonly Label _warnings = Detail();
    private readonly Label _title = Detail();
    private readonly FlowLayoutPanel _actions = new() { Dock = DockStyle.Fill, Margin = Padding.Empty, AutoSize = true };
    private readonly Label _summary = Detail();
    private readonly Label _help = Detail();
    private readonly Label _destinations = Detail();
    private readonly LinkLabel _report = Link(Strings.PathCheckReport);
    private readonly LinkLabel _shorten = Link(Strings.PathCheckFix);
    private readonly LinkLabel _archive = Link(Strings.PathCheckArchive);
    private string? _reportPath;

    public PathCheckView()
    {
        Dock = DockStyle.Fill;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Visible = false;
        ColumnCount = 1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        Margin = new Padding(0, 0, 0, 8);
        _openPreview.LinkClicked += (_, _) => PreviewRequested?.Invoke(this, EventArgs.Empty);
        _warnings.ForeColor = Glyphs.WarningText;
        _title.Text = Strings.PathCheckTitle;
        _title.ForeColor = SystemColors.GrayText;
        var journal = Link(Strings.PathCheckJournal);
        journal.LinkClicked += (_, _) => JournalRequested?.Invoke(this, EventArgs.Empty);
        _report.LinkClicked += (_, _) => OpenReport();
        _shorten.LinkClicked += (_, _) => EditorPageRequested?.Invoke(Strings.PageDestinations);
        _archive.LinkClicked += (_, _) => EditorPageRequested?.Invoke(Strings.PageArchive);
        _actions.Controls.AddRange([journal, _report, _shorten, _archive]);

        Controls.Add(_openPreview);
        Controls.Add(_counts);
        Controls.Add(_warnings);
        Controls.Add(_title);
        Controls.Add(_summary);
        Controls.Add(_destinations);
        Controls.Add(_help);
        Controls.Add(_actions);
    }

    public TaskPreviewCard? Preview { get; private set; }

    public event EventHandler? PreviewRequested;

    public event EventHandler? JournalRequested;

    public event Action<string>? EditorPageRequested;

    public void ShowResult(TaskDefinition task, PathCheckInfo? check, bool canEdit, bool isAdmin = false)
    {
        var model = new CardModel
        {
            PathCheck = check,
            Preview = TaskPreviewCard.Create(task, check, isAdmin),
            IsMirror = task.BackupType == BackupTypes.Mirror,
            UsesArchive = task.BackupType != BackupTypes.Mirror && task.Archive.Format is ArchiveFormats.Zip or ArchiveFormats.SevenZip,
            ShortensPaths = task.Layout.ShortenIncompatiblePaths && task.BackupType != BackupTypes.Mirror && task.Archive.Format == ArchiveFormats.None,
            CanConfigurePaths = canEdit && !task.Layout.ShortenIncompatiblePaths && task.BackupType != BackupTypes.Mirror
                && task.Archive.Format == ArchiveFormats.None && task.Sources.Count > 0 && !task.Sources.Any(s => s.Kind == SourceKinds.Ssh)
                && task.Destinations.Any(d => DestinationKinds.IsFileSystem(d.Kind)),
        };
        Preview = model.Preview;
        Visible = model.HasPathCheck || model.HasPreview;
        _openPreview.Visible = _counts.Visible = model.HasPreview;
        _counts.Text = Preview?.Summary;
        _warnings.Visible = Preview?.HasWarning == true;
        _warnings.Text = Preview?.Warning;
        _title.Visible = _summary.Visible = _actions.Visible = model.HasPathCheck;
        _destinations.Visible = model.HasPathCheck && model.HasPathCheckDetails;
        _help.Visible = model.HasPathCheck && model.HasPathCheckHelp;
        _reportPath = check?.ReportPath;
        if (!model.HasPathCheck)
        {
            return;
        }

        _summary.Text = model.PathCheckSummary;
        _summary.ForeColor = model.NeedsAttention ? Glyphs.WarningText : SystemColors.ControlText;
        _destinations.Text = model.PathCheckDetails;
        _help.Text = model.PathCheckHelp;
        _report.Visible = model.HasPathReport;
        _shorten.Visible = model.ShowPathSettings;
        _archive.Visible = model.ShowArchiveSettings;
    }

    private void OpenReport()
    {
        if (_reportPath is { } path && Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // The file disappeared, its association is unavailable or the current user cannot open it.
            }
        }

        Ui.ShowWarning(this, Strings.PathCheckReportUnavailable);
    }

    private static Label Detail() => new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), UseMnemonic = false };

    private static LinkLabel Link(string text) => new()
    {
        Text = text,
        AutoSize = true,
        UseMnemonic = false,
        LinkColor = Glyphs.Blue,
        Margin = new Padding(0, 3, 10, 3),
    };
}
