using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Mac.Gui;

namespace Custos.Mac.Tests;

public sealed class DatabaseAccountTests
{
    [Fact]
    public async Task A_retry_only_writes_accounts_that_are_still_pending_and_used()
    {
        var accounts = new DatabaseAccounts();
        string first = accounts.Stage("one", "fixture");
        string second = accounts.Stage("two", string.Empty);
        string removed = accounts.Stage("unused", "removed");
        var servers = new List<TaskDatabaseServer> { new() { CredentialId = first }, new() { CredentialId = second } };
        var attempts = new List<string>();
        Task<CredentialSaveResult> Save(CredentialInput input)
        {
            attempts.Add(input.Credential.Id);
            Assert.Equal(CredentialKinds.Db, input.Credential.Kind);
            if (input.Credential.Id == second && attempts.Count == 2)
            {
                throw new IOException("offline");
            }
            return Task.FromResult(new CredentialSaveResult { Credential = input.Credential });
        }

        await Assert.ThrowsAsync<IOException>(() => accounts.SaveAsync(servers, Save));
        Assert.Null(accounts.Find(removed));
        Assert.Null(accounts.Find(first)!.Password);
        Assert.Equal(string.Empty, accounts.Find(second)!.Password);
        await accounts.SaveAsync(servers, Save);
        // TaskSave may have failed after both CredentialSave calls succeeded.
        await accounts.SaveAsync(servers, Save);
        Assert.Equal([first, second, second], attempts);
        Assert.Null(accounts.Find(second)!.Password);
    }

    [Fact]
    public void Removing_a_connection_or_cancelling_the_editor_discards_its_password()
    {
        var accounts = new DatabaseAccounts();
        string id = accounts.Stage("user", "fixture");
        var item = accounts.Find(id)!;
        Assert.True(item.Credential.HasSecret);
        accounts.Clear();
        Assert.Null(item.Password);
        Assert.Null(accounts.Find(id));
    }
}
