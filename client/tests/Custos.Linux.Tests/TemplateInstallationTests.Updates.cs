using System.Security.Cryptography;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Linux.Tests;

public sealed partial class TemplateInstallationTests
{
    private sealed partial class Session
    {
        private Task<TemplateStatusResult> Status(TemplatePreviewRequest request) =>
            client.RequestAsync(PipeProtocol.Methods.TemplateStatus,
                new TemplateStatusRequest(request.Package, request.ExpectedPublisher, request.ConfigRevision),
                Json.TemplateStatusRequest, Json.TemplateStatusResult, token);

        private async Task CheckUpdates(TemplateDefinition definition, ECDsa signer, TemplatePreviewRequest original,
            AgentSnapshot installed)
        {
            var task = Assert.Single(installed.Tasks);
            var source = Assert.Single(task.Sources);
            var target = Assert.Single(task.Destinations);
            var current = original with { Bindings = new(), ConfigRevision = installed.ConfigRevision };
            byte[] tasks = TasksOnDisk();

            // Even while both disks are offline, opening the installed package must not probe or recreate them.
            Directory.Move(source.Path, source.Path + ".away");
            Directory.Move(target.Path, target.Path + ".away");
            var repeat = await Status(current);
            Assert.Equal("installed", repeat.State);
            Assert.Equal(task.Id, repeat.TaskId);
            Assert.Equal(task.Revision, repeat.TaskRevision);
            Assert.Equal(source.Id, repeat.SlotIds!["docs"]);
            Assert.Equal(1, repeat.Revision);
            Assert.Equal(1, repeat.MaxRevision);
            Assert.Null(repeat.PreviousPackage);
            Assert.Equal("installed", (await Status(Signed(definition, signer, new(), installed.ConfigRevision))).State);
            var replacement = Signed(definition with { Title = "Other content" }, signer, new(), installed.ConfigRevision);
            await Refused(() => Status(replacement), PipeProtocol.Errors.Invalid);
            var noHistory = new TemplateChangeChoice(task.Id, task.Revision, Rollback: true, AcceptChanges: true);
            await Refused(() => Preview(current with { Change = noHistory }), PipeProtocol.Errors.Invalid);
            Assert.False(Directory.Exists(target.Path));
            Directory.Move(target.Path + ".away", target.Path);
            Directory.Move(source.Path + ".away", source.Path);
            await Unchanged(installed, tasks, target.Path);

            var edited = task.Clone();
            edited.Enabled = true;
            edited.Name = "Edited locally";
            edited.Filters.Include = ["*.md"];
            edited.Filters.Exclude = ["draft-*"];
            string local = TestPlace.NewFolder("local");
            File.WriteAllText(Path.Combine(local, "local.md"), "example");
            File.WriteAllText(Path.Combine(local, "orders.csv"), "example");
            edited.Sources[0].Path = local;
            edited.Destinations[0].Path = TestPlace.NewFolder("relocated");
            // Use the ordinary desktop save, which binds an unassigned profile to this editor.
            var save = new TaskSaveRequest { Task = edited, BaseRevision = task.Revision };
            edited = (await client.RequestAsync(PipeProtocol.Methods.TaskSave, save, Json.TaskSaveRequest, Json.TaskSaveResult, token)).Task;
            Assert.True(edited.Enabled);
            Assert.False(string.IsNullOrEmpty(edited.ProfileSid));
            // A regular task edit queues its own background probe. Wait for it before checking the update.
            var before = await ServiceFixture.WaitAsync(Snapshot, s =>
                s.States.Single(t => t.TaskId == task.Id).SourceVolume is { Checking: false, Queued: false });
            tasks = TasksOnDisk();

            var next = definition with
            {
                Revision = 3,
                Sources = [new("docs", SourceKinds.Folder, false)],
                Filters = definition.Filters with { Include = ["*.csv"] },
            };
            var changedSlots = next with { Sources = [new("different", SourceKinds.Folder, false)] };
            var incompatible = Signed(changedSlots, signer, new(), before.ConfigRevision);
            Assert.Equal("incompatible", (await Status(incompatible)).State);
            var incoming = Signed(next, signer, new(), before.ConfigRevision);
            var status = await Status(incoming);
            Assert.Equal("update", status.State);
            Assert.True(status.LocalChanges);
            Assert.Equal(edited.Revision, status.TaskRevision);
            Assert.Equal("include", Assert.Single(status.Conflicts!));
            var conflict = Assert.Single(status.Rules!, rule => rule.Field == "include");
            Assert.Equal("*.txt", Assert.Single(conflict.Before));
            Assert.Equal("*.md", Assert.Single(conflict.Local));
            Assert.Equal("*.csv", Assert.Single(conflict.Incoming));

            var choice = new TemplateChangeChoice(task.Id, edited.Revision, Rollback: false, AcceptChanges: true);
            string destination = edited.Destinations[0].Path;
            Directory.Move(destination, destination + ".away");
            await Refused(() => Preview(incoming with { Change = choice }), PipeProtocol.Errors.Invalid);
            choice = choice with { ConflictChoice = "incoming" };
            await Refused(() => Preview(incoming with { Change = choice with { AcceptChanges = false } }), PipeProtocol.Errors.Invalid);
            await Refused(() => Preview(incoming with { Change = choice with { TaskRevision = task.Revision } }), PipeProtocol.Errors.Conflict);
            Assert.False(Directory.Exists(destination));
            Directory.Move(destination + ".away", destination);

            // Opening another status consumes the in-memory review. It cannot authorize a later change.
            string oldReview = await Review(incoming with { Change = choice with { ConflictChoice = "local" } }, "local.md");
            await Status(incoming);
            await Refused(() => Apply(oldReview), PipeProtocol.Errors.Conflict);
            // A client cannot substitute new bindings while updating the existing task.
            string unused = TestPlace.NewFolder("unbound");
            var substitute = new TemplateBindings
            {
                Name = "Other bindings",
                Sources = [new("docs", Path.Combine(unused, "missing"))],
                Destinations = [new() { Path = Path.Combine(unused, "target") }],
            };
            string review = await Review(incoming with { Change = choice, Bindings = substitute }, "orders.csv", destination);
            await Unchanged(before, tasks, destination);
            var updated = (await Apply(review)).Task;
            Assert.Empty(Directory.GetFileSystemEntries(unused));
            CheckLocalState(edited, updated, "*.csv", recursive: false);
            await Refused(() => Apply(review), PipeProtocol.Errors.Conflict);

            var after = await Snapshot();
            Assert.Equal(before.ConfigRevision + 1, after.ConfigRevision);
            Assert.Equal(task.Id, Assert.Single(after.Tasks).Id);
            incoming = incoming with { ConfigRevision = after.ConfigRevision };
            var accepted = await Status(incoming);
            Assert.Equal("installed", accepted.State);
            Assert.Equal(3, accepted.Revision);
            Assert.Equal(3, accepted.MaxRevision);
            Assert.NotNull(accepted.PreviousPackage);
            await Refused(() => Status(current with { ConfigRevision = after.ConfigRevision }), PipeProtocol.Errors.Invalid);

            await RollBack(signer, next, updated, incoming, current, after);
        }

        private async Task RollBack(ECDsa signer, TemplateDefinition next, TaskDefinition updated,
            TemplatePreviewRequest incoming, TemplatePreviewRequest current, AgentSnapshot after)
        {
            // Rollback uses the installed package and the exact local rules in effect before the upgrade.
            var undo = new TemplateChangeChoice(updated.Id, updated.Revision, Rollback: true, AcceptChanges: true);
            string rollback = await Review(incoming with { Change = undo }, "local.md");
            var restored = (await Apply(rollback)).Task;
            CheckLocalState(updated, restored, "*.md", recursive: true);
            var final = await Snapshot();
            Assert.Equal(after.ConfigRevision + 1, final.ConfigRevision);
            Assert.Equal(restored.Revision, Assert.Single(final.Tasks).Revision);
            byte[] tasks = TasksOnDisk();
            current = current with { ConfigRevision = final.ConfigRevision };
            var reverted = await Status(current);
            Assert.Equal("installed", reverted.State);
            Assert.Equal(1, reverted.Revision);
            Assert.Equal(3, reverted.MaxRevision);
            Assert.Null(reverted.PreviousPackage);
            undo = undo with { TaskRevision = restored.Revision };
            await Refused(() => Preview(current with { Change = undo }), PipeProtocol.Errors.Invalid);
            var downgrade = Signed(next with { Revision = 2 }, signer, new(), final.ConfigRevision);
            await Refused(() => Status(downgrade), PipeProtocol.Errors.Invalid);
            await Refused(() => Preview(downgrade with { Change = undo with { Rollback = false, ConflictChoice = "incoming" } }),
                PipeProtocol.Errors.Invalid);
            await Refused(() => Status(incoming with { ConfigRevision = final.ConfigRevision }), PipeProtocol.Errors.Invalid);
            var future = Signed(next with { Revision = 4 }, signer, new(), final.ConfigRevision);
            Assert.Equal("update", (await Status(future)).State);
            await Unchanged(final, tasks, restored.Destinations[0].Path);
        }

        private static void CheckLocalState(TaskDefinition before, TaskDefinition saved, string include, bool recursive)
        {
            Assert.Equal(before.Id, saved.Id);
            Assert.Equal(before.Revision + 1, saved.Revision);
            Assert.Equal(before.Name, saved.Name);
            Assert.Equal(before.ProfileSid, saved.ProfileSid);
            Assert.False(saved.Enabled);
            Assert.Equal(include, Assert.Single(saved.Filters.Include));
            Assert.Equal("draft-*", Assert.Single(saved.Filters.Exclude));
            var source = Assert.Single(saved.Sources);
            Assert.Equal(before.Sources[0].Id, source.Id);
            Assert.Equal(before.Sources[0].Path, source.Path);
            Assert.Equal(recursive, source.Recursive);
            var target = Assert.Single(saved.Destinations);
            Assert.Equal(before.Destinations[0].Id, target.Id);
            Assert.Equal(before.Destinations[0].Path, target.Path);
        }

        private async Task CheckMixedUpdate(TemplateDefinition template, ECDsa signer, TaskDefinition mixed, AgentSnapshot before)
        {
            var next = template with { Revision = 2, Filters = template.Filters with { Exclude = ["*.bak"] } };
            var request = Signed(next, signer, new(), before.ConfigRevision);
            var choice = new TemplateChangeChoice(mixed.Id, mixed.Revision, Rollback: false, AcceptChanges: true);
            await Refused(() => Preview(request with { Change = choice }), PipeProtocol.Errors.Invalid);
            request = request with { Change = choice with { QuiesceConfirmed = true } };
            string review = await Review(request, "invoice.txt", "db/sqlite/orders.sqlite");
            var changed = (await Apply(review)).Task;
            Assert.Equal(mixed.Id, changed.Id);
            Assert.False(changed.Enabled);
            Assert.Equal("*.bak", Assert.Single(changed.Filters.Exclude));
            var database = Assert.Single(changed.DbServers);
            Assert.Equal(mixed.DbServers[0].Id, database.Id);
            Assert.Equal(mixed.DbServers[0].DatabasePath, database.DatabasePath);
            Assert.Equal(mixed.Sources[0].Path, Assert.Single(changed.Sources).Path);
            Assert.Empty(Directory.GetFileSystemEntries(mixed.Destinations[0].Path));
        }
    }
}
