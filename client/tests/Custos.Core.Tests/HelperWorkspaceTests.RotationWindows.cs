using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed partial class HelperWorkspaceTests
{
    private HelperResult WindowsRotationPlan(TaskDefinition task, int keep = 2)
    {
        var plan = Rotate(PlanRotation(task, keep));
        Assert.True(plan.Ok, plan.Error);
        var review = Assert.IsType<HelperRotation>(plan.Rotation);
        Assert.True(review.CanRemove, review.Reason);
        Assert.NotEmpty(plan.Confirmation);
        return plan;
    }

    [Fact]
    public void Sharing_error_and_confirmed_retry_preserve_read_only_and_requested_recent_copies()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        var (task, copies) = RotationFixture(6);
        var hashes = copies.Select(Content).ToArray();
        string protectedPath = copies[0].Location;
        var attributes = File.GetAttributes(protectedPath);
        File.SetAttributes(protectedPath, attributes | FileAttributes.ReadOnly);
        try
        {
            var plan = WindowsRotationPlan(task, 3);
            var item = Assert.Single(plan.Rotation!.Items, i => i.RunId == copies[0].Header.RunId);
            Assert.False(item.Candidate);
            Assert.Equal(Messages.RotationProtected, item.Reason);
            Assert.False(Rotate(ConfirmRotation(task, plan, item.RunId)).Ok);
            Assert.Equal(hashes, copies.Select(Content));

            // Choose the second candidate, so taking the first eligible ZIP would fail this test.
            string selected = copies[2].Header.RunId;
            var request = ConfirmRotation(task, WindowsRotationPlan(task, 3), selected);
            using (File.OpenRead(copies[2].Location))
            {
                var failed = Rotate(request);
                Assert.False(failed.Ok);
                Assert.Equal(Messages.RotationExpired, failed.Error);
                Assert.Equal((RunLogLevel.Warning, failed.Error), _log.Lines[^1]);
            }
            Assert.False(Rotate(request).Ok);
            Assert.Equal(hashes, copies.Select(Content));
            Assert.True(File.GetAttributes(protectedPath).HasFlag(FileAttributes.ReadOnly));

            var retry = WindowsRotationPlan(task, 3);
            var removed = Rotate(ConfirmRotation(task, retry, selected));
            Assert.True(removed.Ok, removed.Error);
            Assert.Equal((RunLogLevel.Info, Messages.Format(Messages.RotationRemoved, selected, 3)), _log.Lines[^1]);
            Assert.False(File.Exists(copies[2].Location));
            Assert.False(Rotate(ConfirmRotation(task, retry, copies[1].Header.RunId)).Ok);
            Assert.Equal(hashes[1], Content(copies[1]));
            Assert.Equal(hashes[0], Content(copies[0]));
            Assert.Equal(hashes.Skip(3), copies.Skip(3).Select(Content));

            var next = Rotate(ConfirmRotation(task, WindowsRotationPlan(task, 3), copies[1].Header.RunId));
            Assert.True(next.Ok, next.Error);
            Assert.False(File.Exists(copies[1].Location));
            var end = Rotate(PlanRotation(task, 3));
            Assert.True(end.Ok, end.Error);
            Assert.Empty(end.Confirmation);
            var remaining = Assert.IsType<HelperRotation>(end.Rotation);
            Assert.False(remaining.CanRemove);
            Assert.Equal(Messages.RotationEmpty, remaining.Reason);
            Assert.DoesNotContain(remaining.Items, i => i.Candidate);
            Assert.Equal(hashes[0], Content(copies[0]));
            Assert.True(File.GetAttributes(protectedPath).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(hashes.Skip(3), copies.Skip(3).Select(Content));
            Assert.Equal(RetentionModes.None, _store.GetTask(task.Id)!.Retention.Mode);
        }
        finally
        {
            if (File.Exists(protectedPath))
            {
                File.SetAttributes(protectedPath, attributes);
            }
        }
    }

    [Fact]
    public void Protection_added_after_review_requires_a_new_choice_and_two_copies_always_remain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        var (task, copies) = RotationFixture(3);
        var hashes = copies.Select(Content).ToArray();
        var request = ConfirmRotation(task, WindowsRotationPlan(task), copies[0].Header.RunId);
        string path = copies[0].Location;
        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            Assert.False(Rotate(request).Ok);
            Assert.Equal(hashes, copies.Select(Content));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, attributes);
            }
        }
        Assert.False(Rotate(request).Ok);
        var removed = Rotate(ConfirmRotation(task, WindowsRotationPlan(task), copies[0].Header.RunId));
        Assert.True(removed.Ok, removed.Error);
        Assert.False(File.Exists(path));
        var end = Rotate(PlanRotation(task));
        Assert.True(end.Ok, end.Error);
        Assert.Empty(end.Confirmation);
        var review = Assert.IsType<HelperRotation>(end.Rotation);
        Assert.False(review.CanRemove);
        Assert.Equal(2, review.Items.Count);
        Assert.All(review.Items, i => Assert.Equal(Messages.RotationLatest, i.Reason));
        Assert.Equal(hashes.Skip(1), copies.Skip(1).Select(Content));
    }

    [Theory]
    [InlineData("no-confirmation")]
    [InlineData("missing-ticket")]
    [InlineData("cancel")]
    [InlineData("another-session")]
    [InlineData("restart")]
    [InlineData("revoke")]
    [InlineData("expired")]
    [InlineData("new-review")]
    [InlineData("latest")]
    [InlineData("previous")]
    [InlineData("changed-count")]
    [InlineData("run-started")]
    [InlineData("busy")]
    public void Only_the_reviewed_choice_in_the_current_session_can_be_confirmed(string change)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        var (task, copies) = RotationFixture(3);
        var hashes = copies.Select(Content).ToArray();
        var plan = WindowsRotationPlan(task);
        var request = ConfirmRotation(task, plan, copies[0].Header.RunId);
        string session = "pipe/1/admin";
        switch (change)
        {
            case "no-confirmation": request.Confirmed = false; break;
            case "missing-ticket": request.Confirmation = ""; break;
            case "cancel":
                Assert.True(Rotate(new HelperRequest
                {
                    Action = "rotation-cancel", TaskId = task.Id, Confirmation = plan.Confirmation,
                }).Ok);
                Assert.Equal((RunLogLevel.Info, Messages.RotationCanceled), _log.Lines[^1]);
                break;
            case "another-session": session = "pipe/2/admin"; break;
            case "restart": _coordinator = Open(); break;
            case "revoke":
                Assert.True(Call(new HelperRequest
                {
                    Action = "revoke", ConnectionId = task.Sources.Single().SnapshotGrantId!,
                }).Ok);
                break;
            case "expired": _time.Current += TimeSpan.FromMinutes(5); break;
            case "new-review": Assert.NotEqual(plan.Confirmation, WindowsRotationPlan(task).Confirmation); break;
            case "latest": request.RunId = copies[^1].Header.RunId; break;
            case "previous": request.RunId = copies[^2].Header.RunId; break;
            case "changed-count": request.KeepFull = 3; break;
            case "run-started": _generation++; break;
            case "busy": _generation = -1; break;
        }
        var refusal = Rotate(request, session);
        Assert.False(refusal.Ok);
        if (change == "busy")
        {
            Assert.Equal(Messages.HelperBusy, refusal.Error);
            _generation = 0;
        }
        if (change is not ("missing-ticket" or "another-session"))
        {
            Assert.False(Rotate(ConfirmRotation(task, plan, copies[0].Header.RunId)).Ok);
        }
        Assert.Equal(hashes, copies.Select(Content));
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("access")]
    [InlineData("expired")]
    [InlineData("partial")]
    [InlineData("split-7z")]
    [InlineData("root-manifest")]
    public void Changes_during_the_final_check_stop_removal_and_consume_the_ticket(string change)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        var (task, copies) = RotationFixture(3);
        var hashes = copies.Select(Content).ToArray();
        var request = ConfirmRotation(task, WindowsRotationPlan(task), copies[0].Header.RunId);
        string? extra = change switch
        {
            "partial" => copies[0].Location + ".partial",
            "split-7z" => Path.Combine(Destination, "other.7z.001"),
            "root-manifest" => Path.Combine(Destination, SetManifest.FileName),
            _ => null,
        };
        var before = _time.Current;
        bool reachedCommit = false;
        var result = Rotate(request, commit: apply =>
        {
            switch (change)
            {
                case "queue": _generation++; break;
                case "access": _allowed = false; break;
                case "expired": _time.Current += TimeSpan.FromMinutes(5); break;
                default: File.WriteAllBytes(extra!, [1]); break;
            }
            reachedCommit = true;
            apply();
        });
        Assert.True(reachedCommit, result.Error);
        Assert.False(result.Ok);
        Assert.Equal(change == "queue" ? Messages.HelperBusy : Messages.RotationExpired, result.Error);
        _generation = 0;
        _allowed = true;
        _time.Current = before;
        if (extra is not null)
        {
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(extra));
            File.Delete(extra);
        }
        Assert.False(Rotate(request).Ok);
        Assert.Equal(hashes, copies.Select(Content));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public void Replacing_the_selected_or_retained_archive_invalidates_the_review(int index, bool sameBytes)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        var (task, copies) = RotationFixture(3);
        var expected = copies.Select(Content).ToArray();
        var request = ConfirmRotation(task, WindowsRotationPlan(task), copies[0].Header.RunId);
        string path = copies[index].Location;
        var written = File.GetLastWriteTimeUtc(path);
        if (sameBytes)
        {
            // Keep the original file alive outside the destination to prevent NTFS ID reuse.
            string previous = _temp.Combine("previous.zip");
            File.Move(path, previous);
            File.Copy(previous, path);
        }
        else
        {
            byte[] bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(path, bytes);
            string changed = Content(copies[index]);
            Assert.NotEqual(expected[index], changed);
            expected[index] = changed;
        }
        File.SetLastWriteTimeUtc(path, written);
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal(expected, copies.Select(Content));
        Assert.False(Rotate(request).Ok);
        Assert.Equal(expected, copies.Select(Content));
    }
}
