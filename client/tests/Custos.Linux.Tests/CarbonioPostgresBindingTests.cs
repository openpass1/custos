using System.Text.Json;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioPostgresBindingTests
{
    private const string Files = "carbonio-files-db";
    private const string Mailbox = "carbonio-mailbox-db";

    private static string Registration(string service) => $$"""
        // A rendered service, not an executable template.
        services {
          check {
            tcp      = "127.0.0.1:5432"
            timeout  = "1s"
            interval = "5s"
          }
          connect {
            sidecar_service {
              proxy {
                local_service_address = "127.0.0.1"
              }
            }
          }
          name    = "{{service}}"
          port    = 5432
        }
        """;

    private static string Catalog(string[] databases, bool valid = true, string system = "123456789012345", int port = 5432) =>
        JsonSerializer.Serialize(new { databases, valid, system, port });

    private static string ServiceDirectory(params string[] services)
    {
        string directory = TestPlace.NewFolder("carbonio-discover");
        foreach (var service in services)
        {
            File.WriteAllText(Path.Combine(directory, service + ".hcl"), Registration(service));
        }

        return directory;
    }

    [Fact]
    public void CE_mailbox_registration_without_its_own_catalogue_entry_requires_local_mailstore_and_a_confirmed_CE_database()
    {
        string[] names = [Files, "carbonio-docs-connector-db", "carbonio-message-dispatcher-db", "carbonio-preview-db",
            "carbonio-tasks-db", "carbonio-ws-collaboration-db"];
        string directory = ServiceDirectory([.. names, Mailbox]);
        string[] packages = [.. names, Mailbox, "carbonio-appserver-db", "carbonio-files-ce", "postgresql-16"];
        string catalog = Catalog([.. names, "carbonio_adm"]);
        Assert.Equal("123456789012345", CarbonioPostgresBinding.Verify(directory, packages, 5432, catalog, localMailstore: true).SystemId);
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, packages, 5432, catalog, localMailstore: false));
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, packages.SkipLast(2), 5432, catalog, localMailstore: true));

        foreach (string name in names)
        {
            string registration = Registration(name);
            int start = registration.IndexOf("sidecar_service", StringComparison.Ordinal);
            int end = registration.IndexOf("  }\n  name", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(directory, name + ".hcl"), registration[..start] + "sidecar_service {}\n" + registration[end..]);
        }

        string[] fullCatalogue = [.. names, "carbonio_adm", "abq", "activesync", "auth", "backup", "core", "ha", "powerstore"];
        var binding = CarbonioPostgresBinding.Verify(directory, packages, 5432, Catalog(fullCatalogue), true);
        Assert.Equal(fullCatalogue.Order(StringComparer.Ordinal), binding.Databases);
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, packages, 5432, Catalog([.. names, "backup"]), true));
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, packages, 5432, Catalog([.. fullCatalogue, "unrelated"]), true));

        File.WriteAllText(Path.Combine(directory, Mailbox + ".hcl"), Registration(Mailbox).Replace("127.0.0.1", "192.0.2.3", StringComparison.Ordinal));
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, packages, 5432, catalog, localMailstore: true));
    }

    [Theory]
    [InlineData("127.0.0.1", "192.0.2.1")]
    [InlineData("127.0.0.1:5432", "mail.example.test:5432")]
    [InlineData("5432", "6543")]
    [InlineData("port    = 5432", "port = 6543")]
    [InlineData("carbonio-files-db", "carbonio-other-db")]
    [InlineData("local_service_address", "# local_service_address")]
    [InlineData("local_service_address", "local_service_address = \"192.0.2.1\"\nlocal_service_address")]
    [InlineData("services {", "services {\n  token = \"password-example\"")]
    [InlineData("127.0.0.1", "${env.DB_HOST}")]
    public void Remote_ambiguous_or_dynamic_service_is_rejected_even_when_an_identically_named_database_is_local(string find, string replace)
    {
        string directory = ServiceDirectory(Files);
        File.WriteAllText(Path.Combine(directory, Files + ".hcl"), Registration(Files).Replace(find, replace, StringComparison.Ordinal));
        var error = Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, [Files], 5432, Catalog([Files]), true));
        Assert.DoesNotContain("password-example", error.Message);
    }

    [Fact]
    public void A_listener_or_matching_registration_is_not_evidence_of_a_matching_database()
    {
        string directory = ServiceDirectory(Files);
        foreach (var config in new[] { Catalog([]), Catalog(["other"]), Catalog([Files, "customer"]), Catalog([Files, Files]),
            Catalog([Files], valid: false), Catalog([Files], system: "0"), Catalog([Files], port: 4321), "{}", "invalid" })
        {
            Assert.Throws<CarbonioPostgresBindingException>(() =>
                CarbonioPostgresBinding.Verify(directory, [Files], 5432, config, true));
        }
    }

    [Fact]
    public void Missing_package_missing_registration_or_another_application_without_a_local_database_blocks_the_plan()
    {
        string directory = ServiceDirectory(Files);
        string catalog = Catalog([Files]);
        foreach (string[] packages in new string[][] { [], [Files, "carbonio-tasks-ce"], [Files, "carbonio-tasks-db"] })
        {
            Assert.Throws<CarbonioPostgresBindingException>(() =>
                CarbonioPostgresBinding.Verify(directory, packages, 5432, catalog, true));
        }

        File.WriteAllText(Path.Combine(directory, Files + ".json"), "{}");
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, [Files], 5432, catalog, true));
    }

    [Fact]
    public void Symbolic_metadata_and_oversized_input_are_never_evaluated()
    {
        string directory = TestPlace.NewFolder("carbonio-discover");
        string target = Path.Combine(directory, "copied.hcl");
        File.WriteAllText(target, Registration(Files));
        File.CreateSymbolicLink(Path.Combine(directory, Files + ".hcl"), target);
        Assert.Throws<CarbonioPostgresBindingException>(() =>
            CarbonioPostgresBinding.Verify(directory, [Files], 5432, Catalog([Files]), true));
        Assert.Throws<IOException>(() => CarbonioInventory.ReadFile(target, 10));
    }
}
