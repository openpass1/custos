using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class DatabasePreviewTests
{
    [Fact]
    public void The_server_controls_case_matching_and_the_plan_keeps_its_spelling_and_the_requested_order()
    {
        var server = new TaskDatabaseServer
        {
            Engine = DbEngines.MySql, AllDatabases = false, Include = ["REPORT", "shop", "Shop", "missing", "MISSING"],
        };
        var inventory = new DbServerInfo("8", ["Shop", "Report", "shop"], null);
        var plan = new DbDumpPlan(new(), server, inventory, "mysql");
        Assert.Equal([("Report", "db/mysql/Report.sql"), ("Shop", "db/mysql/Shop.sql")], plan.Selected);
        Assert.Equal(["missing"], plan.Missing);

        var exact = new DbDumpPlan(new(), server, inventory with { CaseSensitiveNames = true }, "mysql");
        Assert.Equal([("shop", "db/mysql/shop.sql"), ("Shop", "db/mysql/Shop_2.sql")], exact.Selected);
        Assert.Equal(["REPORT", "missing", "MISSING"], exact.Missing);
    }

    [Fact]
    public void All_filters_the_system_and_excluded_names_and_reserves_the_users_file()
    {
        var server = new TaskDatabaseServer { Engine = DbEngines.PostgreSql, Exclude = ["old"] };
        var inventory = new DbServerInfo("17", ["template1", "old", "Old", "Old", "_users", "a#b", "a b"], null);
        var plan = new DbDumpPlan(new(), server, inventory, "postgresql");
        Assert.Equal(["Old", "_users", "a#b", "a b"], plan.Selected.Select(d => d.Name));
        Assert.Equal(["db/postgresql/Old.sql", "db/postgresql/__users.sql", "db/postgresql/a_b.sql", "db/postgresql/a_b_2.sql"],
            plan.Selected.Select(d => d.File));
        Assert.Empty(plan.Missing);
        Assert.Equal("db/postgresql/_users.sql", plan.UsersFile);
        Assert.Null(new DbDumpPlan(new() { WorkspaceDatabaseId = "protected" }, server, inventory, "postgresql").UsersFile);
    }

    [Fact]
    public void An_unavailable_first_instance_still_reserves_its_folder_and_sqlite_uses_the_export_extension()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("sqlite", DbDumpPlan.ReserveFolder(DbEngines.Sqlite, folders));
        var folder = DbDumpPlan.ReserveFolder(DbEngines.Sqlite, folders);
        var plan = new DbDumpPlan(new(), new() { Engine = DbEngines.Sqlite }, new("3", ["Customer orders.DB"], null), folder);
        Assert.Equal(("Customer orders.DB", "db/sqlite-2/Customer_orders.sqlite"), Assert.Single(plan.Selected));
        Assert.Null(plan.UsersFile);
    }

    [Fact]
    public void Explicit_binary_system_databases_are_unavailable_even_if_the_server_lists_them()
    {
        var server = new TaskDatabaseServer { Engine = DbEngines.SqlServer, AllDatabases = false, Include = ["master", "Team", "team"] };
        var plan = new DbDumpPlan(new(), server, new("16", ["master", "Team"], null), "mssql");
        Assert.Equal(("Team", "db/mssql/Team.bak"), Assert.Single(plan.Selected));
        Assert.Equal(["master", "team"], plan.Missing);
        Assert.Null(plan.UsersFile);
    }
}
