using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // This is a read of one completed, local, administrator-initiated test. Neither a request nor a
    // preview id can supply paths to scan. A save, a credential change or another test retires the id.
    public TaskPreviewResult ReadTaskPreview(TaskPreviewRequest request)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(request.TaskId) &&
                _sourceVolumes.TryGetValue(request.TaskId, out var work) &&
                work.Preview is { } preview &&
                work.Info.PathCheck?.Preview is { } summary && summary.Id == request.PreviewId &&
                work.Task.Revision == request.Revision && _config.GetTask(request.TaskId)?.Revision == request.Revision)
            {
                return preview;
            }
        }
        throw new AgentRequestException(PipeProtocol.Errors.Conflict, Messages.SelectionExpired);
    }

    private sealed partial class TaskPathCheck
    {
        // The journal can be read by other local users. Keep examples only in memory. Bounded by
        // characters as well as examples, even for long POSIX names and very large trees.
        private const int SelectionLimit = 32 * 1024;
        private const int SampleLimit = 24;
        private readonly StringBuilder? _selection;
        private Dictionary<string, string>? _volumes;
        private long _selectedFiles;
        private long _excludedEntries;
        private int _selectedDatabases;
        private int _missingDatabases;
        private int _checkedDestinations;
        private bool _truncated;
        private bool _sharedVolume;

        public void PreviewLine(string line)
        {
            if (_selection is null)
            {
                return;
            }
            if (line.Length <= SelectionLimit - _selection.Length)
            {
                string escaped = ReportLine(line);
                if (escaped.Length + Environment.NewLine.Length <= SelectionLimit - _selection.Length)
                {
                    _selection.AppendLine(escaped);
                    return;
                }
            }
            _truncated = true;
        }

        public void PreviewFilters(TaskFilters filters)
        {
            foreach (string mask in filters.Include)
            {
                PreviewLine(Messages.Format(Messages.SelectionInclude, mask));
            }
            foreach (string mask in filters.Exclude)
            {
                PreviewLine(Messages.Format(Messages.SelectionExclude, mask));
            }
            foreach (string mask in filters.ExcludeDirs)
            {
                PreviewLine(Messages.Format(Messages.SelectionExcludeDir, mask));
            }
        }

        public void PreviewDestination(string label, string? volume)
        {
            _checkedDestinations++;
            RecordSelection("destination", label, volume ?? string.Empty);
            PreviewLine(Messages.Format(Messages.SelectionTarget, label));
            if (volume is not null)
            {
                _volumes ??= new Dictionary<string, string>(StringComparer.Ordinal);
                if (!_volumes.TryAdd(volume, label))
                {
                    _sharedVolume = true;
                    PreviewLine(Messages.Format(Messages.SelectionSameVolume, _volumes[volume], label));
                }
            }
        }

        public void PreviewDatabases(int selected, int missing)
        {
            _selectedDatabases += selected;
            _missingDatabases += missing;
        }

        public void PreviewSelected(string path, bool direct)
        {
            if (_selection is null)
            {
                return;
            }
            if (++_selectedFiles <= SampleLimit || direct)
            {
                PreviewLine(Messages.Format(direct ? Messages.SelectionDirect : Messages.SelectionSelected, path));
            }
            else
            {
                _truncated = true;
            }
        }

        public void PreviewExcluded(string path, string reason)
        {
            if (++_excludedEntries <= SampleLimit)
            {
                PreviewLine(Messages.Format(Messages.SelectionExcluded, path, reason));
            }
            else
            {
                _truncated = true;
            }
        }

        public TaskPreviewResult? CompletePreview(long? bytes)
        {
            if (_selection is null)
            {
                return null;
            }

            _result.Preview = new TaskPreviewSummary(Guid.NewGuid().ToString("N"), _selectedFiles,
                _excludedEntries, _selectedDatabases, _missingDatabases, _sharedVolume);
            return new TaskPreviewResult(PreviewText(bytes));
        }

        private bool IncompleteSelection => _result.CheckFailed || _result.Incomplete || _result.UnresolvedIssues > 0
            || _result.Issues > 0 && (_task.BackupType == BackupTypes.Mirror
                || _task.Archive.Format == ArchiveFormats.None && !_task.Layout.ShortenIncompatiblePaths);

        private string PreviewText(long? bytes)
        {
            var text = new StringBuilder();
            if (!IsTemplate)
            {
                text.AppendLine(Messages.Format(Messages.SelectionDate, _result.CheckedAt.ToString("g", Messages.FormatCulture)));
            }
            text.AppendLine(Messages.SelectionScope);
            if (BackupForecast.MixedCaptureWarning(_task) is { } warning)
            {
                text.AppendLine(warning);
            }
            text.AppendLine(Messages.Format(Messages.SelectionTotals, _selectedFiles,
                bytes is { } size ? Sizes.Format(size) : "—", _excludedEntries, _selectedDatabases, _missingDatabases));
            if (IncompleteSelection)
            {
                text.AppendLine(IsTemplate ? Messages.Format(Messages.PathCheckPartial, _result.Issues) : Messages.SelectionPartial);
            }
            if (_sharedVolume)
            {
                text.AppendLine(Messages.SelectionVolumeWarning);
            }
            if (_truncated)
            {
                text.AppendLine(Messages.SelectionSamples);
            }
            text.AppendLine().Append(_selection).AppendLine().Append(Messages.SelectionRestore);
            return text.ToString();
        }
    }
}
