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
    [InlineData("plan --name app --from regular --carbonio --monitor")]
    [InlineData("plan --name app --from regular --monitor --carbonio")]
    [InlineData("plan --name app --from regular --wordpress /site --carbonio")]
    [InlineData("plan --name app --from regular --carbonio --dovecot /etc/dovecot")]
    [InlineData("plan --name app --from regular --carbonio --carbonio")]
    [InlineData("plan --name app --from regular --carbonio /root")]
    [InlineData("plan --name app --from regular --carbonio --output /root/backup.tar.gz")]
    [InlineData("plan --name app --from regular --carbonio --command /bin/true")]
    [InlineData("check site --carbonio")]
    [InlineData("plan --carbonio --name lab --to ../relative")]
    [InlineData("plan --carbonio --name lab --to /")]
    [InlineData("plan --carbonio --name lab --to /mnt/backup --to /other")]
    [InlineData("plan --carbonio --name lab --to /mnt/backup --monitor")]
    [InlineData("plan --carbonio --name lab --from template --to /mnt/backup")]
    [InlineData("plan --name lab --to /mnt/backup --wordpress /site")]
    public void Ambiguous_or_incomplete_arguments_are_rejected_before_opening_a_session(string line)
    {
        Assert.Null(Commands.ParseApplication(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), out _));
    }

    [Fact]
    public async Task Help_and_invalid_options_do_not_need_a_running_service()
    {
        Assert.Equal(0, await Commands.RunAsync(["application", "plan", "--help"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "check", "--monitor"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "plan", "--name", "app", "--from", "regular", "--carbonio", "--monitor"]));
    }

    [Fact]
    public void Carbonio_requests_cannot_choose_paths_commands_or_remote_control()
    {
        var request = Commands.ParseApplication(["plan", "--carbonio", "--from", TaskDefinition.NewId(), "--name", "Mail",
            "--replace", TaskDefinition.NewId(), "--accept", Digest.ToLowerInvariant(), "--json"], out bool json);
        Assert.NotNull(request);
        Assert.True(json);
        Assert.Equal("carbonio", request.Kind);
        Assert.Null(request.Root);
        Assert.False(request.Remote);
        Assert.Equal(Digest, request.Accept);
        Assert.False(request.IsValid());
        request = request with { Revision = 8, ReplaceRevision = 3 };
        Assert.True(request.IsValid());
        Assert.False((request with { Root = "/opt/zextras" }).IsValid());
        Assert.False((request with { Remote = true }).IsValid());
        var type = ApplicationJson.Default.ApplicationRequest;
        string wire = JsonSerializer.Serialize(request, type);
        Assert.DoesNotContain("\"root\"", wire, StringComparison.Ordinal);
        Assert.Equal(request, JsonSerializer.Deserialize(wire, type));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(wire.Insert(1, "\"command\":\"/bin/true\","), type));
    }

    [Fact]
    public void Carbonio_preview_is_manual_and_explains_the_physical_snapshot_and_restore_limits()
    {
        var template = new TaskDefinition { Revision = 2 };
        var request = Commands.ParseApplication(["plan", "--from", template.Id, "--name", "Mail", "--carbonio"], out bool json);
        Assert.NotNull(request);
        Assert.False(json);
        var plan = new TaskDefinition
        {
            Name = "Mail", Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Sources = [new() { Path = "/opt/zextras" }, new() { Path = "/var/lib/postgresql/16/main" }],
            Destinations = [new() { Path = "/media/backup" }, new() { Path = "/mnt/second" }],
        };
        var preview = new ApplicationResponse("preview", Digest, plan, ["carbonio-appserver 1.2.3", "mail-vg/root\u001b[0m\u202e"]);
        Assert.True(Commands.MatchesApplication(request, template, preview));
        string text = Commands.DescribeApplication(request, template, preview);
        foreach (var expected in new[] { "Carbonio CE", "Mail", "/opt/zextras", "/var/lib/postgresql/16/main", "/media/backup",
            "/mnt/second", "carbonio-appserver 1.2.3", "mail-vg/root?[0m?", "--accept " + Digest, LinuxStrings.AppStrictManual,
            LinuxStrings.AppStrictRisk, "tar.gz", "ext4", "XFS", "LVM", "0700" })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(LinuxStrings.AppTaskRisk, text, StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppServerAccounts, text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u202e', text);
        string report = Commands.ApplicationOutput.Serialize(preview);
        Assert.Contains("carbonio-appserver 1.2.3", report, StringComparison.Ordinal);
        Assert.Contains("/opt/zextras", report, StringComparison.Ordinal);

        plan.Schedule.Type = ScheduleTypes.Daily;
        Assert.False(Commands.MatchesApplication(request, template, preview));
        plan.Schedule.Type = ScheduleTypes.Manual;
        plan.Schedule.CatchUp = true;
        Assert.False(Commands.MatchesApplication(request, template, preview));
        plan.Schedule.CatchUp = false;
        plan.Enabled = false;
        Assert.False(Commands.MatchesApplication(request, template, preview));
        plan.Enabled = true;
        plan.DbServers.Add(new() { AllDatabases = false, Include = ["mail"] });
        Assert.False(Commands.MatchesApplication(request, template, preview));
        plan.DbServers.Clear();

        var accept = request with { Accept = Digest };
        plan.Application = new("carbonio", Digest);
        var saved = new ApplicationResponse("saved", Digest, plan);
        Assert.False(Commands.MatchesApplication(accept, template, saved));
        plan.Sources.Clear();
        Assert.True(Commands.MatchesApplication(accept, template, saved));
        string instructions = Commands.DescribeApplication(accept, template, saved);
        Assert.Contains("sudo custos run " + plan.Id, instructions, StringComparison.Ordinal);
        Assert.Contains("sudo custos application check " + plan.Id, instructions, StringComparison.Ordinal);
        plan.Application = new("carbonio", Digest) { CredentialId = "unexpected" };
        Assert.False(Commands.MatchesApplication(accept, template, saved));
    }

    [Fact]
    public void Carbonio_check_uses_the_saved_identity_and_explains_local_problems()
    {
        var task = new TaskDefinition
        {
            Name = "Mail", Revision = 1, Application = new("carbonio", Digest), Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Destinations = [new() { Path = "/media/backup" }],
        };
        var request = Commands.ParseApplication(["check", task.Id], out _);
        Assert.NotNull(request);
        var destination = new ApplicationDestination(Guid.Parse(task.Destinations.Single().Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(task.Id), 1, Digest, false, "ready", null, DateTimeOffset.UtcNow, [destination]);
        var response = new ApplicationResponse("checked", Status: status);
        Assert.True(Commands.MatchesApplication(request, task, response));
        Assert.False(Commands.MatchesApplication(request, task, response with { Status = status with { Remote = true } }));
        foreach (var (reason, message) in new[] { ("database", LinuxStrings.AppStrictDatabaseError),
            ("storage", LinuxStrings.AppStrictStorageError), ("unavailable", LinuxStrings.AppStrictInventoryError) })
        {
            var blocked = status with { Readiness = "blocked", Reason = reason };
            string text = Commands.DescribeApplication(request, task, response with { Status = blocked });
            Assert.Equal(2, Commands.ApplicationExit(blocked));
            Assert.Contains(message, text, StringComparison.Ordinal);
            Assert.Contains(LinuxStrings.AppStrictManual, text, StringComparison.Ordinal);
            Assert.Contains(LinuxStrings.AppTaskNoRestore, text, StringComparison.Ordinal);
        }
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
            LinuxStrings.AppTaskAccept, LinuxStrings.AppServerAccounts })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
        Assert.Contains("SQL", LinuxStrings.AppTaskRisk, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppTaskRisk, text[..text.IndexOf(LinuxStrings.AppTaskAccept, StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppStrictRisk, text, StringComparison.Ordinal);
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
    public void Snapshot_checks_show_a_newer_attempt_without_changing_readiness_or_relabeling_a_verified_set()
    {
        var task = new TaskDefinition
        {
            Name = "Mail", Revision = 1, Application = new("carbonio", Digest), Destinations = [new() { Path = "/store" }],
        };
        var request = new ApplicationRequest("check", task.Id, task.Revision);
        var previous = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var destination = new ApplicationDestination(Guid.Parse(task.Destinations[0].Id), "verified", now, previous, now, previous);
        var report = new ApplicationStatus(Guid.Parse(task.Id), 1, Digest, false, "ready", null, now, [destination]);
        var legacy = new ApplicationResponse("checked", Status: report);
        Assert.DoesNotContain("last_attempt", Commands.ApplicationOutput.Serialize(legacy), StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.AppTaskLastAttempt, Commands.DescribeApplication(request, task, legacy), StringComparison.Ordinal);
        var attempt = new ApplicationAttempt(Guid.NewGuid(), now.AddMinutes(-5), RunStatuses.Aborted);
        var current = legacy with { Status = report with { LastAttempt = attempt } };
        Assert.True(Commands.MatchesApplication(request, task, current));
        Assert.Equal(0, Commands.ApplicationExit(current.Status!));
        string text = Commands.DescribeApplication(request, task, current);
        Assert.Contains(LinuxStrings.AppTaskInterrupted, text, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppTaskDifferentRun, text, StringComparison.Ordinal);
        Assert.Contains(attempt.RunId.ToString(), text, StringComparison.Ordinal);
        Assert.Contains(previous.ToString(), text, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.AppStrictManual, text, StringComparison.Ordinal);
        var invalid = current with { Status = report with { LastAttempt = attempt with { Status = "/private/path" } } };
        Assert.False(Commands.MatchesApplication(request, task, invalid));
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
