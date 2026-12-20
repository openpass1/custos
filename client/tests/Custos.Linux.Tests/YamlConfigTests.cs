using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

public sealed class YamlConfigTests
{
    [Fact]
    public void Reads_the_exact_mapping_path_and_retains_scalar_types()
    {
        const string input = """
            # Separate web and database ports.
            port: 3000
            offline: true
            db:
              type: mariadb
              host: 127.0.0.1
              port: 14306
              db: "Тест_01"
              user: custoslab
              pass: 'Lab-Db-1-local'
              ssl: false
              options:
                # This is not db.host.
                host: '::1'

            dataPath: /tmp/wikijs
            extra:
              db: 'true'
              port: "14306"
            """;
        var result = YamlConfig.Parse(input.ReplaceLineEndings("\r\n"), out var typed);
        Assert.NotNull(result);
        Assert.Equal("mariadb", result["db.type"]);
        Assert.Equal("127.0.0.1", result["db.host"]);
        Assert.Equal("14306", result["db.port"]);
        Assert.Equal("Тест_01", result["db.db"]);
        Assert.Equal("::1", result["db.options.host"]);
        Assert.Equal("/tmp/wikijs", result["dataPath"]);
        Assert.Equal("true", result["extra.db"]);
        Assert.Equal("14306", result["extra.port"]);
        Assert.DoesNotContain("db", result.Keys);
        Assert.DoesNotContain("db.Host", result.Keys);
        Assert.Equal(["db.port", "db.ssl", "offline", "port"], typed.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  # comment only")]
    [InlineData("db:")]
    [InlineData("db:\n  # empty\nother: value")]
    [InlineData("db:\n   host: db")]
    [InlineData("db:\n    host: db")]
    [InlineData("  db: mysql")]
    [InlineData("db:\n\thost: db")]
    [InlineData("db: mysql\n  host: db")]
    [InlineData("db:\n  host: db\n  host: other")]
    [InlineData("db:\n  host: db\n  Host: other")]
    [InlineData("db:\n  host: db\nDB:\n  port: 3306")]
    [InlineData("db:\n  host: db\ndb: other")]
    [InlineData("db.host: db")]
    [InlineData("'db': mysql")]
    [InlineData("true: value")]
    [InlineData("db : mysql")]
    [InlineData("db:mysql")]
    [InlineData("# hidden\u2028db: mysql")]
    [InlineData("db: mysql\n# hidden\u0085db: other")]
    public void Rejects_ambiguous_documents_and_colliding_parents(string? text)
    {
        Assert.Null(YamlConfig.Parse(text));
    }

    [Theory]
    [InlineData("---\nmore: value")]
    [InlineData("...")]
    [InlineData("%YAML 1.2")]
    [InlineData("other: !include /etc/other")]
    [InlineData("other: !!str mysql")]
    [InlineData("other: &alias mysql")]
    [InlineData("other: *alias")]
    [InlineData("<<: *base")]
    [InlineData("other: {host: other}")]
    [InlineData("other: [a, b]")]
    [InlineData("other:\n  - item")]
    [InlineData("other: |\n  more: value")]
    [InlineData("other: >\n  more: value")]
    [InlineData("other: 'a\n    b'")]
    [InlineData("other: \"a\\nb\"")]
    [InlineData("other: 'a''b'")]
    [InlineData("other: plain # inline comment")]
    [InlineData("other: $(DB_HOST:local)")]
    [InlineData("other: '$(DB_HOST)'")]
    [InlineData("# $(COMMENT)")]
    [InlineData("other: \"${DB_HOST}\"")]
    [InlineData("other: '{{ env }}'")]
    [InlineData("other: %DB_HOST%")]
    [InlineData("other: '0x10' trailing")]
    [InlineData("other: null")]
    [InlineData("other: yes")]
    [InlineData("other: ON")]
    [InlineData("other: ~")]
    [InlineData("other: 0123")]
    [InlineData("other: 0x10")]
    [InlineData("other: 10e5")]
    [InlineData("other: 2026-01-03")]
    [InlineData("other: .Inf")]
    [InlineData("other: 123:45")]
    [InlineData("other: &")]
    public void Unsafe_or_ambiguous_syntax_invalidates_even_unmapped_fields(string suffix)
    {
        Assert.Null(YamlConfig.Parse("db:\n  port: 14306\n  type: mysql\n" + suffix, out var typed));
        Assert.Empty(typed);
    }

    [Fact]
    public void Bounds_depth_counts_lengths_and_utf8_including_comments()
    {
        const string levels = "a:\n  b:\n    c:\n      d:\n        e:\n          f:";
        Assert.Equal("ok", YamlConfig.Parse(levels + " ok")?["a.b.c.d.e.f"]);
        Assert.Null(YamlConfig.Parse(levels + "\n            g: deep"));
        string fields = string.Concat(Enumerable.Range(0, 1024).Select(i => $"k{i}: v\n"));
        Assert.Equal(1024, YamlConfig.Parse(fields)?.Count);
        Assert.Null(YamlConfig.Parse(fields + "last: v"));
        Assert.Null(YamlConfig.Parse(new string('a', 65) + ": v"));
        Assert.Null(YamlConfig.Parse("db: " + new string('a', 4093)));
        Assert.Null(YamlConfig.Parse("db: ok\n#" + '\ud800'));
        string comments = string.Concat(Enumerable.Repeat("#" + new string('Ж', 2048) + "\n", 64));
        Assert.Null(YamlConfig.Parse("db: ok\n" + comments));
    }
}
