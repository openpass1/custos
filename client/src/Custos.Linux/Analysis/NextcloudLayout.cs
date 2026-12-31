using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

internal sealed record NextcloudBuild(string Version, string StockApps);

// The administrator takes the installation offline. This operation never invokes PHP,
// writes to the site, changes maintenance mode, or accepts a command from the profile.
internal sealed record NextcloudLayout(string Root, string Data, string SettingsDigest,
    (ulong Inode, long Seconds, uint Nanoseconds) Stamp, bool ExtraApps, NextcloudBuild Build)
{
    // Reproduce with tools/nextcloud-stock-digest.py and each clean release in the restore lab.
    // Bind apps to its own release for both planning and the guard before publication.
    private const string Occ = "5D894E9078C58C5A74A1C8EEE9DB942A45DE07EFB6F50378E641FD9BFF64D95E";
    internal static NextcloudBuild BuildFor(string versionDigest, string? occDigest) => (versionDigest, occDigest) switch
    {
        ("353D95F3446641B1DF3141940720D8AA670DE3B168A26632E1DE46564FC45B16", Occ) =>
            new("32.0.5", "998A138E38C2CFB2DE8420BE69662688F484A4CC6474BB53C80AC9D4D33F484C"),
        ("98F44748ABE72413DF8AAC79D5CF807586BD94F2C73E784BC5F02DD696E61E39", Occ) =>
            new("32.0.15", "853C75346DBAEF5C315562E1E7D4E6BDCF5CCEF6F4725D17D1604AF20B23458B"),
        _ => throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcVersion),
    };

    internal static AppDefinition Read(string root, AppFiles files)
    {
        if (files.HasFile(Path.Combine(root, "wp-config.php")) || files.HasFile(Path.Combine(root, "dovecot.conf")))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppDiscoveryAmbiguous);
        }
        string folder = Path.Combine(root, "config");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NEXTCLOUD_CONFIG_DIR"))
            || files.Glob(Path.Combine(folder, "*.config.php")).Length != 0 || files.Incomplete)
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcFragments);
        }
        string settings = Path.Combine(folder, "config.php");
        string? text = files.Read(settings, tracked: true, out var stamp);
        string? version = files.Read(Path.Combine(root, "version.php"), tracked: true, out _);
        var app = NextcloudConfig.ForBackup(root, text, version);
        string? occ = files.Read(Path.Combine(root, "occ"), tracked: true, out _);
        var build = BuildFor(Digest(version!), occ is null ? null : Digest(occ));

        string data = app.Paths.Single(p => p.Role == "data").Path;
        var storage = files.At(data);
        string marker = Path.Combine(data, ".ncdata");
        if (storage.Read(marker)?.TrimEnd('\r', '\n') != "# Nextcloud data directory\n# Do not change this file"
            || !storage.HasDirectory(app.Paths.Single(p => p.Role == "appdata").Path))
        {
            throw new ApplicationPlanException("storage", LinuxStrings.AppNcDataMarker);
        }
        string extra = Path.Combine(root, "custom_apps");
        bool custom = files.HasDirectory(extra);
        if (!files.HasDirectory(Path.Combine(root, "themes")) || !files.HasDirectory(Path.Combine(root, "apps"))
            || !custom && files.HasFile(extra) || files.Incomplete || storage.Incomplete)
        {
            throw new ApplicationPlanException("storage", LinuxStrings.AppNcPath);
        }

        // Stock code is restored from the same distribution. Changes must stop the
        // run, never silently omit an added app. Require the selected marker files
        // even after collapsing their parent folders into recursive sources.
        var paths = app.Paths.Where(p => p.Role != "apps").ToList();
        paths.Add(new("settings", settings));
        paths.Add(new("data_marker", marker));
        if (custom)
        {
            paths.Add(new("custom_apps", extra));
        }
        return app with
        {
            Paths = [.. paths],
            Nextcloud = new(root, data, Digest(text!), stamp, custom, build),
        };
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal void CheckDatabase(IDbClient client, CancellationToken token)
    {
        if (client is not ProcessDbClient process || !process.CheckNextcloudStorage(Data, Build.Version, token))
        {
            throw new ApplicationPlanException("unavailable", LinuxStrings.AppNcDatabaseLayout);
        }
    }

    internal void CheckStock(CancellationToken token)
    {
        try
        {
            var input = new AppFiles(Root, token);
            if (input.TreeDigest(Path.Combine(Root, "apps")) != Build.StockApps)
            {
                throw new ApplicationPlanException("storage", LinuxStrings.AppNcStock);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new ApplicationPlanException("storage", LinuxStrings.AppNcPath);
        }
    }

    // Only the agent holds this per-run guard. It has no reference to a destination.
    internal Action<CancellationToken> Guard(IBackupPlatform platform, TaskDatabaseServer server) => token =>
    {
        try
        {
            RequireSameSettings(token);
            CheckStock(token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var account = server.CredentialId is { } id ? platform.GetDbAccount(id) : null;
            CheckDatabase(platform.CreateDbClient(server, account), timeout.Token);
            RequireSameSettings(token);
        }
        catch (Exception ex) when (ex is ApplicationPlanException or DbException or IOException or UnauthorizedAccessException
            or ArgumentException or OperationCanceledException or BackupException or Custos.Core.Agent.ConfigException)
        {
            token.ThrowIfCancellationRequested();
            throw new BackupException(LinuxStrings.AppNcCaptureChanged);
        }
    };

    private void RequireSameSettings(CancellationToken token)
    {
        if (Read(Root, new AppFiles(Root, token)).Nextcloud != this)
        {
            throw new ApplicationPlanException("plan_changed");
        }
    }
}
