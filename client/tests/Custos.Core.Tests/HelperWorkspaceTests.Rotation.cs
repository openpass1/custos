using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed partial class HelperWorkspaceTests
{
    private long _generation;

    private HelperResult Rotate(HelperRequest request, string session = "pipe/1/admin", Action<Action>? commit = null) =>
        _coordinator.Rotate(request, session, _platform, _files, _log, () => _generation, commit ?? (action => action()),
            () => _allowed, TestContext.Current.CancellationToken);

    private static HelperRequest PlanRotation(TaskDefinition task, int keep = 2) => new()
    {
        Action = "rotation-plan", TaskId = task.Id, BaseRevision = task.Revision, KeepFull = keep,
    };

    private static HelperRequest ConfirmRotation(TaskDefinition task, HelperResult plan, string runId) => new()
    {
        Action = "rotation-remove", TaskId = task.Id, Confirmation = plan.Confirmation, RunId = runId, Confirmed = true,
    };

    private (TaskDefinition Task, List<StoredSet> Copies) RotationFixture(int count)
    {
        var task = Saved();
        Assert.Equal(RetentionModes.None, task.Retention.Mode);
        for (int i = 0; i < count; i++)
        {
            var result = Copy(task, "same");
            Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
            Assert.Equal(0, result.DeletedSets);
        }
        var sets = SetCatalog.Scan(Destination, task.Id, new ArchiveAccess(_platform.Archives, null));
        Assert.Equal(count, sets.Count);
        return (task, sets);
    }

    private static string Content(StoredSet set) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(set.Location)));

    [Fact]
    public void Local_review_uses_a_separate_count_without_changing_permissions_or_contacting_the_source()
    {
        var (task, copies) = RotationFixture(5);
        var hashes = copies.Select(Content).ToArray();
        var revision = _store.ConfigRevision;
        int contacts = _endpoint.Peer.Connections;
        var request = PlanRotation(task, 3);
        Assert.False(Call(request).Ok);
        Assert.False(Rotate(PlanRotation(task, 1)).Ok);
        Assert.False(Rotate(PlanRotation(task, 129)).Ok);
        request.BaseRevision++;
        Assert.False(Rotate(request).Ok);
        _generation = -1;
        Assert.Equal(Messages.HelperBusy, Rotate(PlanRotation(task)).Error);
        _generation = 0;

        var result = Rotate(PlanRotation(task, 3));
        Assert.True(result.Ok, result.Error);
        var review = Assert.IsType<HelperRotation>(result.Rotation);
        Assert.Equal(3, review.KeepFull);
        Assert.Equal(5, review.Items.Count);
        Assert.Equal(copies.Take(2).Select(s => s.Header.RunId).Order(StringComparer.Ordinal),
            review.Items.Where(i => i.Candidate).Select(i => i.RunId).Order(StringComparer.Ordinal));
        Assert.Equal(2, review.Items.Count(i => i.Reason == Messages.RotationLatest));
        Assert.Single(review.Items, i => i.Reason == Messages.RotationRetained);
        Assert.DoesNotContain(Destination, JsonSerializer.Serialize(result, IpcJsonContext.Default.HelperResult), StringComparison.Ordinal);
        Assert.Equal(OperatingSystem.IsWindows(), review.CanRemove);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Messages.RotationPlatform, review.Reason);
            Assert.Empty(result.Confirmation);
            Assert.False(Rotate(ConfirmRotation(task, result, copies[0].Header.RunId)).Ok);
        }
        Assert.Equal(contacts, _endpoint.Peer.Connections);
        Assert.Equal(revision, _store.ConfigRevision);
        Assert.Equal(RetentionModes.None, _store.GetTask(task.Id)!.Retention.Mode);
        Assert.Equal(hashes, copies.Select(Content));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("corrupt")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("split-7z")]
    [InlineData("root-manifest")]
    [InlineData("missing-date")]
    public void Doubt_about_any_required_copy_disables_all_choices(string failure)
    {
        var (task, copies) = RotationFixture(3);
        string original = Content(copies[0]);
        string path = copies[^1].Location;
        switch (failure)
        {
            case "duplicate": File.Copy(path, path + ".zip"); break;
            case "corrupt": File.WriteAllBytes(path, "corrupt"u8.ToArray()); break;
            case "missing": File.Move(path, _temp.Combine("offline")); break;
            case "partial": File.WriteAllBytes(path + ".partial", "partial"u8.ToArray()); break;
            case "split-7z": File.WriteAllBytes(Path.Combine(Destination, "other.7Z.002"), [1]); break;
            case "root-manifest": File.WriteAllText(Path.Combine(Destination, SetManifest.FileName), "{}"); break;
            case "missing-date":
            {
                using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
                using var stream = zip.GetEntry(SetManifest.FileName)!.Open();
                var header = JsonNode.Parse(stream)!.AsObject();
                Assert.True(header.Remove("started_at"));
                stream.SetLength(0);
                stream.Position = 0;
                using var writer = new Utf8JsonWriter(stream);
                header.WriteTo(writer);
                break;
            }
        }
        var plan = Rotate(PlanRotation(task));
        Assert.True(plan.Ok, plan.Error);
        Assert.Empty(plan.Confirmation);
        Assert.Equal(Messages.RotationUncertain, plan.Rotation!.Reason);
        Assert.DoesNotContain(plan.Rotation.Items, c => c.Candidate);
        Assert.False(Rotate(ConfirmRotation(task, plan, copies[0].Header.RunId)).Ok);
        Assert.Equal(original, Content(copies[0]));
    }
}
