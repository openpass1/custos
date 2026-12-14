using System.Text.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class ApplicationCliTests
{
    private static readonly string Digest = new('A', 64);

    [Theory]
    [InlineData("")]
    [InlineData("check")]
    [InlineData("check --json")]
    [InlineData("check site --monitor")]
    [InlineData("plan --from regular --wordpress /site")]
    [InlineData("plan --name app --dovecot /etc/dovecot")]
    [InlineData("plan --name app --from regular --dovecot /")]
    [InlineData("plan --name app --from regular --wordpress ../site")]
    [InlineData("plan --name app --from regular --wordpress /site --dovecot /mail")]
    [InlineData("plan --name app --from regular --wordpress /site --accept abc")]
    [InlineData("plan --name app --from regular --wordpress /site --monitor --monitor")]
    [InlineData("plan --name app --from regular --wordpress /site --replace --json")]
    [InlineData("plan --name app --from regular --wordpress /site --host example.org")]
    public void Ambiguous_or_incomplete_arguments_are_rejected_before_opening_a_session(string line)
    {
        Assert.Null(Commands.ParseApplication(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), out _));
    }

    [Fact]
    public async Task Help_and_invalid_options_do_not_need_a_running_service()
    {
        Assert.Equal(0, await Commands.RunAsync(["application", "plan", "--help"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "check", "--monitor"]));
    }

    [Fact]
    public void Only_explicit_approval_with_pinned_task_revisions_is_valid_on_the_wire()
    {
        var request = Commands.ParseApplication(["plan", "--name", "Post office", "--dovecot", "/etc/dovecot",
            "--monitor", "--accept", Digest.ToLowerInvariant(), "--replace", "Old task", "--from", "Template", "--json"], out bool json);
        Assert.NotNull(request);
        Assert.True(json);
        Assert.True(request.Remote);
        Assert.Equal("dovecot", request.Kind);
        Assert.Equal("Post office", request.Name);
        Assert.Equal(Digest, request.Accept);
        Assert.False(request.IsValid());

        request = request with { TaskId = TaskDefinition.NewId(), Revision = 3, ReplaceId = TaskDefinition.NewId(), ReplaceRevision = 1 };
        Assert.True(request.IsValid());
        Assert.False((request with { ReplaceRevision = null }).IsValid());
        Assert.False((request with { ReplaceId = request.TaskId }).IsValid());
        Assert.False((request with { Accept = new string('G', 64) }).IsValid());
        Assert.False((request with { Kind = "other" }).IsValid());
        Assert.False((request with { Root = "/mail/../home" }).IsValid());
        Assert.False((request with { Name = "\u001b[1mTitle" }).IsValid());
        Assert.False((request with { Action = "check" }).IsValid());
        var type = ApplicationJson.Default.ApplicationRequest;
        string wire = JsonSerializer.Serialize(request, type);
        Assert.Contains("\"replace_revision\":1", wire, StringComparison.Ordinal);
        Assert.Equal(request, JsonSerializer.Deserialize(wire, type));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(wire.Insert(1, "\"host\":\"example.org\","), type));
    }

    [Fact]
    public void Preview_includes_the_database_and_grants_but_no_credentials_and_never_acts_as_a_saved_task()
    {
        var template = new TaskDefinition { Revision = 4 };
        var request = Commands.ParseApplication(["plan", "--from", template.Id, "--wordpress", "/site", "--name", "Blog"], out bool json);
        Assert.NotNull(request);
        Assert.False(json);
        Assert.False(request.Remote);
        Assert.Null(request.Accept);
        var plan = new TaskDefinition
        {
            Name = "Blog", Enabled = false, Sources = [new() { Path = "/site/\u001b[1m" }],
            DbServers = [new() { Host = "::1", Port = 3511, Include = ["blog_records"], AllDatabases = false, CredentialId = "sensitive-approval-value" }],
            Destinations = [new() { Path = "/archive" }],
        };
        var preview = new ApplicationResponse("preview", Digest, plan, ["wp_uploads_default"]);
        Assert.True(Commands.MatchesApplication(request, template, preview));
        var text = Commands.DescribeApplication(request, template, preview);
        foreach (var expected in new[] { "Blog", "/site/", "/archive", "blog_records", "[::1]:3511", "--accept " + Digest,
            LinuxStrings.AppWpUploadsDefault, LinuxStrings.AppTaskLocal, LinuxStrings.AppTaskDisabled,
            LinuxStrings.AppTaskRisk, LinuxStrings.AppServerAccounts })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("sensitive-approval-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', text);
        using var field = JsonDocument.Parse("\"sensitive-approval-value\"");
        plan.Schedule.ExtensionData = new() { ["other"] = field.RootElement.Clone() };
        string report = Commands.ApplicationOutput.Serialize(preview);
        Assert.DoesNotContain("sensitive-approval-value", report, StringComparison.Ordinal);
        Assert.Contains("blog_records", report, StringComparison.Ordinal);
        Assert.Contains("sensitive-approval-value", JsonSerializer.Serialize(preview, ApplicationJson.Default.ApplicationResponse), StringComparison.Ordinal);

        var accept = request with { Accept = Digest };
        Assert.False(Commands.MatchesApplication(accept, template, preview));
        plan.Application = new("wordpress", Digest) { CredentialId = "sensitive-approval-value" };
        var saved = new ApplicationResponse("saved", Digest, plan);
        Assert.False(Commands.MatchesApplication(accept, template, saved));
        plan.Sources.Clear();
        plan.DbServers.Clear();
        Assert.True(Commands.MatchesApplication(accept, template, saved));
        Assert.DoesNotContain("sensitive-approval-value", Commands.ApplicationOutput.Serialize(saved), StringComparison.Ordinal);
        Assert.False(Commands.MatchesApplication(accept with { Accept = new string('F', 64) }, template, saved));
        Assert.Contains("custos run " + plan.Id, Commands.DescribeApplication(accept, template, saved), StringComparison.Ordinal);
    }

    [Fact]
    public void Check_distinguishes_first_run_from_missing_sets_and_old_successes()
    {
        var task = new TaskDefinition
        {
            Name = "Mail", Revision = 1, Application = new("dovecot", Digest), Destinations = [new() { Path = "/store" }],
        };
        var request = Commands.ParseApplication(["check", task.Id, "--json"], out bool json);
        Assert.NotNull(request);
        Assert.True(json);
        Assert.True(request.IsValid());
        Assert.False((request with { Remote = true }).IsValid());
        var destination = new ApplicationDestination(Guid.Parse(task.Destinations.Single().Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(task.Id), 1, Digest, false, "ready", null, DateTimeOffset.UtcNow, [destination]);
        var response = new ApplicationResponse("checked", Status: status);
        Assert.True(Commands.MatchesApplication(request, task, response));
        Assert.False(Commands.MatchesApplication(request, task, response with { Status = status with { Destinations = [] } }));
        Assert.False(Commands.MatchesApplication(request, task, response with { Status = status with { TaskRevision = 2 } }));
        Assert.Equal(0, Commands.ApplicationExit(status));
        Assert.Contains(LinuxStrings.AppTaskNoRun, Commands.DescribeApplication(request, task, response), StringComparison.Ordinal);
        Assert.Equal(2, Commands.ApplicationExit(status with { Readiness = "blocked", Reason = "plan_changed" }));
        Assert.Equal(2, Commands.ApplicationExit(status with { Readiness = "unknown" }));
        Assert.Equal(2, Commands.ApplicationExit(status with { Destinations = [] }));

        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var verified = destination with { State = "verified", RunId = id, CheckedAt = now, VerifiedRunId = id, VerifiedAt = now };
        Assert.Equal(0, Commands.ApplicationExit(status with { Destinations = [verified] }));
        foreach (string state in new[] { "missing", "unknown", "incomplete", "mismatch" })
        {
            var changed = status with { Destinations = [verified with { State = state, RunId = Guid.NewGuid() }] };
            Assert.Equal(2, Commands.ApplicationExit(changed));
            string text = Commands.DescribeApplication(request, task, response with { Status = changed });
            Assert.Contains("/store", text, StringComparison.Ordinal);
            Assert.Contains(LinuxStrings.AppTaskLastVerified, text, StringComparison.Ordinal);
            Assert.Contains(id.ToString(), text, StringComparison.Ordinal);
        }
    }
}
