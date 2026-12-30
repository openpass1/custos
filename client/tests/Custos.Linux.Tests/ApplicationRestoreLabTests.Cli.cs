using System.Security.Cryptography;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed partial class ApplicationRestoreLabTests
{
    private static async Task RestoreThroughCli(string site, LinuxBackupPlatform platform, CancellationToken token)
    {
        // The harness and the CLI independently check the source receipts. Keep direct engine results
        // outside the working directories used by PHP, Dovecot and the SQL loader.
        var website = RestoreVerified(site, "shop", TestPlace.NewFolder("verified-site"), platform, token);
        var mailbox = RestoreVerified("dovecot", "mail", TestPlace.NewFolder("verified-mail"), platform, token);
        Assert.NotEqual(website.Header.RunId, mailbox.Header.RunId);

        await using var agent = new ServiceFixture();
        await agent.InitializeAsync();
        Assert.True(agent.Hello.IsAdmin);
        await CheckCleanAgent();
        await Transfer(website, ["site"], mailbox.Header.RunId);
        await Transfer(mailbox, ["config", "mail"], website.Header.RunId);
        await CheckCleanAgent();

        async Task CheckCleanAgent()
        {
            var snapshot = await agent.SnapshotAsync();
            Assert.Empty(snapshot.Tasks);
            Assert.Empty(snapshot.Credentials);
            var profiles = await agent.RequestAsync(ProfileRequest.Method, new ProfileRequest("list"),
                ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse);
            Assert.Equal("listed", profiles.State);
            Assert.NotNull(profiles.Items);
            Assert.Empty(profiles.Items);
        }

        Task<RestoreStatusResult> Status() => agent.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.RestoreStatusResult);

        async Task Transfer(VerifiedRestore copy, string[] trees, string otherId)
        {
            token.ThrowIfCancellationRequested();
            string cli = Path.Combine(AppContext.BaseDirectory, "custos");
            string folder = $"/sets/{copy.Kind}";
            string target = TestPlace.NewFolder("cli");
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string digest = File.ReadAllLines($"/receipts/{copy.Kind}.receipt")[2];
            var before = await Status();
            var list = Tool.Run(cli, ["restore", "list", "--from", folder], out string output);
            Assert.Equal(0, list.ExitCode);
            // A partial scan can still succeed with diagnostics on stderr.
            Assert.True(list.Output == output.Trim(), "The clean application folder produced scan diagnostics.");
            string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.True(lines.Length == 1 && lines[0].Split(' ', 2)[0] == copy.Header.RunId,
                "The CLI must list exactly the run verified against the independent receipt.");

            (int ExitCode, string Output) Start(string id, string receipt) =>
                Tool.Run(cli, ["restore", "start", "--from", folder, "--set", id, "--to", target, "--manifest-sha256", receipt]);

            // A valid run ID from the other folder must never fall back to the only available set.
            var rejected = Start(otherId, digest);
            Assert.Equal(1, rejected.ExitCode);
            Assert.True(rejected.Output.Contains(otherId, StringComparison.Ordinal), "Expected a refusal for the other run.");
            Assert.Equal(before.JobId, (await Status()).JobId);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));

            Assert.Equal(1, Start(copy.Header.RunId, new string('0', 64)).ExitCode);
            Assert.Equal(RunStatuses.Error, (await Status()).Result?.Status);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            Assert.Equal(0, Start(copy.Header.RunId, digest).ExitCode);
            var completed = await Status();
            Assert.False(completed.Running);
            Assert.False(string.IsNullOrEmpty(completed.JobId));
            Assert.NotEqual(before.JobId, completed.JobId);
            Assert.Equal(target, completed.Target);
            Assert.Equal(copy.Header.SetName, completed.SetName);
            Assert.NotNull(completed.Result);
            CheckRestoreTotals(copy.Header, completed.Result);

            // Only CLI output reaches the worker. Never print configuration, SQL or mailbox contents on failure.
            foreach (string tree in trees)
            {
                var files = RelativeFiles(copy.Target, tree);
                Assert.NotEmpty(files);
                Assert.Equal(files, RelativeFiles(target, tree));
                foreach (string file in files)
                {
                    token.ThrowIfCancellationRequested();
                    CompareFile(Path.Combine(tree, file));
                }
            }
            foreach (var dump in copy.Header.Databases)
            {
                Assert.NotNull(dump.File);
                CompareFile(dump.File);
            }
            File.Move(Path.Combine(target, copy.DumpFile), Path.Combine(Lab, copy.Database + ".sql"));
            foreach (string tree in trees)
            {
                Directory.Move(Path.Combine(target, tree), Path.Combine(Lab, tree));
            }

            void CompareFile(string relative)
            {
                using var expected = File.OpenRead(Path.Combine(copy.Target, relative));
                using var actual = File.OpenRead(Path.Combine(target, relative));
                Assert.Equal(SHA256.HashData(expected), SHA256.HashData(actual));
            }
        }
    }

    private static string[] RelativeFiles(string root, string tree)
    {
        string folder = Path.Combine(root, tree);
        return Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal).ToArray();
    }
}
