using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

public sealed class JsonDatabaseConfigTests
{
    private static readonly DatabaseKeys Keys = new("driver", "server", "port", "catalog");
    private const string Valid = """{"driver":"mysql","server":"db.example.test","port":3306,"catalog":"shop"}""";

    [Fact]
    public void Reads_only_selected_top_level_literals_and_ignores_credentials_and_decoys()
    {
        const string input = """
            {
              "driver": "mariadb", "server": "Shop-1.Example.test", "port": 3310, "catalog": "Тест_01",
              "user": "not-an-endpoint", "password": "do not log \"server\": \"fake.test\"",
              "host": "not-the-designated-key.test", "other": {"server": "ignored.test", "port": 123}
            }
            """;
        Assert.Equal(new AppDatabase("mysql", "shop-1.example.test", 3310, "Тест_01"), JsonDatabaseConfig.Parse(input, Keys));
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", 1)]
    [InlineData("[2001:DB8::9]", "2001:db8::9", 5432)]
    [InlineData("::1", "::1", 65535)]
    [InlineData("db", "db", 5433)]
    public void Key_names_are_supplied_by_the_profile_and_port_must_be_explicit(string host, string normalized, int port)
    {
        var mapping = new DatabaseKeys("db_kind", "db_addr", "db_port", "db_name");
        string input = $$"""{"db_kind":"postgresql","db_addr":"{{host}}","db_port":{{port}},"db_name":"site.v2"}""";
        Assert.Equal(new AppDatabase("postgresql", normalized, port, "site.v2"), JsonDatabaseConfig.Parse(input, mapping));
        Assert.Null(JsonDatabaseConfig.Parse(input, Keys));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData(Valid + Valid)]
    [InlineData("/*comment*/" + Valid)]
    [InlineData("""{"driver":"mysql","server":"db","port":3306,"catalog":"shop",}""")]
    [InlineData("""{"driver":"mysql","server":"db","port":3306,"catalog":"shop","server":"db"}""")]
    [InlineData("""{"driver":"mysql","\u0073erver":"other","server":"db","port":3306,"catalog":"shop"}""")]
    [InlineData("""{"driver":"mysql","server":"db","port":3306,"catalog":"shop","other":{"x":1,"x":2}}""")]
    [InlineData("""{"driver":"mysql","Server":"db","port":3306,"catalog":"shop"}""")]
    [InlineData("""{"driver":"mysql","Server":"other","server":"db","port":3306,"catalog":"shop"}""")]
    [InlineData("""{"driver":"mysql","nested":{"server":"db"},"port":3306,"catalog":"shop"}""")]
    [InlineData("""{"driver":"mysql","server":"db","port":3306,"catalog":"\uD800"}""")]
    public void Malformed_incomplete_or_duplicate_input_is_not_a_database(string? input)
    {
        Assert.Null(JsonDatabaseConfig.Parse(input, Keys));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("65536")]
    [InlineData("18446744073709551616")]
    [InlineData("3306.0")]
    [InlineData("33e2")]
    [InlineData("\"3306\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("[3306]")]
    public void Never_coerces_a_non_integer_or_out_of_range_port(string value)
    {
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("3306", value, StringComparison.Ordinal), Keys));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("/run/mysql.sock")]
    [InlineData("localhost:/run/mysql.sock")]
    [InlineData("db:3306")]
    [InlineData("[::1]:5432")]
    [InlineData("2001::db8::5")]
    [InlineData("fe80::1%eth0")]
    [InlineData("127.1")]
    [InlineData("0177.0.0.1")]
    [InlineData("0x7f000001")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("300.400.500.600")]
    [InlineData("db..site")]
    [InlineData("db_.site")]
    [InlineData("-db.site")]
    [InlineData("db-.site")]
    [InlineData("db.site ")]
    [InlineData("user:secret@db.example.test")]
    [InlineData("db-1,db-2")]
    [InlineData("$HOST")]
    public void Non_literal_or_ambiguous_endpoints_cannot_override_the_transport(string host)
    {
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("db.example.test", host, StringComparison.Ordinal), Keys));
    }

    [Fact]
    public void Rejects_ambiguous_mappings_wrong_types_unknown_engines_and_computed_names()
    {
        Assert.Null(JsonDatabaseConfig.Parse(Valid, Keys with { Name = Keys.Host }));
        Assert.Null(JsonDatabaseConfig.Parse(Valid, Keys with { Engine = "" }));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("mysql", "sqlite", StringComparison.Ordinal), Keys));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("shop", "$DATABASE", StringComparison.Ordinal), Keys));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("\"shop\"", "23", StringComparison.Ordinal), Keys));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("\"db.example.test\"", "null", StringComparison.Ordinal), Keys));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("\"mysql\"", "{}", StringComparison.Ordinal), Keys));
    }

    [Fact]
    public void Size_and_depth_are_bounded_even_for_unselected_values()
    {
        string prefix = Valid[..^1] + ",\"other\":";
        Assert.Null(JsonDatabaseConfig.Parse(prefix + "\"" + new string('Ж', 131072) + "\"}", Keys));
        Assert.Null(JsonDatabaseConfig.Parse(prefix + new string('[', 8) + "0" + new string(']', 8) + "}", Keys));
        Assert.Null(JsonDatabaseConfig.Parse(Valid.Replace("db.example.test", new string('x', 64) + ".test", StringComparison.Ordinal), Keys));
    }

    [Fact]
    public void Parsed_loopback_is_not_proof_of_a_matching_database_connection()
    {
        var parsed = JsonDatabaseConfig.Parse(Valid.Replace("db.example.test", "127.0.0.1", StringComparison.Ordinal), Keys);
        Assert.NotNull(parsed);
        Assert.False(AppEndpoints.Matches(parsed, new TaskDatabaseServer { Host = "127.0.0.1", Port = 3306 }));
    }
}
