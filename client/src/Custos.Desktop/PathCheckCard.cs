using Custos.Core.Ipc;
using Custos.Gui;
#if CUSTOS_WINFORMS
using CardStrings = Custos.Gui.Strings;
using Describe = Custos.Gui.Ui;
namespace Custos.Gui;
#elif CUSTOS_MAC
using CardStrings = Custos.Mac.Gui.MacStrings;
namespace Custos.Mac.Gui;
#else
using CardStrings = Custos.Desktop.DesktopStrings;
namespace Custos.Desktop;
#endif

internal sealed partial class CardModel
{
    public PathCheckInfo? PathCheck { get; init; }

    public bool ShortensPaths { get; init; }

    public bool CanConfigurePaths { get; init; }

    public bool IsMirror { get; init; }

    public bool UsesArchive { get; init; }

    private bool HandlesSourcePaths => ShortensPaths || UsesArchive;

    private long PathIssues => (HandlesSourcePaths ? PathCheck?.UnresolvedIssues : PathCheck?.Issues) ?? 0;

    private bool CheckIncomplete => PathCheck is { } check && (check.CheckFailed || (!HandlesSourcePaths && check.Incomplete));

    public bool HasPathCheck => PathCheck is not null && (!HandlesSourcePaths || NeedsAttention);

    public bool NeedsAttention => PathIssues > 0 || CheckIncomplete;

    public bool ShowPathSettings => CanConfigurePaths && PathCheck is { } check && check.Issues > check.UnresolvedIssues;

    public bool ShowArchiveSettings => CanConfigurePaths && PathIssues > 0;

    public bool HasPathReport => !string.IsNullOrEmpty(PathCheck?.ReportPath);

    public string PathCheckSummary => PathCheck is not { } check ? string.Empty
        : PathIssues > 0 ? Strings.Format(CardStrings.PathCheckIssues, Describe.Number(PathIssues), Describe.Time(check.CheckedAt))
        : Strings.Format(CheckIncomplete ? CardStrings.PathCheckIncomplete : CardStrings.PathCheckClean, Describe.Time(check.CheckedAt));

    public string? PathCheckHelp => PathIssues == 0 ? null
        : IsMirror ? CardStrings.PathCheckMirrorHelp
        : UsesArchive ? CardStrings.PathCheckArchiveHelp
        : ShortensPaths ? CardStrings.PathCheckShorteningHelp
        : CardStrings.PathCheckHelp;

    public bool HasPathCheckHelp => PathCheckHelp is not null;

    public string PathCheckDetails
    {
        get
        {
            if (PathCheck is not { } check)
            {
                return string.Empty;
            }

            // A destination can return a full diagnostic, including the path used by a probe.
            // Keep the card readable. The task journal and report hold the complete results.
            var lines = check.Destinations.Where(line => line.Length is > 0 and <= 96 && !line.Any(char.IsControl)).Take(2);
            if (CheckIncomplete && PathIssues > 0)
            {
                lines = lines.Prepend(CardStrings.PathCheckLimited);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasPathCheckDetails => PathCheckDetails.Length > 0;
}
