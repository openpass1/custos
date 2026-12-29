using System.Globalization;
using System.Text;
using Custos.Core;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Core.Transfer;

namespace Custos.Gui;

/// <summary>Local review of settings in a migration file. Never receives the decrypted section.</summary>
internal static class TransferReview
{
    internal static string Summary(TaskDefinition task, ImportItem? importing = null)
    {
        var lines = new List<string>
        {
            Literal(task.Name) + " · " + Literal(task.Id),
            string.Join(" · ", Literal(Words.BackupType(task.BackupType)), TaskDescriber.ScheduleWithCatchUp(task.Schedule),
                Strings.Format(Strings.TransferState, task.Enabled ? Strings.Yes : Strings.No)),
            TaskDescriber.Retention(task),
        };
        if (task.Events.Pre.Count + task.Events.Post.Count > 0)
        {
            lines.Add(Messages.Format(Messages.DescEvents, task.Events.Pre.Count, task.Events.Post.Count));
        }
        if (task.Events.After != AfterActions.None)
        {
            lines.Add(Messages.Format(Messages.DescAfter, Literal(Words.PowerAction(task.Events.After))));
        }
        if (importing?.Here is { } here)
        {
            lines.Add(Strings.Format(Strings.TransferReplace, Literal(here.Name), here.Revision));
        }
        foreach (var (incoming, local) in importing?.LocalAccounts ?? [])
        {
            if (incoming.Kind != local.Kind)
            {
                lines.Add(Messages.TransferAccountKind + " (" + Literal(incoming.DisplayName) + " · " + Literal(incoming.Kind)
                    + " → " + Literal(local.DisplayName) + " · " + Literal(local.Kind) + ")");
            }
            else if (incoming.User != local.User || incoming.Domain != local.Domain)
            {
                lines.Add(Strings.Format(Strings.TransferLocalAccount, Literal(incoming.DisplayName), Literal(local.DisplayName)));
            }
            else
            {
                lines.Add(Strings.Format(incoming.Kind == CredentialKinds.SshKey ? Strings.TransferKeyConflict : Strings.TransferAppConflict,
                    Literal(local.DisplayName)));
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Every route and event, including arguments and database tools. Only shown on request.</summary>
    internal static string Settings(TaskDefinition task, IEnumerable<Credential> accounts)
    {
        var lines = new List<string>();
        foreach (var source in task.Sources)
        {
            Add(Strings.PageSources, source.Kind, source.Path, source.User, source.Host, Port(source.Port));
            foreach (string root in source.Helper?.Roots ?? [])
            {
                Add(Strings.PageSources, root);
            }
        }
        foreach (var db in task.DbServers)
        {
            Add(Strings.PageDatabases, db.Engine, db.Host, Port(db.Port), db.DatabasePath, db.BackupDirectory, db.ServiceName, db.BinDir);
        }
        foreach (var target in task.Destinations)
        {
            Add(Strings.PageDestinations, target.Kind, target.Host, Port(target.Port), target.Endpoint, target.Bucket, target.UsbLabel, target.Path);
        }
        var used = TaskExport.UsedCredentialIds([task]);
        foreach (var account in accounts.Where(a => used.Remove(a.Id)))
        {
            Add(Strings.ColumnAccount, account.Kind, account.DisplayName);
        }
        Events(Strings.EventsPreHeading, task.Events.Pre);
        Events(Strings.EventsPostHeading, task.Events.Post);
        return string.Join(Environment.NewLine, lines);

        static string? Port(int? value) => value?.ToString(CultureInfo.InvariantCulture);

        void Add(string heading, params string?[] values) =>
            lines.Add(heading + " · " + string.Join(" · ", values.Where(v => !string.IsNullOrEmpty(v)).Select(Literal)));

        void Events(string heading, IEnumerable<TaskEvent> events)
        {
            foreach (var item in events)
            {
                Add(heading, item.Kind);
                if (item.Command is not null || !string.IsNullOrEmpty(item.Args))
                {
                    lines.Add(Strings.EventProgram + " " + Literal(item.Command));
                    lines.Add(Strings.EventArguments + " " + Literal(item.Args));
                }
                if (item.Service is not null)
                {
                    lines.Add(Strings.EventService + " " + Literal(item.Service));
                }
            }
        }
    }

    // Never let an untrusted name or argument add lines or hide text with direction controls.
    internal static string Literal(string? value)
    {
        var text = new StringBuilder();
        foreach (char c in value ?? string.Empty)
        {
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                text.Append(c);
            }
        }
        return text.ToString();
    }

    internal static string Completed(ImportBuild build)
    {
        var lines = new List<string> { Strings.Format(Strings.ImportFileDone, build.Request.Tasks.Count) };
        if (build.SpareCount > 0)
        {
            lines.Add(Strings.Format(Strings.ImportFileSpareDone, build.SpareCount));
        }
        if (build.Request.Tasks.Count > 0 && build.Request.Tasks.All(t => !t.Enabled))
        {
            lines.Add(Strings.ImportDoneDisabled);
        }
        if (build.SwitchedOff.Count > 0)
        {
            lines.Add(Strings.Format(Strings.ImportFileSwitchedOff, string.Join(", ", build.SwitchedOff.Select(Literal))));
        }
        return string.Join(Environment.NewLine, lines);
    }
}
