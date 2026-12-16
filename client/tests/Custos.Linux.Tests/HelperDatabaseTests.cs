extern alias SshHelper;

using Custos.Core.Remote;
using Databases = SshHelper::Custos.Helper.SnapshotDatabases;
using Inventory = SshHelper::Custos.Core.Databases.SocketInventory;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Scope = SshHelper::Custos.Core.Remote.SnapshotScope;
using Status = SshHelper::Custos.Core.Remote.SnapshotStatus;

namespace Custos.Linux.Tests;

public sealed class HelperDatabaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Policy Example => new("/srv", "/srv/data", "ext4", "test-origin", 16, 45);
    private static Scope Postgres => new(["/srv/data"], [], "postgresql", 5432, ["Учёт 1С", "Склад"]);

    [Fact]
    public void File_only_policies_need_no_database_tools_or_privileges()
    {
        Databases.Verify(Example, Token);
        var scope = new Scope(["/srv/data"], ["/srv/data/tmp"], "", 0, []);
        Assert.Empty(Databases.Resolve(scope, Token));
        Databases.Verify(Example with { Scope = scope, DatabaseIds = [] }, Token);
    }

    [Theory]
    [InlineData("-f")]
    [InlineData("postgres")]
    [InlineData("db --schema=all")]
    [InlineData("host=localhost")]
    [InlineData("postgresql://server/other")]
    [InlineData("Учёт\nСклад")]
    public void Invalid_names_are_rejected_before_probe(string database)
    {
        var scope = Postgres with { Databases = [database] };
        Assert.Throws<InvalidDataException>(() => Databases.Resolve(scope, Token));
    }

    [Fact]
    public async Task Foreign_ids_bad_pins_and_unextended_keys_send_nothing()
    {
        string id = new('a', 64);
        var policy = Example with { Scope = Postgres, DatabaseIds = [id, new string('b', 64)] };
        foreach (var (grant, pin, value) in new[]
        {
            (policy, new byte[32], new string('c', 64)), (policy, new byte[31], id), (Example, new byte[32], id),
        })
        {
            var error = await Assert.ThrowsAsync<IOException>(() => Databases.ExportAsync(grant, pin, value,
                (_, _) => Assert.Fail("Data sent for an invalid grant"), Token));
            Assert.Equal(Status.Refused, error.Data[typeof(Status)]);
        }
    }

    [Fact]
    public void Ordered_database_ids_are_stable_across_unrelated_changes_and_bind_the_cluster_oid_name_and_socket()
    {
        var scope = Postgres;
        const string socket = "/run/postgresql/.s.PGSQL.5432";
        var inventory = new Inventory("15.18", ["Склад", "Учёт 1С"], null, true, "1234",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Склад"] = "19000", ["Учёт 1С"] = "19001" });
        string[] ids = Databases.Identities(scope, inventory, socket, 102, "1234");
        Assert.All(ids, id => Assert.True(SnapshotWire.ValidId(id)));
        Assert.NotEqual(ids[0], ids[1]);
        var extra = inventory with { Databases = ["Сосед", .. inventory.Databases] };
        Assert.Equal(ids, Databases.Identities(scope, extra, socket, 102, "1234"));
        var reverse = scope with { Databases = ["Склад", "Учёт 1С"] };
        Assert.Equal(ids.Reverse(), Databases.Identities(reverse, inventory, socket, 102, "1234"));
        Assert.NotEqual(ids[0], Databases.Identities(scope, inventory, socket, 102, "5678")[0]);
        Assert.NotEqual(ids[0], Databases.Identities(scope, inventory, socket, 103, "1234")[0]);
        Assert.NotEqual(ids[0], Databases.Identities(scope, inventory, "/var" + socket, 102, "1234")[0]);
        Assert.NotEqual(ids[0], Databases.Identities(scope with { Port = 5433 }, inventory, socket, 102, "1234")[0]);
        var replaced = inventory with { Identities = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Склад"] = "19000", ["Учёт 1С"] = "19002",
        } };
        string[] changed = Databases.Identities(scope, replaced, socket, 102, "1234");
        Assert.NotEqual(ids[0], changed[0]);
        Assert.Equal(ids[1], changed[1]);
        Assert.Throws<IOException>(() => Databases.Identities(scope, inventory with { Databases = ["Склад"] }, socket, 102, "1234"));
    }

    [Fact]
    public void MySql_family_cannot_silently_change_flavour_or_substitute_the_case_of_a_database_name()
    {
        var scope = new Scope(["/srv/data"], [], "mysql", 3306, ["Catalog"]);
        var inventory = new Inventory("8.0.36", ["Catalog"], "/var/lib/mysql/", false, "1234",
            new Dictionary<string, string>(StringComparer.Ordinal));
        const string socket = "/run/mysqld/mysqld.sock";
        Assert.Single(Databases.Identities(scope, inventory, socket, 102, "1234"));
        foreach (var other in new[]
        {
            inventory with { Databases = ["catalog"] }, inventory with { Databases = ["Catalog", "CATALOG"] },
            inventory with { Version = "10.11.19-MariaDB" },
        })
        {
            Assert.Throws<IOException>(() => Databases.Identities(scope, other, socket, 102, "1234"));
        }
    }
}
