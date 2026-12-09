using System.Text;
using System.Text.Json;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioDatabasePathsTests
{
    [Fact]
    public void MariaDB_keeps_configured_InnoDB_directories_and_an_external_system_tablespace()
    {
        string data = TestPlace.NewFolder("carbonio-maria-data");
        string system = TestPlace.NewFolder("carbonio-maria-system");
        string log = TestPlace.NewFolder("carbonio-maria-redo");
        string external = FileIn(TestPlace.NewFolder("carbonio-maria-external"), "ibdata2");
        string undo = FolderIn(data, "undo data");
        string tablespace = FileIn(system, "ibdata1");
        string settings = $"datadir\t{data}/\ninnodb_data_home_dir\t{system}/\ninnodb_log_group_home_dir\t{log}\n"
            + $"innodb_undo_directory\tundo data\ninnodb_data_file_path\tibdata1:12M;{external}:12M:autoextend\naria_log_dir_path\t\n";

        Assert.Equal(new[] { data, system, log, undo, tablespace, external }.Order(StringComparer.Ordinal),
            CarbonioDatabasePaths.ReadMariaDbPaths(settings));
    }

    [Theory]
    [InlineData("datadir\tvar/lib/mysql\n")]
    [InlineData("datadir\t/\n")]
    [InlineData("innodb_data_home_dir\t/\n")]
    public void MariaDB_requires_a_resolved_data_directory(string output)
    {
        Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadMariaDbPaths(output));
    }

    [Fact]
    public void MariaDB_refuses_InnoDB_file_per_table_data_outside_the_schema()
    {
        string data = TestPlace.NewFolder("carbonio-maria-isl");
        string schema = FolderIn(data, "mailbox");
        FileIn(schema, "messages.isl");

        var error = Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadMariaDbPaths($"datadir\t{data}\n"));
        Assert.Contains("external InnoDB table", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MariaDB_refuses_an_external_schema_or_table_symlink(bool schema)
    {
        string data = TestPlace.NewFolder("carbonio-maria-links");
        string external = TestPlace.NewFolder("carbonio-maria-external");
        if (schema)
        {
            Directory.CreateSymbolicLink(Path.Combine(data, "mailbox"), external);
        }
        else
        {
            string mailbox = FolderIn(data, "mailbox");
            File.CreateSymbolicLink(Path.Combine(mailbox, "messages.MYD"), FileIn(external, "messages.MYD"));
        }

        var error = Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadMariaDbPaths($"datadir\t{data}\n"));
        Assert.Contains("has a missing or external target", error.Message);
    }

    [Theory]
    [InlineData("log_bin_basename")]
    [InlineData("relay_log_index")]
    public void MariaDB_requires_binary_and_relay_logs_inside_its_data_directory(string key)
    {
        string data = TestPlace.NewFolder("carbonio-maria-log-data");
        string external = TestPlace.NewFolder("carbonio-maria-external-log");
        string log = FolderIn(data, "logs");
        Assert.Equal(new[] { data }, CarbonioDatabasePaths.ReadMariaDbPaths($"datadir\t{data}\n{key}\t{log}/mariadb\n"));

        var error = Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadMariaDbPaths($"datadir\t{data}\n{key}\t{external}/mariadb\n"));
        Assert.Contains("is outside its data directory", error.Message);
    }

    [Fact]
    public void LDAP_follows_plain_folded_and_base64_directories_in_LDIF()
    {
        string config = TestPlace.NewFolder("carbonio-ldap-config");
        string definitions = FolderIn(config, "cn=config");
        string plain = TestPlace.NewFolder("carbonio-ldap-plain");
        string base64 = FolderIn(TestPlace.NewFolder("carbonio-ldap-encoded"), "Личные данные");
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(base64));
        File.WriteAllText(Path.Combine(definitions, "olcDatabase={1}mdb.ldif"), $"dn: dc=first\nolcDbDirectory: {plain[..10]}\n {plain[10..]}\n");
        File.WriteAllText(Path.Combine(definitions, "olcDatabase={2}mdb.ldif"), $"dn: dc=second\nolcDbDirectory:: {encoded[..12]}\n {encoded[12..]}\n");

        Assert.Equal(new[] { config, definitions, plain, base64 }.Order(StringComparer.Ordinal), CarbonioDatabasePaths.ReadLdapPaths(config));
    }

    [Theory]
    [InlineData("dn: dc=remote\nolcDbDirectory:< file:///unknown\n")]
    [InlineData("dn: dc=remote\nolcDbDirectory:: malformed!\n")]
    [InlineData("dn: dc=remote\nolcDbDirectory: ./relative\n")]
    [InlineData("dn: dc=remote\nolcDbDirectory: /missing-carbonio-ldap-data\n")]
    [InlineData("dn: dc=remote\n")]
    public void LDAP_refuses_unconfirmed_database_locations(string ldif)
    {
        string config = TestPlace.NewFolder("carbonio-ldap-refusal");
        string definitions = FolderIn(config, "cn=config");
        File.WriteAllText(Path.Combine(definitions, "olcDatabase={1}mdb.ldif"), ldif);

        Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadLdapPaths(config));
    }

    [Fact]
    public void PostgreSQL_finds_a_cluster_on_a_custom_port_and_ignores_its_workers()
    {
        string proc = TestPlace.NewFolder("carbonio-proc");
        string rhel = TestPlace.NewFolder("carbonio-postgres-rhel");
        string socket = TestPlace.NewFolder("carbonio-postgres-socket");
        File.WriteAllText(Path.Combine(rhel, "postmaster.pid"), $"200\n{rhel}\n1000000001\n5544\n{socket}\nlocalhost\n1 3\nready   \n");
        FakeProcess(proc, "200", "1", "postmaster", rhel);
        FakeProcess(proc, "201", "200", "postgres", rhel);
        FakeProcess(proc, "300", "1", "ssh", rhel);

        var cluster = CarbonioDatabasePaths.FindPostgresCluster(proc);
        Assert.Equal((rhel, 5544, socket, 122u), (cluster.Data, cluster.Port, cluster.Socket, cluster.Uid));
    }

    [Fact]
    public void PostgreSQL_refuses_an_ambiguous_cluster_selection()
    {
        string proc = TestPlace.NewFolder("carbonio-proc-multiple");
        string first = TestPlace.NewFolder("carbonio-postgres-first");
        string second = TestPlace.NewFolder("carbonio-postgres-second");
        File.WriteAllText(Path.Combine(first, "postmaster.pid"), $"100\n{first}\n1000000000\n5432\n/tmp\nlocalhost\n1 2\nready\n");
        File.WriteAllText(Path.Combine(second, "postmaster.pid"), $"200\n{second}\n1000000001\n5544\n/tmp\nlocalhost\n1 3\nready\n");
        FakeProcess(proc, "100", "1", "postgres", first);
        FakeProcess(proc, "200", "1", "postgres", second);

        Assert.Contains("Several local PostgreSQL clusters", Assert.Throws<IOException>(() => CarbonioDatabasePaths.FindPostgresCluster(proc)).Message);
    }

    [Fact]
    public void PostgreSQL_requires_a_ready_local_postmaster_with_a_socket()
    {
        string proc = TestPlace.NewFolder("carbonio-proc-no-postmaster");
        Assert.Throws<IOException>(() => CarbonioDatabasePaths.FindPostgresCluster(proc));
        string data = TestPlace.NewFolder("carbonio-postgres-unconfirmed");
        FakeProcess(proc, "100", "1", "postgres", data);
        File.WriteAllText(Path.Combine(data, "postmaster.pid"), $"100\n{data}\n1000000000\n5432\n\nlocalhost\n1 2\nready\n");
        Assert.Throws<IOException>(() => CarbonioDatabasePaths.FindPostgresCluster(proc));
    }

    [Fact]
    public void PostgreSQL_follows_WAL_and_tablespaces_and_keeps_external_configuration_files()
    {
        string data = TestPlace.NewFolder("carbonio-postgres-data");
        string wal = TestPlace.NewFolder("carbonio-postgres-external-wal");
        string tablespaces = FolderIn(data, "pg_tblspc");
        string external = TestPlace.NewFolder("carbonio-postgres-external-table");
        string config = TestPlace.NewFolder("carbonio-postgres-etc");
        string primary = FileIn(config, "postgresql.conf");
        string hba = FileIn(config, "pg_hba.conf");
        string confd = FolderIn(config, "conf.d");
        string include = FileIn(FolderIn(config, "extra"), "settings.conf");
        string walLink = Path.Combine(data, "pg_wal");
        string tablespaceLink = Path.Combine(tablespaces, "16399");
        Directory.CreateSymbolicLink(walLink, wal);
        Directory.CreateSymbolicLink(tablespaceLink, external);
        string configuration = JsonSerializer.Serialize(new { data, config = primary, files = new[] { primary, hba, include }, crl_directory = "" });

        Assert.Equal(new[] { data, walLink, tablespaces, tablespaceLink, primary, hba, confd, include }.Order(StringComparer.Ordinal),
            CarbonioDatabasePaths.ReadPostgresPaths(data, configuration));

        Directory.CreateSymbolicLink(Path.Combine(tablespaces, "16400"), Path.Combine(data, "missing-tablespace"));
        Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadPostgresPaths(data, configuration));
    }

    [Fact]
    public void PostgreSQL_includes_relative_TLS_files_and_external_certificate_links()
    {
        string data = TestPlace.NewFolder("carbonio-postgres-tls-data");
        FolderIn(data, "pg_wal");
        FolderIn(data, "pg_tblspc");
        string config = FileIn(data, "postgresql.conf");
        string key = FileIn(data, "server.key");
        string ssl = TestPlace.NewFolder("carbonio-postgres-ssl");
        string certTarget = FileIn(ssl, "live.crt");
        string cert = Path.Combine(ssl, "server.crt");
        File.CreateSymbolicLink(cert, certTarget);
        string crl = FolderIn(ssl, "revoked");
        string crlLink = Path.Combine(crl, "a8b3c560.r0");
        File.CreateSymbolicLink(crlLink, FileIn(ssl, "revoked.pem"));
        string configuration = JsonSerializer.Serialize(new { data, config, files = new[] { "server.key", cert }, crl_directory = crl });

        var paths = CarbonioDatabasePaths.ReadPostgresPaths(data, configuration);
        Assert.All(new[] { key, cert, crl, crlLink }, path => Assert.Contains(path, paths));
        File.Delete(certTarget);
        Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadPostgresPaths(data, configuration));
    }

    [Fact]
    public void PostgreSQL_refuses_configuration_from_a_different_cluster()
    {
        string data = TestPlace.NewFolder("carbonio-postgres-local-data");
        FolderIn(data, "pg_wal");
        FolderIn(data, "pg_tblspc");
        string other = TestPlace.NewFolder("carbonio-postgres-other-data");

        Assert.Throws<IOException>(() => CarbonioDatabasePaths.ReadPostgresPaths(data, JsonSerializer.Serialize(new { data = other, files = Array.Empty<string>() })));
    }

    private static string FolderIn(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    private static string FileIn(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, "");
        return path;
    }

    private static void FakeProcess(string proc, string pid, string parent, string name, string cwd)
    {
        string dir = FolderIn(proc, pid);
        File.WriteAllText(Path.Combine(dir, "comm"), name + "\n");
        File.WriteAllText(Path.Combine(dir, "status"), "Name:\t" + name + "\nPPid:\t" + parent + "\nUid:\t122\t122\t122\t122\n");
        Directory.CreateSymbolicLink(Path.Combine(dir, "cwd"), cwd);
    }
}
