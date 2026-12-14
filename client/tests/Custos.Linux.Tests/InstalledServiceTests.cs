using System.Diagnostics;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Model;

namespace Custos.Linux.Tests;

/// <summary>
/// The program as install.sh puts it on a computer: the systemd service custos runs, answers on /run/custos.sock with the
/// version just installed, and the command custos talks to it. Run only with CUSTOS_INSTALLED_SERVICE=1 (CI, after
/// install.sh): then the other tests of the collection use the installed service too. CUSTOS_EXPECTED_VERSION is the
/// version that must answer.
/// </summary>
[Collection(ServiceGroup.Name)]
public sealed class InstalledServiceTests(ServiceFixture service)
{
    private static readonly string? Expected = Environment.GetEnvironmentVariable("CUSTOS_EXPECTED_VERSION");

    [Fact]
    public void The_installed_service_answers_with_the_installed_version()
    {
        Assert.SkipUnless(TestPlace.Installed, "Only after install.sh (CUSTOS_INSTALLED_SERVICE=1).");
        Assert.Equal(Expected ?? CustosInfo.Version, service.Hello.ServiceVersion);
        Assert.True(File.Exists("/opt/custos/custos"));
        Assert.Equal("active", Run("/usr/bin/systemctl", "is-active", "custos").Output.Trim());
        Assert.Equal("enabled", Run("/usr/bin/systemctl", "is-enabled", "custos").Output.Trim());
    }

    [Fact]
    public void The_command_custos_talks_to_the_service()
    {
        Assert.SkipUnless(TestPlace.Installed, "Only after install.sh (CUSTOS_INSTALLED_SERVICE=1).");

        var version = Run("/usr/local/bin/custos", "version");
        var status = Run("/usr/local/bin/custos", "status");
        var help = Run("/usr/local/bin/custos", "help");

        Assert.Equal(0, version.Code);
        Assert.Contains(Expected ?? CustosInfo.Version, version.Output, StringComparison.Ordinal);
        Assert.True(status.Code == 0, status.Output);
        Assert.Contains("CUSTOS " + (Expected ?? CustosInfo.Version), status.Output, StringComparison.Ordinal);
        Assert.Equal(0, help.Code);
        Assert.Contains("custos snapshots", help.Output, StringComparison.Ordinal);
        Assert.Contains("custos analyze", help.Output, StringComparison.Ordinal);
        var analysis = Run("/usr/local/bin/custos", "analyze", "--path", "/", "--json");
        Assert.True(analysis.Code == 0, analysis.Output);
        using var report = JsonDocument.Parse(analysis.Output);
        Assert.Equal(1, report.RootElement.GetProperty("schema_version").GetInt32());
        Assert.False(report.RootElement.GetProperty("snapshot_created").GetBoolean());
        Assert.False(report.RootElement.GetProperty("database_connection_attempted").GetBoolean());
        Assert.Equal("/", report.RootElement.GetProperty("storage").GetProperty("paths")[0].GetProperty("resolved").GetString());
    }

    [Fact]
    public async Task Installed_command_opens_a_saved_database_only_on_request()
    {
        Assert.SkipUnless(TestPlace.Installed, "Only after install.sh (CUSTOS_INSTALLED_SERVICE=1).");
        string path = DatabaseAssessmentTests.CreateDatabase(TestPlace.NewFolder("installed-db"));
        var task = await service.SaveAsync(new TaskDefinition
        {
            Name = "CLI readiness", Enabled = false,
            DbServers = [new() { Engine = DbEngines.Sqlite, DatabasePath = path }],
            Destinations = [new() { Path = TestPlace.NewFolder("installed-dest") }],
        });
        var file = Run("/usr/local/bin/custos", "analyze", "--sqlite", path, "--json");
        Assert.True(file.Code == 0, file.Output);
        using var passive = JsonDocument.Parse(file.Output);
        Assert.False(passive.RootElement.GetProperty("database_connection_attempted").GetBoolean());
        var check = Run("/usr/local/bin/custos", "analyze", "--task", task.Id, "--check-db", "--json");
        Assert.True(check.Code == 0, check.Output);
        using var active = JsonDocument.Parse(check.Output);
        var databases = active.RootElement.GetProperty("databases");
        Assert.Equal(task.Revision, databases.GetProperty("task_revision").GetInt32());
        Assert.Equal("verified", databases.GetProperty("sources")[0].GetProperty("readiness").GetProperty("connection").GetString());
    }

    [Fact]
    public void Installed_command_reviews_sites_and_mail_then_compares_a_local_reference()
    {
        Assert.SkipUnless(TestPlace.Installed, "Only after install.sh (CUSTOS_INSTALLED_SERVICE=1).");
        var lab = new ApplicationLab();
        string[] args = ["analyze", "--sites", lab.Sites, "--dovecot", lab.Mail];
        const string program = "/usr/local/bin/custos";
        var first = Run(program, [.. args, "--json"]);
        Assert.True(first.Code == 0, first.Output);
        using var report = JsonDocument.Parse(first.Output);
        Assert.Equal(2, report.RootElement.GetProperty("applications").GetProperty("plans").GetArrayLength());
        Assert.False(report.RootElement.GetProperty("database_connection_attempted").GetBoolean());
        Assert.DoesNotContain("wp-secret", first.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("mail-secret", first.Output, StringComparison.Ordinal);
        string baseline = Path.Combine(lab.Root, "approved.json");
        File.WriteAllText(baseline, first.Output);
        lab.AddSite("second", 3412);
        var second = Run(program, [.. args, "--compare", baseline]);
        Assert.True(second.Code == 0, second.Output);
        Assert.Contains("New application", second.Output, StringComparison.Ordinal);
        Assert.Contains("Dovecot", second.Output, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(lab.Sites, "second"), second.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(lab.Root, "executed")));
        Assert.Equal(first.Output, File.ReadAllText(baseline));
    }

    /// <summary>Exit code and output (both streams) of a program, in English.</summary>
    private static (int Code, string Output) Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["LANG"] = "C.UTF-8";
        start.Environment.Remove("LC_ALL");
        start.Environment.Remove("LC_MESSAGES");
        start.Environment.Remove("CUSTOS_SOCKET");
        start.Environment.Remove("CUSTOS_DATA_DIR");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(60)), program + " did not end");
        process.WaitForExit();
        return (process.ExitCode, output.Result + errors.Result);
    }
}
