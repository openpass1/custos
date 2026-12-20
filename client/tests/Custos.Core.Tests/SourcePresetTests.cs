using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

/// <summary>Pin both shipped helper configurations before extending source selection with application profiles.</summary>
public sealed class SourcePresetTests
{
    [Theory]
    [InlineData(RemotePresets.IspmanagerSites, "/var/www|/etc/nginx|/var/spool/cron/crontabs")]
    [InlineData(RemotePresets.IspmanagerFull, "/var/www|/etc|/usr/local/mgr5/etc|/var/spool/cron/crontabs")]
    public void Ispmanager_helper_settings_and_exact_config_are_stable(string preset, string roots)
    {
        string[] excludes = ["/var/www/*/data/logs", "/var/www/*/data/tmp", "/var/www/*/data/mod-tmp", "/var/www/httpd-logs"];
        var settings = HelperSetup.Preset(preset);
        Assert.Equal(roots.Split('|'), settings.Roots);
        Assert.Equal(excludes, settings.Excludes);
        Assert.Equal(["mariadb"], settings.DbEngines);
        Assert.Empty(settings.DbExclude);
        Assert.True(string.IsNullOrEmpty(settings.DbDefaultsFile));
        string expected = $"# Written by the CUSTOS wizard ({preset}). Format: docs/CUSTOS-remote-pull.md, 3.2\n"
            + string.Concat(roots.Split('|').Select(path => "root       = " + path + "\n"))
            + string.Concat(excludes.Select(path => "exclude    = " + path + "\n"))
            + "db_engine  = mariadb\n";
        Assert.Equal(expected, HelperSetup.Config(settings, preset));
        settings.Excludes.Clear();
        Assert.Equal(expected, HelperSetup.Config(HelperSetup.Preset(preset), preset));
    }
}
