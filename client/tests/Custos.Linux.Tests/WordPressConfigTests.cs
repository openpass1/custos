using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

public sealed class WordPressConfigTests
{
    private const string Root = "/var/www/shop";
    private const string Database = "<?php\ndefine('DB_NAME','shop'); define('DB_HOST','127.0.0.1:3307');\n";

    [Fact]
    public void Literal_configuration_ignores_decoys_and_keeps_uploads_relative_to_the_site()
    {
        var site = WordPressConfig.Parse(Root + "/", """
            <?php
            /* define( 'DB_NAME', 'ignore_me' ); */
            // define("DB_HOST", "db.example");
            # define('WP_CONTENT_DIR','/private');
            $decoy = "define('DB_NAME', 'another');";
            define('DB_PASSWORD', 'abc\'xyz; define("DB_HOST", "other");');
            define('DB_USER', 'ignore-me');
            define('AUTH_KEY', "fake string with \"quotes\"");
            define ( /* comment */ 'DB_NAME',
                     'shop' );
            DEFINE("DB_HOST", /* address */ "127.0.0.1:3307" );
            define('WP_CONTENT_DIR', '/srv/data/content/');
            define("UPLOADS", "media");
            $table_prefix = 'wp_';
            if ( ! defined( 'ABSPATH' ) ) {
                define( 'ABSPATH', __DIR__ . '/' );
            }
            require_once ABSPATH . 'wp-settings.php';
            """);

        Assert.Equal("wordpress", site.Kind);
        Assert.Equal(Root, site.Root);
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 3307, "shop"), site.Database);
        Assert.Equal([new AppPath("site", Root), new("config", Root + "/wp-config.php"),
            new("content", "/srv/data/content"), new("uploads", Root + "/media")], site.Paths);
        Assert.Empty(site.Issues);
    }

    [Fact]
    public void Conventional_content_and_uploads_are_location_hints()
    {
        var site = WordPressConfig.Parse(Root, "<?php define('DB_NAME','shop'); define('DB_HOST','localhost:/run/mysql/site.sock');");
        Assert.Equal(new AppDatabase("mysql", "localhost", null, "shop", "/run/mysql/site.sock"), site.Database);
        Assert.Contains(new AppPath("content", Root + "/wp-content"), site.Paths);
        Assert.Contains(new AppPath("uploads", Root + "/wp-content/uploads"), site.Paths);
        Assert.Equal(["wp_uploads_default"], site.Issues);
    }

    [Fact]
    public void Guard_and_trailing_php_tag_are_allowed()
    {
        var site = WordPressConfig.Parse(Root, Database + """
            if(!defined('ABSPATH')) define('ABSPATH', dirname(__FILE__).'/');
            define('UPLOADS', 'media');
            require_once( ABSPATH . 'wp-settings.php' ) ?>
            """);
        Assert.Empty(site.Issues);
        Assert.Contains(new AppPath("uploads", Root + "/media"), site.Paths);
    }

    [Theory]
    [InlineData("__DIR__ . '/'", "ABSPATH . 'custom'", Root + "/custom")]
    [InlineData("dirname(__FILE__) . DIRECTORY_SEPARATOR", "__DIR__ . '/custom'", Root + "/custom")]
    [InlineData("'/srv/www/'", "ABSPATH . 'папка сайта/'", "/srv/www/папка сайта")]
    public void Resolves_simple_literal_paths(string abspath, string content, string expected)
    {
        var site = WordPressConfig.Parse(Root, Database + $"define('ABSPATH', {abspath}); define('WP_CONTENT_DIR', {content});");
        Assert.Contains(new AppPath("content", expected), site.Paths);
        Assert.Contains(new AppPath("uploads", expected + "/uploads"), site.Paths);
        Assert.Equal(["wp_uploads_default"], site.Issues);
    }

    [Theory]
    [InlineData("define('DB_NAME', getenv('PRIVATE_NAME'));")]
    [InlineData("define('DB_NAME', \"shop_$suffix\");")]
    [InlineData("define('DB_NAME', DB_PASSWORD);")]
    [InlineData("if (true) { define('DB_NAME', 'foo'); }")]
    [InlineData("if ($prod) define('DB_NAME', 'foo'); else define('DB_NAME', 'test');")]
    [InlineData("define('DB_NAME','shop'); define('DB_NAME','shop');")]
    [InlineData("define('DB_NAME', $prod ? 'foo' : 'bar');")]
    [InlineData("define('DB_NAME', 'private!');")]
    [InlineData("$x = 'define(\\'DB_NAME\\', \\'foo\\');';")]
    public void Never_guesses_a_computed_or_ambiguous_database(string name)
    {
        var site = WordPressConfig.Parse(Root, "<?php define('DB_HOST','localhost');" + name);
        Assert.Null(site.Database);
        Assert.Contains("wp_database_unknown", site.Issues);
    }

    [Theory]
    [InlineData("define('UPLOADS', '../uploads');")]
    [InlineData("define('UPLOADS', '/srv/media');")]
    [InlineData("define('UPLOADS', 'https://other.invalid/private');")]
    [InlineData("define('UPLOADS', getenv('PRIVATE_FOLDER'));")]
    [InlineData("define('UPLOADS', 'a'); define('UPLOADS','b');")]
    [InlineData("define('MULTISITE', true);")]
    [InlineData("define('WP_CONTENT_DIR', DB_PASSWORD);")]
    [InlineData("define('WP_CONTENT_DIR', '/srv/../data');")]
    [InlineData("define('ABSPATH', $_SERVER['DOCUMENT_ROOT']);")]
    public void Unresolved_upload_locations_do_not_fall_back_to_the_default(string settings)
    {
        var site = WordPressConfig.Parse(Root, Database + settings);
        Assert.DoesNotContain(site.Paths, p => p.Role == "uploads");
        Assert.Contains("wp_uploads_unknown", site.Issues);
        Assert.DoesNotContain("wp_uploads_default", site.Issues);
        Assert.NotNull(site.Database);
    }

    [Theory]
    [InlineData("include getenv('CONF_FILE');")]
    [InlineData("if ($prod): $a=1; define('UPLOADS', 'private'); endif;")]
    [InlineData("require_once ABSPATH . 'wp-settings.php'; define('UPLOADS', 'private');")]
    [InlineData("const UPLOADS = 'private';")]
    [InlineData("define($setting, 'private');")]
    [InlineData("define('DB_PASSWORD', 'unclosed")]
    [InlineData("/* unterminated")]
    [InlineData("$x = <<<BLOCK\ndefine('DB_NAME', 'decoy');\nBLOCK;")]
    [InlineData("?> define('DB_HOST','outside');")]
    public void Unsupported_php_leaves_only_the_explicit_root_and_config(string expression)
    {
        var site = WordPressConfig.Parse(Root, Database + expression);
        Assert.Null(site.Database);
        Assert.Equal(["wp_config_unsupported"], site.Issues);
        Assert.Equal([new AppPath("site", Root), new("config", Root + "/wp-config.php")], site.Paths);
    }
}
