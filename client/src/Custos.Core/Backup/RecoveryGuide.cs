using System.Globalization;
using System.Text;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>A bounded, local guide to the planned restore. Does not open any paths or render executable commands.</summary>
public static class RecoveryGuide
{
    public const int MaxBytes = 64 * 1024;
    private const int FieldLimit = 384;

    public static string Build(RecoveryPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var text = new StringBuilder();
        var header = plan.Header;
        text.AppendLine(Messages.RecoveryGuideTitle);
        text.AppendLine(Messages.Format(Messages.RecoveryGuidePoint, Field(header.TaskName), Field(header.SetName),
            Date(header.StartedAt), Field(Words.BackupType(header.BackupType))));
        text.AppendLine(Messages.RecoveryGuidePreview);
        text.AppendLine(plan.ManifestVerified ? Messages.RecoveryGuideVerified : Messages.RecoveryGuideUnchecked);
        if (plan.ManifestVerified)
        {
            text.AppendLine(Messages.RecoveryTarget);
        }
        if (plan.SourceIncomplete || header.HasMissingSourceData)
        {
            text.AppendLine(Messages.RestoreSetIncomplete);
        }
        text.AppendLine(Messages.Format(Messages.RecoveryGuideCounts, plan.FilesSelected, plan.FilesSkipped, plan.Conflicts));
        if (plan.Conflicts > 0)
        {
            text.AppendLine(Messages.RecoveryGuideConflict);
        }
        if (plan.FilesSkipped > 0 || plan.Dumps.Any(d => d.Skipped))
        {
            text.AppendLine(Messages.RecoveryGuideSkipWarning);
        }
        Rows(text, plan.Problems, 3, (problem, _) => Field(problem));

        text.AppendLine();
        text.AppendLine(Messages.Format(Messages.RecoveryGuideTarget,
            plan.TargetFolder is null ? Messages.RestoreToOriginal : Field(plan.TargetFolder)));
        text.AppendLine(plan.Existing switch
        {
            RestoreExisting.Skip => Messages.RecoveryGuideSkip,
            RestoreExisting.Overwrite => Messages.RecoveryGuideReplace,
            RestoreExisting.OverwriteOlder => Messages.RecoveryGuideOlder,
            _ => Messages.RestoreInvalidPolicy,
        });
        text.AppendLine(Messages.Format(Messages.RecoveryGuideChain, plan.Chain.Count));
        Rows(text, plan.Chain, 12, (set, index) =>
        {
            string storage = set.Storage == SetStorage.Folder ? Messages.RecoveryGuideFolder : set.Format switch
            {
                ArchiveFormats.Zip => "ZIP",
                ArchiveFormats.SevenZip => "7z",
                _ => Messages.RecoveryGuideUnavailable,
            };
            return string.Create(Messages.FormatCulture,
                $"{index + 1}. {Field(set.Header.SetName)} · {Field(Words.BackupType(set.Header.BackupType))} · {storage} · {Date(set.Header.StartedAt)}");
        });

        if (header.Sources.Count > 0)
        {
            text.AppendLine();
            text.AppendLine(Messages.Format(Messages.RecoveryGuideSources, header.Sources.Count));
            Rows(text, header.Sources, 8, (source, _) => Field(source.Path) + " -> "
                + (string.IsNullOrEmpty(source.Target) ? Messages.RecoveryGuideRoot : Field(source.Target)));
        }
        if (plan.FilesSelected > 0 || plan.Examples.Count > 0)
        {
            text.AppendLine(Messages.RecoveryGuideExamples);
            Rows(text, plan.Examples, 8, (file, _) => Action(file.Skipped) + " · " + Field(file.SetName)
                + " · " + Field(file.Source) + " -> " + Field(file.Destination), plan.FilesSelected);
        }

        text.AppendLine();
        text.AppendLine(Messages.RecoveryGuideFileCheck);
        text.AppendLine(Messages.RecoveryGuideFileSteps);
        text.AppendLine(Messages.RecoveryGuideRetry);
        if (plan.Dumps.Count > 0)
        {
            AppendDumps(text, plan);
        }
        return Bounded(text);
    }

    private static void AppendDumps(StringBuilder text, RecoveryPlan plan)
    {
        string? folder = plan.DumpsFolder ?? plan.TargetFolder;
        var engines = new HashSet<string>(StringComparer.Ordinal);
        int skipped = 0, missing = 0, incomplete = 0, uncertain = 0;
        bool roles = false;
        foreach (var dump in plan.Dumps)
        {
            if (Unavailable(dump))
            {
                missing++;
            }
            else if (dump.Skipped)
            {
                skipped++;
            }
            else if (dump.Complete == false)
            {
                incomplete++;
            }
            else if (dump.Complete is null)
            {
                uncertain++;
            }
            else if (dump.Name is null)
            {
                roles = true;
            }
            else
            {
                // Keep one instruction per supported provider, even if its path falls outside the example budget.
                engines.Add(DbEngines.IsKnown(dump.Engine) ? dump.Engine : string.Empty);
            }
        }

        text.AppendLine();
        text.AppendLine(Messages.Format(Messages.RecoveryGuideDumps, plan.Dumps.Count, skipped, missing));
        text.AppendLine(folder is null ? Messages.RecoveryGuideNoDumpFolder : Messages.Format(Messages.RecoveryGuideDumpFolder, Field(folder)));
        if (incomplete > 0)
        {
            text.AppendLine(Messages.Format(Messages.RecoveryGuideIncompleteDumps, incomplete));
        }
        if (uncertain > 0)
        {
            text.AppendLine(Messages.Format(Messages.RecoveryGuidePendingDumps, uncertain));
        }
        Rows(text, plan.Dumps, 12, (dump, _) =>
        {
            string engine = DbEngines.IsKnown(dump.Engine) ? DbEngines.Title(dump.Engine) : Messages.RecoveryGuideUnavailable;
            string name = dump.Name is null ? Messages.RecoveryGuideRoles : Field(dump.Name);
            string action = Unavailable(dump) ? Messages.RecoveryGuideUnavailable : dump switch
            {
                { Skipped: true } => Messages.RecoveryGuideOmit,
                { Complete: false } => Messages.RecoveryGuideIncompleteDump,
                { Complete: null } => Messages.RecoveryGuidePendingDump,
                _ => Messages.RecoveryGuideCopy,
            };
            return action + " · " + engine + " · " + name + " · " + Field(dump.Source) + " -> " + Field(dump.Destination);
        });
        if (engines.Count == 0 && !roles)
        {
            return;
        }

        text.AppendLine();
        if (engines.Count > 0 && plan.Header.HasOrdinaryFileSources)
        {
            text.AppendLine(Messages.MixedCaptureResult);
        }
        text.AppendLine(Messages.RecoveryGuideImport);
        text.AppendLine(Messages.ReadmeBinary);
        text.AppendLine(Messages.RecoveryGuideIsolation);
        if (roles)
        {
            text.AppendLine(Messages.RecoveryGuideRoleWarning);
            if (engines.Count == 0)
            {
                return;
            }
        }
        if (engines.Contains(DbEngines.MySql) || engines.Contains(DbEngines.MariaDb))
        {
            text.AppendLine(Messages.RecoveryGuideMysql);
        }
        if (engines.Contains(DbEngines.PostgreSql))
        {
            text.AppendLine(Messages.RecoveryGuidePostgres);
            text.AppendLine(Messages.ReadmePostgresNote);
        }
        foreach (string engine in engines.Where(e => !DbEngines.IsSqlDump(e)).OrderBy(e => e, StringComparer.Ordinal))
        {
            text.AppendLine(engine switch
            {
                DbEngines.Sqlite => Messages.ReadmeSqlite,
                DbEngines.SqlServer => Messages.ReadmeSqlServer,
                DbEngines.Oracle => Messages.ReadmeOracle,
                DbEngines.MongoDb => Messages.ReadmeMongo,
                DbEngines.Firebird => Messages.ReadmeFirebird,
                _ => Messages.RecoveryGuideUnknownDb,
            });
        }
        text.AppendLine(Messages.RecoveryGuideValidate);

        bool Unavailable(RecoveryDump dump) =>
            folder is null || string.IsNullOrEmpty(dump.Source) || string.IsNullOrEmpty(dump.Destination);
    }

    private static string Date(DateTimeOffset value) =>
        value == default ? Messages.RecoveryGuideUnavailable : value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string Action(bool skipped) => skipped ? Messages.RecoveryGuideOmit : Messages.RecoveryGuideCopy;

    // Reserve room for every section. Many long paths must not crowd out the manual recovery instructions.
    private static void Rows<T>(StringBuilder text, IReadOnlyList<T> rows, int kibibytes, Func<T, int, string> render, long total = 0)
    {
        int left = kibibytes * 1024;
        int shown = 0;
        for (; shown < rows.Count; shown++)
        {
            string line = render(rows[shown], shown);
            left -= Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            if (left < 0)
            {
                break;
            }
            text.AppendLine(line);
        }
        long omitted = Math.Max(total, rows.Count) - shown;
        if (omitted > 0)
        {
            text.AppendLine(Messages.Format(Messages.RecoveryGuideOmitted, omitted));
        }
    }

    // Drop whole lines only if future translations exceed the space reserved for fixed instructions.
    private static string Bounded(StringBuilder text)
    {
        string value = text.ToString();
        if (Encoding.UTF8.GetByteCount(value) <= MaxBytes)
        {
            return value;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int last = Array.LastIndexOf(bytes, (byte)'\n', MaxBytes - Encoding.UTF8.GetByteCount(Messages.RecoveryGuideShortened) - 1);
        return Encoding.UTF8.GetString(bytes, 0, last + 1) + Messages.RecoveryGuideShortened;
    }

    // The local guide intentionally shows paths. Do not copy connection URLs, driver diagnostics,
    // database servers or credentials into it. Keep quoted data on a single line, including on RTL displays.
    private static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Messages.RecoveryGuideUnavailable;
        }
        string prefix = value[..Math.Min(value.Length, FieldLimit + 32)];
        string address = prefix.Length >= 3 && prefix[1] == ':' && prefix[2] is '\\' or '/' ? prefix[3..] : prefix;
        if (prefix.Contains("://", StringComparison.Ordinal)
            || (address.Contains('@', StringComparison.Ordinal) && address.Contains(':', StringComparison.Ordinal))
            || prefix.Contains("password=", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("pwd=", StringComparison.OrdinalIgnoreCase)
            || prefix.Contains("token=", StringComparison.OrdinalIgnoreCase))
        {
            return Messages.RecoveryGuidePrivate;
        }

        var label = new StringBuilder().Append('"');
        Span<char> buffer = stackalloc char[2];
        foreach (var rune in value.EnumerateRunes())
        {
            if (label.Length >= FieldLimit)
            {
                return label.Append("…\" ").Append(Messages.RecoveryGuideShortened).ToString();
            }
            if (rune.Value == '"' || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                label.Append(rune.IsBmp ? "\\u" : "\\U").Append(rune.Value.ToString(rune.IsBmp ? "X4" : "X8", CultureInfo.InvariantCulture));
            }
            else
            {
                int count = rune.EncodeToUtf16(buffer);
                label.Append(buffer[..count]);
            }
        }
        return label.Append('"').ToString();
    }
}
