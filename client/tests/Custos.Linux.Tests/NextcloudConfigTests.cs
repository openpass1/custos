using Custos.Linux.Analysis;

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
        Assert.Equal(["nc_review", "nc_live"], site.Issues);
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

    private static void Unsupported(AppDefinition site)
    {
        Assert.Equal([new AppPath("config", Root + "/config")], site.Paths);
        Assert.Null(site.Database);
        Assert.Equal(["nc_config_unsupported"], site.Issues);
    }
}
