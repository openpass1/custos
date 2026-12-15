using System.Globalization;
using System.Text;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static void WriteApplications(StringBuilder output, ApplicationReview review, StorageInventory storage)
    {
        bool discovery = review.Discover is not null;
        output.AppendLine().AppendLine(discovery ? LinuxStrings.AppDiscovery : LinuxStrings.AppPlans);
        if (discovery && review.SearchRoots is { Length: > 0 } roots)
        {
            output.AppendLine(LinuxStrings.Format(LinuxStrings.AppSearchRoots, string.Join(", ", roots.Select(Terminal))));
        }
        if (review.Incomplete)
        {
            output.AppendLine(LinuxStrings.AppIncomplete);
            foreach (string warning in review.SearchWarnings ?? [])
            {
                output.AppendLine("  " + AppWords(warning));
            }
        }
        if (review.Plans.Length == 0 && !review.Incomplete)
        {
            output.AppendLine(discovery ? LinuxStrings.AppDiscoveryEmpty : LinuxStrings.AppNoPlans);
        }
        foreach (var plan in review.Plans)
        {
            output.AppendLine(CultureInfo.InvariantCulture, $"{Product(plan.Kind)} · {Terminal(plan.Root)} · {AppWords(plan.State)}");
            if (plan.Installed is { } pin)
            {
                output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.ProfileApproval, Terminal(plan.Kind), pin.Revision, Terminal(pin.Sha256)));
            }
            if (plan.Evidence is { Length: > 0 } evidence)
            {
                output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.AppEvidence, string.Join(", ", evidence.Select(Terminal))));
            }
            foreach (var path in plan.Paths)
            {
                var fact = storage.Paths.FirstOrDefault(item => item.Path == path.Path);
                string target = fact?.Resolved is { } actual && actual != path.Path ? $" → {Terminal(actual)}" : "";
                string mount = fact?.MountId is { } id ? $" [#{id}]" : "";
                string state = fact?.State == "found" ? "" : " · " + FactWords(fact?.State ?? "unknown");
                output.AppendLine(CultureInfo.InvariantCulture, $"  {AppWords(path.Role)} · {Terminal(path.Path)}{target}{mount}{state}");
            }
            if (plan.Database is { } db && plan.Binding is { } binding)
            {
                string host = db.Host.Contains(':') ? $"[{db.Host}]" : db.Host;
                string endpoint = db.Socket ?? (db.Port is { } port ? $"{host}:{port.ToString(CultureInfo.InvariantCulture)}" : host);
                string engine = db.Family == "mysql" ? "MySQL/MariaDB" : "PostgreSQL";
                output.AppendLine(CultureInfo.InvariantCulture, $"  {LinuxStrings.AppDb} · {engine} · {Terminal(endpoint)} · {Terminal(db.Name)}");
                string source = binding.Source is { } number ? $" #{number}" : "";
                output.AppendLine(CultureInfo.InvariantCulture, $"  {LinuxStrings.AppBinding}{source} · {AppWords(binding.Endpoint)}");
                if (binding.Source is not null)
                {
                    output.AppendLine(CultureInfo.InvariantCulture, $"  {AppWords(binding.Selection)} · {AppWords(binding.Scope)} · {AppWords(binding.Visibility)}");
                }
                output.AppendLine("  " + AppWords(binding.Grants));
            }
            foreach (string issue in plan.Issues)
            {
                output.AppendLine(CultureInfo.InvariantCulture, $"  {LinuxStrings.AppNotice} · {AppWords(issue)}");
            }
        }
        if (review.Changes is { } changes)
        {
            output.AppendLine().AppendLine(LinuxStrings.AppChanges);
            if (changes.Length == 0 && !review.Incomplete)
            {
                output.AppendLine(LinuxStrings.AppUnchangedSummary);
            }
            foreach (var change in changes)
            {
                string path = change.Path is { } value ? $" · {Terminal(value)}" : "";
                string product = discovery ? Product(change.Kind) + " · " : "";
                output.AppendLine(CultureInfo.InvariantCulture, $"  {product}{Terminal(change.Root)} · {AppWords(change.Change)}{path}");
                if (change.Expected is { } expected)
                {
                    output.AppendLine("    " + LinuxStrings.AppExpected + " · " + Mount(expected));
                }
                if (change.Actual is { } actual)
                {
                    output.AppendLine("    " + LinuxStrings.AppActual + " · " + Mount(actual));
                }
            }
        }
        output.AppendLine(LinuxStrings.AppNote).AppendLine();

        static string Product(string kind) => Terminal(ProfileCatalog.Find(kind)?.Name ?? kind);
    }

    private static string Mount(VolumeFact volume)
    {
        string label = volume.Volume is { } value ? $" · {Terminal(value)}" : "";
        string root = volume.Root == "/" ? "" : $" · {Terminal(volume.Root)}";
        return $"{Terminal(volume.MountPoint)} · {Terminal(volume.FileSystem)}{label}{root} · {Terminal(volume.Identity[..Math.Min(12, volume.Identity.Length)])}";
    }

    private static string AppWords(string code) => code switch
    {
        "shared_database" => LinuxStrings.AppSharedDatabase,
        "site" => LinuxStrings.AppSite,
        "config" => LinuxStrings.AppConfig,
        "profile_storage" => LinuxStrings.ProfileStorage,
        "profile_changed" => LinuxStrings.AppExternalChanged,
        "profile_directory" => LinuxStrings.AppExternalDirectory,
        "profile_file" => LinuxStrings.AppExternalFile,
        "data" => LinuxStrings.AppData,
        "themes" => LinuxStrings.AppThemes,
        "apps" => LinuxStrings.AppApps,
        "custom_apps" => LinuxStrings.AppCustomApps,
        "content" => LinuxStrings.AppContent,
        "uploads" => LinuxStrings.AppUploads,
        "mail" => LinuxStrings.AppMail,
        "home" => LinuxStrings.AppHome,
        "archive" => LinuxStrings.AppArchive,
        "index" => LinuxStrings.AppIndex,
        "control" => LinuxStrings.AppControl,
        "transport_uncertain" => LinuxStrings.AppTransportUncertain,
        "no_task" => LinuxStrings.AppNoTask,
        "no_match" => LinuxStrings.AppNoMatch,
        "ambiguous" => LinuxStrings.AppAmbiguous,
        "configured" => LinuxStrings.AppConfigured,
        "not_visible" => LinuxStrings.AppNotVisible,
        "case_unknown" => LinuxStrings.AppCaseUnknown,
        "selected" => LinuxStrings.AppSelected,
        "excluded" => LinuxStrings.AppExcluded,
        "single" => LinuxStrings.AppSingle,
        "all" => LinuxStrings.AppAll,
        "multiple" => LinuxStrings.AppMultiple,
        "server_accounts" => LinuxStrings.AppServerAccounts,
        "cluster_globals" => LinuxStrings.AppClusterGlobals,
        "config_incomplete" => LinuxStrings.AppConfigIncomplete,
        "storage_unconfirmed" => LinuxStrings.AppStorageUnconfirmed,
        "storage_outside" => LinuxStrings.AppStorageOutside,
        "storage_override" => LinuxStrings.AppStorageOverride,
        "storage_review" => LinuxStrings.AppStorageReview,
        "path_unconfirmed" => LinuxStrings.AppPathUnconfirmed,
        "probe_incomplete" => LinuxStrings.AppProbeIncomplete,
        "added" => LinuxStrings.AppAdded,
        "removed" => LinuxStrings.AppRemoved,
        "not_observed" => LinuxStrings.AppNotObserved,
        "changed" => LinuxStrings.AppChanged,
        "unchanged" => LinuxStrings.AppUnchanged,
        "blocked" => LinuxStrings.AppBlocked,
        "discovery_ambiguous" => LinuxStrings.AppDiscoveryAmbiguous,
        "discovery_partial" => LinuxStrings.AppDiscoveryPartial,
        "discovery_limit" => LinuxStrings.AppDiscoveryLimit,
        "marker_changed" => LinuxStrings.AppMarkerChanged,
        "database_changed" => LinuxStrings.AppDatabaseChanged,
        "binding_changed" => LinuxStrings.AppBindingChanged,
        "observations_changed" => LinuxStrings.AppObservationsChanged,
        "path_added" => LinuxStrings.AppPathAdded,
        "path_removed" => LinuxStrings.AppPathRemoved,
        "target_changed" => LinuxStrings.AppTargetChanged,
        "mount_missing" => LinuxStrings.AppMountMissing,
        "mount_added" => LinuxStrings.AppMountAdded,
        "mount_replaced" => LinuxStrings.AppMountReplaced,
        "wp_config_unsupported" => LinuxStrings.AppWpConfigUnsupported,
        "wp_database_unknown" => LinuxStrings.AppWpDatabaseUnknown,
        "wp_content_unknown" => LinuxStrings.AppWpContentUnknown,
        "wp_uploads_unknown" => LinuxStrings.AppWpUploadsUnknown,
        "wp_uploads_default" => LinuxStrings.AppWpUploadsDefault,
        "wp_multisite" => LinuxStrings.AppWpMultisite,
        "dovecot_config" => LinuxStrings.AppDovecotConfig,
        "dovecot_limit" => LinuxStrings.AppDovecotLimit,
        "mail_location" => LinuxStrings.AppMailLocation,
        "mail_template" => LinuxStrings.AppMailTemplate,
        "mail_overrides" => LinuxStrings.AppMailOverrides,
        "mail_sql" => LinuxStrings.AppMailSql,
        "mail_sql_ambiguous" => LinuxStrings.AppMailSqlAmbiguous,
        "nc_config_fragments" => LinuxStrings.AppNcFragments,
        "nc_unconfirmed_root" => LinuxStrings.AppNcRoot,
        "nc_path_unsafe" => LinuxStrings.AppNcPath,
        "nc_config_unsupported" => LinuxStrings.AppNcConfig,
        "nc_not_installed" => LinuxStrings.AppNcInstalled,
        "nc_database_unknown" => LinuxStrings.AppNcDatabase,
        "nc_data_unknown" => LinuxStrings.AppNcData,
        "nc_data_marker" => LinuxStrings.AppNcDataMarker,
        "nc_objectstore" => LinuxStrings.AppNcObjectStore,
        "nc_apps_paths" => LinuxStrings.AppNcApps,
        "nc_complex_storage" => LinuxStrings.AppNcStorage,
        "nc_live" => LinuxStrings.AppNcLive,
        "nc_distribution" => LinuxStrings.AppNcDistribution,
        "nc_offline" => LinuxStrings.AppNcOffline,
        "nc_review" => LinuxStrings.AppNcReview,
        _ => FactWords(code),
    };
}
