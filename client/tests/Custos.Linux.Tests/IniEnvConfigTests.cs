using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

public sealed class IniEnvConfigTests
{
    [Fact]
    public void Ini_preserves_sections_and_case_instead_of_searching_for_field_names()
    {
        var fields = IniConfig.Parse("""
            RUN_USER = git
            [server]
            ROOT_URL = http://127.0.0.1:18080/
            HOST = elsewhere
            ; HOST = ignored
            [database]
            DB_TYPE = mysql
            HOST = 127.0.0.1:14306
            NAME = "site_01"
            PASSWD = 'host=other'
            [repository]
            ROOT = /work/site/repos
            """);
        Assert.NotNull(fields);
        Assert.Equal("git", fields["RUN_USER"]);
        Assert.Equal("elsewhere", fields["server.HOST"]);
        Assert.Equal("127.0.0.1:14306", fields["database.HOST"]);
        Assert.Equal("site_01", fields["database.NAME"]);
        Assert.Equal("/work/site/repos", fields["repository.ROOT"]);
        Assert.False(fields.ContainsKey("database.host"));
        Assert.False(fields.ContainsKey("HOST"));
    }

    [Fact]
    public void Dotenv_accepts_simple_quotes_and_empty_fields_without_losing_base64_padding()
    {
        var fields = EnvConfig.Parse("# sample\r\nAPP_KEY=base64:a/b+=\r\nAPP_NAME='My Site'\r\n"
            + "DB_HOST = \"127.0.0.1\"\r\nDB_PORT=14306\r\nDB_PASSWORD=abc=def\r\nDB_SOCKET=\r\n");
        Assert.NotNull(fields);
        Assert.Equal("127.0.0.1", fields["DB_HOST"]);
        Assert.Equal("14306", fields["DB_PORT"]);
        Assert.Equal("base64:a/b+=", fields["APP_KEY"]);
        Assert.Equal("My Site", fields["APP_NAME"]);
        Assert.Empty(fields["DB_SOCKET"]);
        Assert.False(fields.ContainsKey("db_host"));
    }

    [Theory]
    [InlineData("[database]\nHOST=db\n[DATABASE]\nNAME=second")]
    [InlineData("[database]\nHOST=db\nHost=second")]
    [InlineData("[database]\nhost=db\nurl=mysql://other/site")]
    [InlineData("[database]\nDSN='other'")]
    [InlineData("[database]\nHOST_FILE=/run/host")]
    [InlineData("[database]\nHOST=%(other)s")]
    [InlineData("[database]\nHOST=$__file{/run/host}")]
    [InlineData("[database]\nHOST=\"db\" ; comment")]
    [InlineData("[database]\n_ = auto")]
    [InlineData("[database] junk\nHOST=db")]
    [InlineData("[database.extra]\nHOST=db")]
    [InlineData("[include]\npath=/tmp/other.ini")]
    [InlineData("[DEFAULT]\nHOST=db")]
    [InlineData("[database]\nHOST:db")]
    [InlineData("database.HOST=db")]
    public void Ini_rejects_overrides_duplicate_sections_and_unsupported_dialects(string text)
    {
        Assert.Null(IniConfig.Parse(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  # host=db")]
    [InlineData("KEY=db\nKEY=db")]
    [InlineData("KEY=db\nkey=other")]
    [InlineData("KEY=db\nDB_URL=mysql://other/site")]
    [InlineData("KEY=db\nDATABASE_URL='other'")]
    [InlineData("KEY=db\nDB_SOCKET=/run/db.sock")]
    [InlineData("KEY=db\nDB_HOST_FILE=/run/host")]
    [InlineData("KEY=db\ninclude=/tmp/config")]
    [InlineData("KEY=db\nsource other")]
    [InlineData("export KEY=db")]
    [InlineData("=broken")]
    [InlineData("KEY=db # other")]
    [InlineData("KEY=db;other")]
    [InlineData("KEY=\"db")]
    [InlineData("KEY='db'other")]
    [InlineData("KEY=\"db\nNAME=other\"")]
    [InlineData("KEY=db\\\nNAME=other")]
    [InlineData("KEY=db\rNAME=other")]
    [InlineData("KEY=db\u2028NAME=other")]
    [InlineData("KEY=db\0NAME=other")]
    [InlineData("KEY=\"${HOST}\"")]
    [InlineData("KEY=$(echo db)")]
    [InlineData("KEY=`echo db`")]
    public void Both_readers_reject_ambiguous_documents_even_after_valid_assignments(string? text)
    {
        Assert.Null(IniConfig.Parse(text));
        Assert.Null(EnvConfig.Parse(text));
    }

    [Fact]
    public void Both_readers_enforce_utf8_bytes_and_structural_limits()
    {
        string line = "#" + new string('Ж', 2048) + "\n";
        string longFile = "KEY=db\n" + string.Concat(Enumerable.Repeat(line, 64));
        string manyKeys = string.Join('\n', Enumerable.Range(0, 513).Select(i => $"KEY{i}=x"));
        foreach (var text in new[] { longFile, manyKeys, "KEY=\uD800", "KEY=" + new string('x', 4096) })
        {
            Assert.Null(IniConfig.Parse(text));
            Assert.Null(EnvConfig.Parse(text));
        }
        Assert.Null(IniConfig.Parse("KEY=db\n" + string.Join('\n', Enumerable.Range(0, 129).Select(i => $"[s{i}]"))));
        Assert.Null(EnvConfig.Parse("[section]\nKEY=value"));
        Assert.Null(EnvConfig.Parse("KEY=x OTHER=y"));
    }
}
