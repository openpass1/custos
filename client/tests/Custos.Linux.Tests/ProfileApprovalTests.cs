using System.Text;
using System.Text.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ProfileApprovalTests
{
    [Fact]
    public void A_pre_catalogue_approval_keeps_the_exact_signed_bytes()
    {
        // Original ApprovalInput field order and defaults from 12e758a. Do not generate the expected
        // bytes with the current serializer: even adding a null field would invalidate existing HMACs.
        byte[] bytes = Encoding.UTF8.GetBytes("""
            {"request":{"action":"plan","task_id":"16a6b45e-5756-4305-8aca-7b289877ac13","revision":2,
            "kind":"wordpress","root":"/srv/site","name":"Site","remote":false},
            "fingerprint":"0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
            "enabled":true,"schedule":{"type":"manual","times":["00:00"],"days_of_week":[1,2,3,4,5,6,7],
            "days_of_month":[],"interval_minutes":0,"catch_up":false},
            "destinations":[{"id":"580b5627-2e12-49e9-9182-5ac5c8cd29fe","kind":"local","path":"/backup",
            "disconnect_after":true,"speed_limit_kbps":0,"object_lock_days":0,"worm_days":0,"worm_lock_hours":0,"part_mb":0}]}
            """.ReplaceLineEndings(string.Empty));
        var input = JsonSerializer.Deserialize(bytes, ApprovalJson.Default.ApprovalInput);
        Assert.NotNull(input);
        Assert.Null(input.Profile);
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(input, ApprovalJson.Default.ApprovalInput));
        Assert.Equal(KeyFileProtector.SignPlan(bytes), input.Sign());
        Assert.True(ProfileCatalog.Matches(input.Request.Kind, input.Profile));
        var approval = Approve(input);
        Assert.True(approval.Matches(approval.Shell()));
    }

    [Theory]
    [InlineData("wordpress")]
    [InlineData("dovecot")]
    [InlineData("carbonio")]
    public void New_approvals_bind_the_kind_revision_and_digest_and_cannot_be_downgraded(string kind)
    {
        var profile = ProfileCatalog.Find(kind);
        Assert.NotNull(profile);
        Assert.Equal(kind, profile.Id);
        var pin = profile.Pin;
        Assert.True(ProfileCatalog.Matches(kind, pin));
        var request = new ApplicationRequest("plan", TaskDefinition.NewId(), 1)
        {
            Kind = kind, Root = kind == "carbonio" ? null : "/srv/site", Name = "Application",
        };
        var input = new ApprovalInput(request, new string('B', 64), null, true,
            new() { Type = ScheduleTypes.Manual, CatchUp = false }, [new() { Path = "/backup" }]) { Profile = pin };
        var approval = Approve(input);
        var shell = approval.Shell();
        var type = ApprovalJson.Default.ApprovedApplication;
        var saved = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(approval, type), type);
        Assert.NotNull(saved);
        Assert.Equal(pin, saved.Input.Profile);
        Assert.True(saved.Matches(shell));

        string other = kind == "wordpress" ? "dovecot" : "wordpress";
        var changedRevision = pin with { Revision = pin.Revision + 1 };
        var changedHash = pin with { Sha256 = (pin.Sha256[0] == '0' ? "1" : "0") + pin.Sha256[1..] };
        Assert.False(ProfileCatalog.Matches(other, pin));
        Assert.False(ProfileCatalog.Matches(kind, changedRevision));
        Assert.False(ProfileCatalog.Matches(kind, changedHash));
        Refuse(input with { Request = request with { Kind = other } });
        Refuse(input with { Profile = changedRevision });
        Refuse(input with { Profile = changedHash });

        // A downgraded agent ignores the new field and recomputes the original form of the HMAC.
        // That form remains valid for an old task, never for a newly approved one.
        var oldInput = input with { Profile = null };
        Refuse(oldInput);
        Assert.Equal(1, pin.Revision);
        Assert.True(ProfileCatalog.Matches(kind, null));
        var oldApproval = Approve(oldInput);
        Assert.True(oldApproval.Matches(oldApproval.Shell()));
        Assert.False((oldApproval with { Input = input }).Matches(oldApproval.Shell()));

        void Refuse(ApprovalInput changed)
        {
            Assert.NotEqual(saved.Status.PlanId, changed.Sign());
            Assert.False((saved with { Input = changed }).Matches(shell));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("nextcloud")]
    public void Missing_pins_are_not_a_wildcard_for_new_or_unknown_profiles(string? kind)
    {
        Assert.False(ProfileCatalog.Matches(kind, null));
    }

    private static ApprovedApplication Approve(ApprovalInput input)
    {
        var task = new TaskDefinition
        {
            Name = input.Request.Name!, Revision = 1, Enabled = input.Enabled, Schedule = input.Schedule,
            Destinations = input.Destinations,
        };
        if (input.Request.Kind != "carbonio")
        {
            task.DbServers.Add(new() { Engine = DbEngines.MariaDb, AllDatabases = false, Include = ["site"] });
        }
        var target = new ApplicationDestination(Guid.Parse(Assert.Single(task.Destinations).Id), "unknown", null, null, null, null);
        var status = new ApplicationStatus(Guid.Parse(task.Id), task.Revision, input.Sign(), false, "ready", null, null, [target]);
        return new(input, task, status, []);
    }
}
