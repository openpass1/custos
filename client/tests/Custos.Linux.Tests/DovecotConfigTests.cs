using System.Text.Json;
using Custos.Linux.Analysis;

namespace Custos.Linux.Tests;

public sealed class DovecotConfigTests
{
    private const string Root = "/etc/dovecot";
    private const string Primary = Root + "/dovecot.conf";
    private const string Sql = Root + "/dovecot-sql.conf.ext";
    private const string Passdb = """
        passdb {
          driver = sql
          args = /etc/dovecot/dovecot-sql.conf.ext
        }
        """;

    [Fact]
    public void Reads_only_configured_Maildir_roots_and_the_referenced_SQL_file()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Primary] = "!include conf.d/*.conf\n!include_try local.conf\n",
            [Root + "/conf.d/10-auth.conf"] = "!include auth-sql.conf.ext",
            [Root + "/conf.d/auth-sql.conf.ext"] = Passdb + "\n" + """
                userdb {
                    args = /etc/dovecot/dovecot-sql.conf.ext
                    driver = sql
                }
                """,
            [Root + "/conf.d/10-mail.conf"] = """
                mail_location = maildir:/var/vmail/%d/%n # /etc/ignored
                namespace inbox {
                    inbox = yes
                    mailbox Archive {
                        special_use = \Archive
                    }
                }
                namespace archive {
                    location = maildir:/srv/archive/%d/%n
                }
                """,
            [Sql] = """
                driver = mysql
                connect = host=127.0.0.1 port=3312 \
                  user=private-login password='private key # host=misleading dbname=shop' dbname=mail
                """,
        };
        var requested = new List<string>();
        var app = DovecotConfig.Parse(Root, path =>
        {
            requested.Add(path);
            return files.GetValueOrDefault(path);
        }, pattern =>
        {
            Assert.Equal(Root + "/conf.d/*.conf", pattern);
            return [Root + "/conf.d/10-auth.conf", Root + "/conf.d/10-mail.conf"];
        });

        Assert.Equal("dovecot", app.Kind);
        Assert.Equal([new AppPath("config", Root), new("mail", "/var/vmail"), new("archive", "/srv/archive")], app.Paths);
        Assert.Equal(new AppDatabase("mysql", "127.0.0.1", 3312, "mail"), app.Database);
        Assert.Equal(["mail_template"], app.Issues);
        Assert.Single(requested, p => p == Sql);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(app), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("~/Maildir")]
    [InlineData("%h/Maildir")]
    [InlineData("%{home}/Maildir")]
    public void Resolves_home_and_external_index_control_and_archive_roots(string expression)
    {
        var app = Parse($$"""
            mail_home = /vol/homes/%d/%n
            mail_location = maildir:{{expression}}:INDEX=/indexes/%u:CONTROL=/control/%u
            namespace old {
                prefix = Archive/
                location = maildir:/offline/%u:INDEX=MEMORY
            }
            """, "driver = pgsql\nconnect = host=/run/postgresql port=5433 dbname=mail");
        Assert.Contains(new AppPath("mail", "/vol/homes"), app.Paths);
        Assert.Contains(new AppPath("archive", "/offline"), app.Paths);
        Assert.Contains(new AppPath("control", "/control"), app.Paths);
        Assert.Contains(new AppPath("index", "/indexes"), app.Paths);
        Assert.Equal(new AppDatabase("postgresql", "localhost", 5433, "mail", "/run/postgresql"), app.Database);
        Assert.Equal(["mail_template"], app.Issues);
    }

    [Fact]
    public void Independent_home_and_literal_inbox_are_retained()
    {
        var app = Parse("""
            mail_home = /srv/users/%d/%n
            namespace inbox {
              location = "maildir:/srv/data"
            }
            """, "driver = mysql\nconnect = host=primary:3333 dbname=mail");
        Assert.Contains(new AppPath("home", "/srv/users"), app.Paths);
        Assert.Contains(new AppPath("mail", "/srv/data"), app.Paths);
        Assert.Equal(new AppDatabase("mysql", "primary", 3333, "mail"), app.Database);
    }

    [Theory]
    [InlineData("maildir:/")]
    [InlineData("maildir:/%d/%n")]
    [InlineData("maildir:~/Maildir")]
    [InlineData("maildir:/srv/../etc")]
    [InlineData("maildir:/srv/%{userdb:home}")]
    [InlineData("maildir:/srv/*")]
    [InlineData("maildir:/srv/%x/Maildir")]
    [InlineData("maildir:$ENV:mail")]
    [InlineData("mbox:/srv/mbox")]
    [InlineData("maildir:relative")]
    public void Never_substitutes_a_guessed_mail_root(string value)
    {
        var app = Parse("mail_location = " + value, "");
        Assert.Equal(new AppPath("config", Root), Assert.Single(app.Paths));
        Assert.Contains("mail_location", app.Issues);
        Assert.Contains("mail_sql", app.Issues);
    }

    [Fact]
    public void Multiple_instances_of_the_same_namespace_are_marked_for_review()
    {
        var app = Parse("""
            mail_location = maildir:/main/%Ld/%Ln
            namespace archive {
              location = maildir:/old/%{user}
            }
            namespace archive {
              location = maildir:/new/%u
            }
            """, "driver=mysql\nconnect=host=db dbname=mail");
        Assert.Contains(new AppPath("mail", "/main"), app.Paths);
        Assert.Contains(new AppPath("archive", "/old"), app.Paths);
        Assert.Contains(new AppPath("archive", "/new"), app.Paths);
        Assert.Contains("mail_overrides", app.Issues);
    }

    [Fact]
    public void Conditional_locations_and_queries_need_review()
    {
        var app = Parse("""
            mail_location = maildir:/srv/mail
            protocol imap {
                mail_location = maildir:/overrides/%n
            }
            """, """
            driver = mysql
            connect = host=localhost dbname=mail
            user_query = SELECT home, mail FROM users
            """);
        Assert.Contains(new AppPath("mail", "/srv/mail"), app.Paths);
        Assert.Contains("mail_overrides", app.Issues);
        Assert.DoesNotContain(app.Paths, p => p.Path == "/overrides");
    }

    [Theory]
    [InlineData("host=db1 host=db2 dbname=mail", "mail_sql_ambiguous")]
    [InlineData("host=db1 port=3306 dbname=mail unix_socket=/run/db", "mail_sql_ambiguous")]
    [InlineData("host=db1 port=1 port=2 dbname=mail", "mail_sql_ambiguous")]
    [InlineData("host=db1 port=65536 dbname=mail", "mail_sql")]
    [InlineData("host=db1 dbname=%u", "mail_sql")]
    [InlineData("host=db1 dbname=mail password='sensitive", "mail_sql")]
    [InlineData("dbname=mail password='sensitive host=db1'", "mail_sql")]
    [InlineData("host=db1 dbname=postgresql://user:sensitive@db2/mail", "mail_sql")]
    public void Malformed_or_ambiguous_connect_has_no_binding(string connect, string issue)
    {
        var app = Parse("mail_location = maildir:/mail", "driver=mysql\nconnect = " + connect);
        Assert.Null(app.Database);
        Assert.Contains(issue, app.Issues);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(app), StringComparison.Ordinal);
    }

    [Fact]
    public void Different_user_and_password_databases_are_not_conflated()
    {
        string? Read(string path) => path switch
        {
            Primary => Passdb + "\nuserdb {\n driver=sql\n args=alternate.ext\n}",
            Sql => "driver=mysql\nconnect=host=db port=3306 dbname=mail",
            Root + "/alternate.ext" => "driver=mysql\nconnect=host=db port=3307 dbname=mail",
            _ => null,
        };
        var app = DovecotConfig.Parse(Root, Read, _ => []);
        Assert.Null(app.Database);
        Assert.Contains("mail_sql_ambiguous", app.Issues);
    }

    [Fact]
    public void Cycles_parent_traversal_and_foreign_matches_are_refused_before_read()
    {
        var app = DovecotConfig.Parse(Root, path =>
        {
            Assert.Equal(Primary, path);
            return "!include dovecot.conf\n!include ../dovecot-other/secret\n!include conf.d/*.conf";
        }, _ => ["/etc/dovecot-other/secret", Root + "/../other"]);
        Assert.Contains("dovecot_config", app.Issues);
        Assert.Null(app.Database);
    }

    [Fact]
    public void A_parent_after_an_unknown_component_is_never_collapsed_to_a_different_local_file()
    {
        var app = DovecotConfig.Parse(Root, path =>
        {
            Assert.Equal(Primary, path);
            return """
                !include links/../conf.d/*.conf
                passdb {
                    driver = sql
                    args = /etc/dovecot/links/../dovecot-sql.conf.ext
                }
                """;
        }, _ => throw new InvalidOperationException());
        Assert.Contains("dovecot_config", app.Issues);
        Assert.Contains("mail_sql", app.Issues);
        Assert.Null(app.Database);
    }

    [Fact]
    public void Limits_cover_empty_globs_and_overlong_lines_and_propagate_cancellation()
    {
        int calls = 0;
        var app = DovecotConfig.Parse(Root, _ => string.Concat(Enumerable.Repeat("!include_try empty/*.conf\n", 200)), _ =>
        {
            calls++;
            return [];
        });
        Assert.InRange(calls, 1, 64);
        Assert.Contains("dovecot_limit", app.Issues);
        var large = Parse(new string('x', 17000), "");
        Assert.Contains("dovecot_limit", large.Issues);
        Assert.Throws<OperationCanceledException>(() => DovecotConfig.Parse(Root, _ => throw new OperationCanceledException(), _ => []));
        var invalid = DovecotConfig.Parse("/", _ => throw new InvalidOperationException(), _ => []);
        Assert.Empty(invalid.Paths);
    }

    private static AppDefinition Parse(string config, string sql) => DovecotConfig.Parse(Root,
        path => path switch { Primary => config + "\n" + Passdb, Sql => sql, _ => null }, _ => []);
}
