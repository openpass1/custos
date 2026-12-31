using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class NextcloudConfigTests
{
    private const string Root = "/var/www/cloud";
    private const string Database = "'dbtype' => 'mysql', 'dbname' => 'cloud', 'dbhost' => '127.0.0.1:14306'";
    private const string Data = "'datadirectory' => '/mnt/storage/Данные/'";

    private static AppDefinition Read(string fields) =>
        NextcloudConfig.Parse(Root, "<?php\n$CONFIG = [ 'installed' => true, " + fields + " ];");

    [Fact]
    public void Reads_the_occ_layout_and_keeps_only_the_selected_top_level_literals()
    {
        var site = NextcloudConfig.Parse(Root + "/", """
            <?php
            $CONFIG = array (
              'passwordsalt' => 'not-in-report',
              'secret' => 'dbhost, \'dbpassword\', not-in-report',
              'trusted_domains' =>
              array (
                0 => 'localhost',
                1 => '127.0.0.1:18080',
              ),
              'datadirectory' => '/var/www/cloud/data',
              'version' => '32.0.5.0',
              'dbtype' => 'mysql',
              'overwrite.cli.url' => 'http://localhost',
              'dbname' => 'cloud',
              'dbhost' => '127.0.0.1:14306',
              'dbport' => '',
              'dbtableprefix' => 'oc_',
              'mysql.utf8mb4' => true,
              'dbuser' => 'not-in-report',
              'dbpassword' => 'not-in-report',
              'installed' => true,
              'instanceid' => 'not-in-report',
              'maintenance' => true,
              'other' => array ('datadirectory' => '/etc', 'dbhost' => 'decoy'),
            );
            """);
        Assert.Equal("nextcloud", site.Kind);
        Assert.Equal(Root, site.Root);
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 14306, "cloud"), site.Database);
        Assert.Equal([new AppPath("config", Root + "/config"), new("data", Root + "/data"),
            new("themes", Root + "/themes"), new("apps", Root + "/apps")], site.Paths);
        Assert.Equal(["nc_review"], site.Issues);
    }

    [Fact]
    public void Reads_short_arrays_and_comments_with_external_data_directory()
    {
        var site = NextcloudConfig.Parse(Root, """
            <?php
            // 'dbhost' => 'wrong-host',
            $CONFIG = [
                "dbtype" => 'pgsql',
                "dbname" => 'nextcloud',
                /* 'datadirectory' => '/etc', */
                "dbhost" => 'SQL.Example.org',
                'dbport' => "5433",
                'installed' => TRUE,
                'datadirectory' => '/mnt/storage/Данные/',
                'maintenance' => false,
                # 'maintenance' => true,
                'dbpassword' => 'secret with <?php, //, #, ?> and \\',
                'unused' => [NULL, -1, "ignore \"escaped\" \$dollar", []],
            ] ?>
            """);
        Assert.Equal(new AppDatabase("postgresql", "sql.example.org", 5433, "nextcloud"), site.Database);
        Assert.Contains(new AppPath("data", "/mnt/storage/Данные"), site.Paths);
        Assert.Equal(["nc_review", "nc_live", "nc_database_unknown"], site.Issues);
    }

    [Fact]
    public void An_external_backend_is_never_covered_by_the_local_data_directory()
    {
        var site = Read(Database + ", " + Data + """
            , 'apps_paths' => [['path' => '/untrusted/apps', 'writable' => true]],
              'objectstore_multibucket' => ['class' => 'example', 'arguments' => ['key' => 'secret']],
              'encryption.key_storage_root' => '/untrusted/keys',
              'destination' => '/untrusted/target'
            """);
        Assert.Contains("nc_objectstore", site.Issues);
        Assert.Contains("nc_apps_paths", site.Issues);
        Assert.Contains("nc_complex_storage", site.Issues);
        Assert.Contains("nc_live", site.Issues);
        Assert.Equal([new AppPath("config", Root + "/config"), new("data", "/mnt/storage/Данные"),
            new("themes", Root + "/themes")], site.Paths);
        Assert.NotNull(site.Database);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("'true'")]
    [InlineData("1")]
    [InlineData("null")]
    public void Only_a_literal_installed_flag_confirms_the_installation(string value)
    {
        var site = NextcloudConfig.Parse(Root, "<?php $CONFIG = ['installed' => " + value + ", " + Database + ", " + Data + "];");
        Assert.Equal(["nc_not_installed"], site.Issues);
        Assert.Null(site.Database);
        Assert.Equal([new AppPath("config", Root + "/config")], site.Paths);
    }

    [Fact]
    public void Never_infers_a_default_data_directory_or_a_database_transport()
    {
        var site = Read("'dbtype'=>'mysql', 'dbhost'=>'localhost', 'dbname'=>'main', 'objectstore'=>[]");
        Assert.Equal(new AppDatabase("mysql", "localhost", null, "main"), site.Database);
        Assert.Contains("nc_objectstore", site.Issues);
        Assert.Contains("nc_data_unknown", site.Issues);
        Assert.DoesNotContain(site.Paths, path => path.Role == "data");
        var explicitPort = Read("'dbtype'=>'pgsql', 'dbhost'=>'[2001:DB8::7]', 'dbname'=>'main', 'dbport'=>5432");
        Assert.Equal(new AppDatabase("postgresql", "2001:db8::7", 5432, "main"), explicitPort.Database);
    }

    [Theory]
    [InlineData("'dbtype'=>'sqlite3', 'dbname'=>'main', 'dbhost'=>'db:3306'")]
    [InlineData("'dbtype'=>'mysql', 'dbhost'=>'db:3306'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'--help', 'dbhost'=>'db:3306'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'127.1:3306'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'user:secret@db:3306'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'localhost:/private/mysql.sock'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'db', 'dbport'=>0")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'db', 'dbport'=>'65536'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'db', 'dbport'=>'1e3'")]
    [InlineData("'dbtype'=>'mysql', 'dbname'=>'main', 'dbhost'=>'db', 'dbport'=>false")]
    [InlineData(Database + ", 'dbport' => 14306")]
    [InlineData(Database + ", 'dbport' => 14307")]
    [InlineData(Database + ", 'dbreplica' => [['host'=>'other']]")]
    [InlineData(Database + ", 'dbdriveroptions' => []")]
    public void Ambiguous_or_unsupported_connections_do_not_bind(string fields)
    {
        var site = Read(Data + ", " + fields);
        Assert.Null(site.Database);
        Assert.Contains("nc_database_unknown", site.Issues);
        Assert.Contains(new AppPath("data", "/mnt/storage/Данные"), site.Paths);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/")]
    [InlineData("/var//data")]
    [InlineData("/var/data/../etc")]
    [InlineData("https://example.invalid")]
    [InlineData("/data/%variable%")]
    [InlineData("/tmp/\ncontrol")]
    public void Unsafe_directories_are_not_substituted(string path)
    {
        var site = Read(Database + ", 'datadirectory' => '" + path + "'");
        Assert.Contains("nc_data_unknown", site.Issues);
        Assert.DoesNotContain(site.Paths, item => item.Role == "data");
        Assert.NotNull(site.Database);
    }

    [Theory]
    [InlineData("'unused' => getenv('PATH')")]
    [InlineData("'unused' => [__DIR__ . '/private']")]
    [InlineData("'unused' => \"path-$name\"")]
    [InlineData("'unused' => \"\\x41\"")]
    [InlineData("'unused' => <<<TEXT\nno\nTEXT\n")]
    [InlineData("'unused'=>[0=>true, '0'=>false]")]
    [InlineData("'unused'=>['tag'=>true,'tag'=>false]")]
    [InlineData("'unused'=>[123, 0=>'duplicate']")]
    [InlineData("'dbHost' => 'decoy'")]
    [InlineData("'datadirectory' => '/etc'")]
    [InlineData("'dbport' => 0123")]
    [InlineData("'installed' => false")]
    [InlineData("'broken' => '")]
    [InlineData("'broken' => true /*")]
    [InlineData("'x' => 1 // ?>\n")]
    [InlineData("'x' => 1 #[decoy]\n")]
    public void Dynamic_or_ambiguous_values_anywhere_invalidate_the_entire_file(string fields)
    {
        Unsupported(Read(Database + ", " + Data + ", " + fields));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("$CONFIG = [];")]
    [InlineData("<?php include 'extra.php'; $CONFIG = [];")]
    [InlineData("<?php $CONFIG = []; $CONFIG['dbhost'] = 'another';")]
    [InlineData("<?php $CONFIG = []; ?> <?php $CONFIG = [];")]
    [InlineData("/* <?php include 'extra.php'; ?> */ <?php $CONFIG = [];")]
    [InlineData("<?php $CONFIG = []; # ?> data")]
    [InlineData("<?php $CONFIG = []; /*")]
    [InlineData("<?php $CONFIG = []")]
    [InlineData("<?php if (true) $CONFIG = [];")]
    [InlineData("<?php $config = [];")]
    public void Never_parses_part_of_a_document(string? input) => Unsupported(NextcloudConfig.Parse(Root, input));

    [Fact]
    public void Bytes_depth_and_work_are_bounded_for_unrelated_fields()
    {
        Unsupported(Read("'x' => '" + new string('Я', 128 * 1024) + "'"));
        Unsupported(Read("'x' => '" + '\uD800' + "'"));
        Unsupported(Read("'x' => '" + '\0' + "'"));
        Unsupported(Read("'x' => " + new string('[', 8) + new string(']', 8)));
        Unsupported(Read("'x' => [" + string.Concat(Enumerable.Repeat("0,", 4096)) + "]"));
    }

    // Shape emitted by occ maintenance:install and maintenance:mode.
    private const string Installed = """
        <?php
        $CONFIG = array (
          'passwordsalt' => 'salt',
          'secret' => 'not-in-report',
          'trusted_domains' => array (0 => 'localhost', 1 => '127.0.0.1:18080'),
          'datadirectory' => '/var/www/cloud/data',
          'dbtype' => 'mysql',
          'version' => '32.0.5.0',
          'overwrite.cli.url' => 'http://localhost',
          'dbname' => 'cloud',
          'dbhost' => '127.0.0.1:14306',
          'dbtableprefix' => 'oc_',
          'mysql.utf8mb4' => true,
          'dbuser' => 'user',
          'dbpassword' => 'not-in-report',
          'installed' => true,
          'instanceid' => 'ocabcdefghij',
          'maintenance' => true,
        );
        """;
    private const string Release = """
        <?php
        $OC_Version = array(32,0,5,0);
        $OC_VersionString = '32.0.5';
        $OC_Edition = '';
        $OC_Channel = 'stable';
        $OC_VersionCanBeUpgradedFrom = array (
          'nextcloud' => array ('31.0' => true, '32.0' => true),
          'owncloud' => array ('10.15' => true),
        );
        $OC_Build = 'synthetic';
        $vendor = 'nextcloud';
        """;

    private static ApplicationPlanException Refused(string? config, string? version = Release, string reason = "unavailable")
    {
        var failure = Assert.Throws<ApplicationPlanException>(() => NextcloudConfig.ForBackup(Root, config, version));
        Assert.Equal(reason, failure.Reason);
        Assert.DoesNotContain("not-in-report", failure.Message, StringComparison.Ordinal);
        return failure;
    }

    [Fact]
    public void Executable_profile_requires_the_instance_directory_and_matching_release()
    {
        var site = NextcloudConfig.ForBackup(Root + "/", Installed, Release);
        Assert.Equal(Root, site.Root);
        Assert.Empty(site.Issues);
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 14306, "cloud"), site.Database);
        Assert.Equal([new AppPath("config", Root + "/config"), new("data", Root + "/data"),
            new("appdata", Root + "/data/appdata_ocabcdefghij"), new("themes", Root + "/themes"),
            new("apps", Root + "/apps"), new("version", Root + "/version.php")], site.Paths);

        var review = NextcloudConfig.Parse(Root, Installed);
        Assert.Equal(["nc_review"], review.Issues);
        Assert.DoesNotContain(review.Paths, item => item.Role is "appdata" or "version");
    }

    [Fact]
    public void Nextcloud_32_0_15_requires_the_matching_installed_revision()
    {
        string version = Release.Replace("32,0,5,0", "32,0,15,1", StringComparison.Ordinal)
            .Replace("32.0.5", "32.0.15", StringComparison.Ordinal);
        string config = Installed.Replace("32.0.5.0", "32.0.15.1", StringComparison.Ordinal);
        Assert.Empty(NextcloudConfig.ForBackup(Root, config, version).Issues);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(Installed, version).Detail);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(config, Release).Detail);
        Assert.Equal(LinuxStrings.AppNcVersion,
            Refused(config.Replace("32.0.15.1", "32.0.15.0", StringComparison.Ordinal), version).Detail);
    }

    [Fact]
    public void Each_verified_release_requires_its_own_stock_apps()
    {
        const string occ = "5D894E9078C58C5A74A1C8EEE9DB942A45DE07EFB6F50378E641FD9BFF64D95E";
        const string first = "353D95F3446641B1DF3141940720D8AA670DE3B168A26632E1DE46564FC45B16";
        const string second = "98F44748ABE72413DF8AAC79D5CF807586BD94F2C73E784BC5F02DD696E61E39";
        Assert.Equal(new NextcloudBuild("32.0.5", "998A138E38C2CFB2DE8420BE69662688F484A4CC6474BB53C80AC9D4D33F484C"),
            NextcloudLayout.BuildFor(first, occ));
        Assert.Equal(new NextcloudBuild("32.0.15", "853C75346DBAEF5C315562E1E7D4E6BDCF5CCEF6F4725D17D1604AF20B23458B"),
            NextcloudLayout.BuildFor(second, occ));
        Assert.Throws<ApplicationPlanException>(() => NextcloudLayout.BuildFor(new string('F', 64), occ));
        foreach (string release in new[] { first, second })
        {
            Assert.Throws<ApplicationPlanException>(() => NextcloudLayout.BuildFor(release, null));
            Assert.Throws<ApplicationPlanException>(() => NextcloudLayout.BuildFor(release, new string('F', 64)));
        }
    }

    [Fact]
    public void Executable_profile_supports_a_sibling_data_directory_and_local_postgresql()
    {
        string config = Installed.Replace("'mysql'", "'pgsql'", StringComparison.Ordinal)
            .Replace("127.0.0.1:14306", "[::1]:5432", StringComparison.Ordinal)
            .Replace(Root + "/data", Root + "-data/", StringComparison.Ordinal)
            .Replace("'mysql.utf8mb4' => true", "'dbport' => ''", StringComparison.Ordinal);
        var site = NextcloudConfig.ForBackup(Root, config, Release);
        Assert.Empty(site.Issues);
        Assert.Equal(new AppDatabase("postgresql", "::1", 5432, "cloud"), site.Database);
        Assert.Contains(new AppPath("data", Root + "-data"), site.Paths);
        Assert.Contains(new AppPath("appdata", Root + "-data/appdata_ocabcdefghij"), site.Paths);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("'true'")]
    [InlineData("1")]
    [InlineData("null")]
    public void A_live_or_uncertain_instance_cannot_be_backed_up(string value)
    {
        string config = Installed.Replace("'maintenance' => true", "'maintenance' => " + value, StringComparison.Ordinal);
        Assert.Equal(LinuxStrings.AppNcLive, Refused(config).Detail);
    }

    [Theory]
    [InlineData("'installed' => true", "'installed' => 1")]
    [InlineData("'secret' => 'not-in-report'", "'secret' => true")]
    [InlineData("'passwordsalt' => 'salt',", "")]
    [InlineData("ocabcdefghij", "xxabcdefghij")]
    [InlineData("ocabcdefghij", "ocabcdefghi/")]
    [InlineData("ocabcdefghij", "ocabcde")]
    public void Backup_requires_complete_occ_installation_markers(string field, string replacement)
    {
        Assert.Equal(LinuxStrings.AppNcInstalled, Refused(Installed.Replace(field, replacement, StringComparison.Ordinal)).Detail);
    }

    [Theory]
    [InlineData("32,0,5,0", "32,0,5,1")]
    [InlineData("32,0,5,0", "32,0,5,0,1")]
    [InlineData("32.0.5", "32.0.6")]
    [InlineData("'stable'", "'beta'")]
    [InlineData("'synthetic'", "getenv('BUILD')")]
    [InlineData("'31.0' => true", "'31.0' => true, '31.0' => false")]
    [InlineData("$vendor = 'nextcloud';", "$vendor = 'other';")]
    [InlineData("$vendor = 'nextcloud';", "")]
    [InlineData("<?php", "<?php include('other.php');")]
    public void Require_complete_static_stable_release_manifest(string field, string replacement)
    {
        var version = Release.Replace(field, replacement, StringComparison.Ordinal);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(Installed, version).Detail);
    }

    [Fact]
    public void Only_version_32_is_qualified_even_if_both_files_agree()
    {
        var other = Installed.Replace("32.0.5.0", "33.0.5.0", StringComparison.Ordinal);
        var version = Release.Replace("32", "33", StringComparison.Ordinal);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(other, version).Detail);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(Installed, null).Detail);
        Assert.Equal(LinuxStrings.AppNcVersion, Refused(Installed, Release + "\n$vendor = 'nextcloud';").Detail);
        Assert.Equal(LinuxStrings.AppNcConfig, Refused(null).Detail);
        Assert.Equal(LinuxStrings.AppNcConfig, Refused(Installed + "\n$CONFIG['maintenance'] = false;").Detail);
    }

    [Theory]
    [InlineData(Root)]
    [InlineData("/var/www/")]
    [InlineData(Root + "/apps")]
    [InlineData(Root + "/config/subdir")]
    [InlineData(Root + "/themes")]
    [InlineData(Root + "/custom_apps")]
    [InlineData(Root + "/data/users")]
    [InlineData("/mnt/../etc")]
    [InlineData("relative")]
    public void Executable_profile_rejects_ambiguous_or_overlapping_data(string data)
    {
        Assert.Equal(LinuxStrings.AppNcData, Refused(Installed.Replace(Root + "/data", data, StringComparison.Ordinal)).Detail);
    }

    [Theory]
    [InlineData("'apps_paths' => []")]
    [InlineData("'objectstore' => []")]
    [InlineData("'objectstore_multibucket' => []")]
    [InlineData("'files_external_allow_create_new_local' => true")]
    [InlineData("'external_storage' => []")]
    [InlineData("'encryption.key_storage_root' => '/secrets'")]
    [InlineData("'redis.cluster' => []")]
    [InlineData("'not-in-report' => 'not-in-report'")]
    [InlineData("'destination' => '/untrusted'")]
    [InlineData("'destination' => getenv('TARGET')")]
    public void Unknown_or_storage_overrides_cannot_extend_the_executable_profile(string setting)
    {
        string config = Installed.Replace("'mysql.utf8mb4' => true", setting, StringComparison.Ordinal);
        Refused(config);
    }

    [Theory]
    [InlineData("127.0.0.1:14306", "localhost:14306")]
    [InlineData("127.0.0.1:14306", "127.0.0.1")]
    [InlineData("127.0.0.1:14306", "127.0.0.1:014306")]
    [InlineData("127.0.0.1:14306", "db.example.org:14306")]
    [InlineData("127.0.0.1:14306", "localhost:/private/mysql.sock")]
    [InlineData("'mysql'", "'sqlite3'")]
    [InlineData("'cloud'", "'public.cloud'")]
    [InlineData("'oc_'", "'custom_'")]
    [InlineData("'dbuser' => 'user'", "'dbuser' => ''")]
    [InlineData("'dbpassword' => 'not-in-report',", "")]
    [InlineData("'mysql.utf8mb4' => true", "'dbport' => '14306'")]
    [InlineData("'mysql.utf8mb4' => true", "'dbschema' => 'public'")]
    [InlineData("'mysql.utf8mb4' => true", "'dbreplica' => []")]
    [InlineData("'mysql.utf8mb4' => true", "'dbdriveroptions' => []")]
    [InlineData("'mysql.utf8mb4' => true", "'dbsharding' => []")]
    [InlineData("'mysql.utf8mb4' => true", "'pgsql_ssl' => []")]
    public void Backup_rejects_unconfirmed_database_bindings(string field, string replacement)
    {
        var config = Installed.Replace(field, replacement, StringComparison.Ordinal);
        Assert.Equal(LinuxStrings.AppNcEndpoint, Refused(config, reason: "database").Detail);
    }

    [Fact]
    public void A_separate_dbport_is_inventory_evidence_but_not_an_executable_endpoint()
    {
        var config = Installed.Replace("'mysql'", "'pgsql'", StringComparison.Ordinal)
            .Replace("127.0.0.1:14306", "127.0.0.1", StringComparison.Ordinal)
            .Replace("'mysql.utf8mb4' => true", "'dbport' => '5433'", StringComparison.Ordinal);
        var review = NextcloudConfig.Parse(Root, config);
        Assert.Equal(new AppDatabase("postgresql", "127.0.0.1", 5433, "cloud"), review.Database);
        Assert.Contains("nc_database_unknown", review.Issues);
        Assert.Equal(LinuxStrings.AppNcEndpoint, Refused(config, reason: "database").Detail);
    }

    private static void Unsupported(AppDefinition site)
    {
        Assert.Equal([new AppPath("config", Root + "/config")], site.Paths);
        Assert.Null(site.Database);
        Assert.Equal(["nc_config_unsupported"], site.Issues);
    }
}
