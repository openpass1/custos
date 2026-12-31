using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed partial class HelperWorkspaceTests
{
    [Fact]
    public void Moving_a_snapshot_task_requires_new_keys_and_local_approval_on_the_receiver()
    {
        _workspace = null;
        using var receiver = new HelperWorkspaceTests { _workspace = null };
        var old = Connected();
        var first = Preview(this, old);
        Assert.False(receiver.Call(new HelperRequest { Action = "save", Confirmation = first.Confirmation }).Ok);
        var original = Save(this, first);
        Assert.False(TemplateAuthor.SupportsTask(original));
        var blocked = Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(original, "Plan", [0], [], false));
        Assert.Equal("unsupported_task", blocked.Code);
        Assert.Throws<ConfigException>(() => _store.GetExportSelection([original.Id], false));
        Assert.Empty(receiver._store.GetCredentials());
        Assert.Empty(receiver.Call(new HelperRequest { Action = "list" }).Connections);
        Assert.False(receiver.Call(new HelperRequest { Action = "plan", ConnectionId = old.Id, Task = original }).Ok);

        var fresh = receiver.Connected();
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.NotEqual(old.CredentialId, fresh.CredentialId);
        // Compare the public key bytes, ignoring the different grant comments.
        Assert.NotEqual(_store.GetCredential(old.CredentialId)!.PublicKey!.Split(' ')[1],
            receiver._store.GetCredential(fresh.CredentialId)!.PublicKey!.Split(' ')[1]);
        Assert.False(receiver.Call(new HelperRequest { Action = "plan", ConnectionId = fresh.Id, Task = original }).Ok);
        var next = Preview(receiver, fresh);
        Assert.Empty(receiver._store.GetTasks());
        var saved = Save(receiver, next);
        Assert.NotEqual(original.Id, saved.Id);
        Assert.Equal(receiver.Destination, Assert.Single(saved.Destinations).Path);
        Assert.Equal(fresh.Id, Assert.Single(saved.Sources).SnapshotGrantId);
        var entry = receiver.Entry(saved);
        entry.Trigger = RunTriggers.Manual;
        Assert.True(Call(new HelperRequest { Action = "revoke", ConnectionId = old.Id }).Ok);
        receiver._store.Load();
        Assert.True(receiver.Open().CanStart(saved, entry));

        static HelperResult Preview(HelperWorkspaceTests host, HelperConnection connection)
        {
            var task = connection.CreateDraft("Site");
            task.Destinations.Add(new TaskDestination { Path = host.Destination });
            var result = host.Call(new HelperRequest { Action = "plan", ConnectionId = connection.Id, Task = task });
            Assert.True(result.Ok, result.Error);
            return result;
        }

        static TaskDefinition Save(HelperWorkspaceTests host, HelperResult preview)
        {
            var result = host.Call(new HelperRequest { Action = "save", Confirmation = preview.Confirmation });
            Assert.True(result.Ok, result.Error);
            return Assert.IsType<TaskDefinition>(result.Task);
        }
    }
}
