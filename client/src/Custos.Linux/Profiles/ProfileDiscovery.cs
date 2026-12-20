using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Profiles;

// All access to machine-specific facts stays in the agent. Dispatch is by supported
// operation, never by profile name, a script or a command supplied in JSON.
internal static class ProfileDiscovery
{
    internal static AppDefinition Read(ApplicationProfile profile, string root, AppFiles files) =>
        Find(profile, root, files) ?? throw new ApplicationPlanException("database");

    internal static AppDefinition? Find(ApplicationProfile profile, string root, AppFiles files)
    {
        // Test a distinguishing directory before reading a common .env/config.yml.
        // A missing marker means no match. An unreadable one is inconclusive.
        if (profile.Config?.MarkerDirectory is { } marker && !files.HasDirectory(Path.Combine(root, marker)))
        {
            if (files.Incomplete) throw new ApplicationPlanException("storage");
            return null;
        }
        var definition = profile.Discovery switch
        {
            ProfileStep.WordPressConfig => Site(root, files.Read(Path.Combine(root, "wp-config.php"))),
            ProfileStep.NextcloudConfig => NextcloudLayout.Read(root, files),
            ProfileStep.DovecotConfig => DovecotConfig.Parse(root, files.Read, files.Glob),
            _ when profile.Discovery.IsDatabase() && profile.Config is { } config => Database(profile, root, files, config),
            _ => throw new ApplicationPlanException("unavailable"),
        };
        if (definition is null)
        {
            // A common filename alone must not end the search above real installations.
            // Any required path or incomplete probe still warrants a blocked finding.
            bool evidence = profile.Includes.Any(item => item.IsFile
                ? files.HasFile(Path.Combine(root, item.Path)) : files.HasDirectory(Path.Combine(root, item.Path)));
            if (!evidence && !files.Incomplete)
            {
                return null;
            }
            throw new ApplicationPlanException("database");
        }
        var additional = profile.Includes.Select(item =>
            new AppPath(item.IsFile ? "profile_file" : "profile_directory", Path.Combine(root, item.Path)));
        return definition with { Kind = profile.Id, Paths = [.. definition.Paths, .. additional] };
    }

    internal static AppDefinition Site(string root, string? text) => text is null
        ? new AppDefinition("wordpress", root, [new("site", root), new("config", Path.Combine(root, "wp-config.php"))],
            null, ["wp_config_unsupported"])
        : WordPressConfig.Parse(root, text);

    private static AppDefinition? Database(ApplicationProfile profile, string root, AppFiles files, ProfileConfig config)
    {
        string path = Path.Combine(root, config.Path);
        string? text = files.Read(path, tracked: config.Storage is not null, out var stamp);
        var db = DatabaseConfig.Parse(profile.Discovery, text, config.Keys, out bool unrelated, profile, root, out string? issue);
        if (unrelated) return null;
        if (db is null) throw new ApplicationPlanException("database");
        if (issue is not null)
        {
            // Keep the finding visible for remediation, without a usable DB binding.
            return new(profile.Id, root, [new("config", path)], null, [issue]);
        }
        return new(profile.Id, root, [new("config", path)], db, [])
        {
            LocalStorage = config.Storage is null ? null : new LocalStorageWitness(root, path, config.MarkerDirectory,
                stamp, LocalStorageWitness.Digest(text!)),
        };
    }

    internal static (StrictCapturePlan Plan, string Fingerprint) Strict(ApplicationProfile profile, CancellationToken token)
    {
        if (profile is not { Discovery: ProfileStep.CarbonioLayout, Capture: ProfileStep.LvmCapture })
        {
            throw new ApplicationPlanException("unavailable");
        }
        bool checkingVolume = true;
        try
        {
            var mounts = MountTable.Read();
            // Report insufficient extents even on a host where database discovery would also fail.
            var origin = CarbonioBackupPlan.SelectVolume([], mounts, Lvm.List(out var error), error, checkSpace: false);
            if (!origin.CanSnapshot)
            {
                throw new ApplicationPlanException("storage", LinuxStrings.CliCarbonioReserve);
            }

            checkingVolume = false;
            var plan = CarbonioBackupPlan.Discover(TextWriter.Null, checkSpace: true, token);
            token.ThrowIfCancellationRequested();
            var strict = new StrictCapturePlan(plan.Source, plan.OriginUuid, [.. plan.ArchivePaths], plan.Components, plan.ConfirmLayout);
            return (strict, plan.Fingerprint);
        }
        catch (CarbonioDatabaseException)
        {
            throw new ApplicationPlanException("database", LinuxStrings.AppStrictDatabaseError);
        }
        catch (CarbonioPostgresBindingException)
        {
            throw new ApplicationPlanException("database", LinuxStrings.AppStrictPostgresError);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            throw checkingVolume ? new ApplicationPlanException("storage", LinuxStrings.AppStrictStorageError)
                : new ApplicationPlanException("unavailable", LinuxStrings.AppStrictInventoryError);
        }
    }
}
