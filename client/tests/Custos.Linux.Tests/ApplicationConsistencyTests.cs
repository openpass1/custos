using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ApplicationConsistencyTests(ServiceFixture service)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WordPress_rejects_replaced_or_new_attachments_before_publication_then_accepts_a_quiet_retry(bool addFile)
    {
        var lab = new ApplicationLab();
        var request = await ApplicationServiceTests.CreateTemplate(service, lab);
        var template = Assert.Single((await service.SnapshotAsync()).Tasks, t => t.Id == request.TaskId);
        string bin = Assert.Single(template.DbServers).BinDir;
        string attachment = Path.Combine(lab.Media, "attachment.txt");
        string row = Path.Combine(bin, "revision");
        File.WriteAllText(attachment, "v1");
        File.WriteAllText(row, "v1");
        Directory.CreateSymbolicLink(Path.Combine(bin, "uploads"), lab.Media);

        File.WriteAllText(Path.Combine(bin, "change"), addFile ? "add" : "replace");
        InstallExporter(bin);

        var task = (await Send(request with { Accept = (await Send(request)).PlanId })).Task!;
        var live = await service.RunAsync(task.Id);
        Assert.Equal("v2", File.ReadAllText(row));
        Assert.Equal("v2", File.ReadAllText(addFile ? Path.Combine(lab.Media, "new.txt") : attachment));
        Assert.Equal(RunStatuses.Error, live.Status);
        Assert.Empty(ApplicationVault.Read(task)!.Receipts);
        Assert.All(task.Destinations, d => Assert.Empty(Directory.GetDirectories(d.Path)));

        if (addFile)
        {
            File.WriteAllText(attachment, "v2");
        }
        var quiet = await service.RunAsync(task.Id);
        Assert.True(quiet.Status == RunStatuses.Success, quiet.ErrorMessage);
        Assert.Equal((Sql("v2"), "v2"), await ReadPair(quiet.RunId, "Quiet retry"));

        static string Sql(string revision) => $"SELECT '{revision}' AS attachment_revision;";

        async Task<(string Sql, string File)> ReadPair(string runId, string phase)
        {
            var check = (await Send(new("check", task.Id, task.Revision))).Status!;
            Assert.Equal(2, check.Destinations.Count);
            var receipts = ApplicationVault.Read(task)!.Receipts;
            Assert.Equal(2, receipts.Count);
            var pairs = task.Destinations.Select(destination =>
            {
                var id = Guid.Parse(destination.Id);
                var status = Assert.Single(check.Destinations, d => d.DestinationId == id);
                Assert.Equal(Guid.Parse(runId), status.RunId);
                Assert.Equal(status.RunId, status.VerifiedRunId);
                Assert.Equal("verified", status.State);
                string set = Path.Combine(destination.Path, Assert.Single(receipts, r => r.DestinationId == id).SetName);
                if (addFile)
                {
                    Assert.Equal("v2", File.ReadAllText(Assert.Single(Directory.GetFiles(set, "new.txt", SearchOption.AllDirectories))));
                }
                string file = Assert.Single(Directory.GetFiles(set, "attachment.txt", SearchOption.AllDirectories));
                return (File.ReadLines(Path.Combine(set, "db", "mariadb", "shop.sql")).First(), File.ReadAllText(file));
            });
            var (sql, revision) = Assert.Single(pairs.Distinct());
            TestContext.Current.TestOutputHelper?.WriteLine($"{phase} on both destinations: {sql} attachment {revision}");
            return (sql, revision);
        }
    }

    // Model one committed update after the SQL snapshot but before the file read.
    // The second run has no writer. No sleeps, wall-clock resolution or real database required.
    private static void InstallExporter(string bin)
    {
        string tool = Path.Combine(bin, "mariadb-dump");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(tool, """
            #!/bin/sh
            set -eu
            cd "${0%/*}"
            for arg do
                case "$arg" in
                    shop)
                        revision=$(cat revision)
                        printf "SELECT '%s' AS attachment_revision;\n" "$revision"
                        if [ "$revision" = v1 ]; then
                            if [ "$(cat change)" = add ]; then
                                printf v2 > uploads/new.txt
                            else
                                touch -r uploads/attachment.txt original-time
                                printf v2 > uploads/attachment.txt
                                touch -r original-time uploads/attachment.txt
                            fi
                            printf v2 > revision
                        fi ;;
                    --system=users) printf 'SELECT 1;\n' ;;
                esac
            done
            printf '%s\n' '-- Dump completed on 2026-11-01 10:00:00'
            """);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private Task<ApplicationResponse> Send(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);
}
