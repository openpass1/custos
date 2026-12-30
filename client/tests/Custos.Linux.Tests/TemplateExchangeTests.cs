using System.Globalization;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Linux.Tests;

/// <summary>One process per participant, then another clean installation for each recovery.
/// See tools/ci-template-exchange.sh. No service state is carried across processes.</summary>
public sealed partial class TemplateExchangeTests
{
    private static readonly IpcJsonContext Json = IpcJsonContext.Default;

    private static string Root => Required("CUSTOS_EXCHANGE_ROOT");
    private static string PublisherFile => Path.Combine(Root, "publisher.txt");
    private static string Package(int version) =>
        Path.Combine(Root, "v" + version.ToString(CultureInfo.InvariantCulture) + ".custos-template");

    private static string Receipt(string user, int version, string store) =>
        Path.Combine(Root, user + "-" + version.ToString(CultureInfo.InvariantCulture) + "-" + store + ".custos-receipt");

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);

    [Fact]
    public async Task Share_rules_then_recover_each_local_and_sftp_copy_without_the_original_installation()
    {
        string? role = Environment.GetEnvironmentVariable("CUSTOS_EXCHANGE_LAB");
        Assert.SkipUnless(role is "author" or "install" or "restore", "Needs the isolated template exchange lab.");
        Assert.False(TestPlace.Installed);
        Assert.True(Path.IsPathFullyQualified(Root));
        Assert.Equal("/tmp", Path.GetDirectoryName(Root));
        Assert.StartsWith("custos-exchange.", Path.GetFileName(Root), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(Root, "lab")));
        Assert.False(Directory.Exists(TestPlace.Data));
        if (role == "author")
        {
            await PublishAsync(TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(TestPlace.Data));
            return;
        }

        string user = Required("CUSTOS_EXCHANGE_USER");
        Assert.True(user is "north" or "south");
        string previous = Path.Combine(Root, user + "-previous");
        if (File.Exists(previous))
        {
            Assert.False(Directory.Exists(File.ReadAllText(previous)));
        }
        // The application, database, service key, socket, and author key are never under Root.
        File.WriteAllText(previous, TestPlace.Root);
        await WorkspaceAccessIpcTests.WithAgentAsync("1", async (client, _, admin, token) =>
        {
            Assert.True(admin);
            var snapshot = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
                Json.EmptyRequest, Json.AgentSnapshot, token);
            Assert.Empty(snapshot.Tasks);
            Assert.Empty(snapshot.Credentials);
            var local = new TaskDestination { Kind = DestinationKinds.Local, Path = Path.Combine(Root, user + "-local") };
            if (role == "install")
            {
                await InstallAsync(client, user, local, await SftpAsync(client, user, token), token);
                return;
            }

            Assert.False(File.Exists(Package(1)) || File.Exists(Package(2)) || File.Exists(PublisherFile));
            string store = Required("CUSTOS_EXCHANGE_STORE");
            Assert.True(store is "local" or "sftp");
            int version = int.Parse(Required("CUSTOS_EXCHANGE_VERSION"), CultureInfo.InvariantCulture);
            Assert.InRange(version, 1, 2);
            var source = store == "local" ? local : await SftpAsync(client, user, token);
            await RestoreAsync(client, user, version, store, source, token);
            var after = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance,
                Json.EmptyRequest, Json.AgentSnapshot, token);
            Assert.Empty(after.Tasks);
            File.WriteAllText(Receipt(user, version, store) + ".ok", "verified");
        }, serviceVersion: "2.0.0");
    }

    private static async Task<TaskDestination> SftpAsync(ServiceClient client, string user, CancellationToken token)
    {
        // A fresh local credential. Neither template carries a server, a path or a key.
        string account = Required("CUSTOS_EXCHANGE_ACCOUNT");
        string key = File.ReadAllText(Path.Combine(Root, user + "-key"));
        var result = await client.RequestAsync(PipeProtocol.Methods.CredentialSave,
            new CredentialInput { Credential = new Credential { Kind = CredentialKinds.Sftp, User = account }, Password = key },
            Json.CredentialInput, Json.CredentialSaveResult, token);
        return new TaskDestination
        {
            Kind = DestinationKinds.Sftp,
            Host = "127.0.0.1",
            Port = int.Parse(Required("CUSTOS_EXCHANGE_PORT"), CultureInfo.InvariantCulture),
            ServerFingerprint = Required("CUSTOS_EXCHANGE_FINGERPRINT"),
            CredentialId = result.Credential.Id,
            Path = Path.Combine(Root, user + "-sftp"),
        };
    }
}
