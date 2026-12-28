using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ApplicationReceiptRestoreTests(ServiceFixture service)
{
    private const UnixFileMode Closed = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    [Fact]
    public async Task Only_the_selected_verified_date_is_written_after_all_files_and_dumps_pass()
    {
        var lab = new ApplicationLab();
        var template = await ApplicationServiceTests.CreateTemplate(service, lab);
        var task = (await Send(template with { Accept = (await Send(template)).PlanId })).Task!;
        var source = task.Destinations[0];
        string first = await Capture("one"), second = await Capture("two");
        string firstDigest = await Receipt(first), secondDigest = await Receipt(second);
        Assert.NotEqual(firstDigest, secondDigest);
        Directory.Move(lab.Root, lab.Root + "-offline");
        string folder = source.Path;
        var set = Assert.Single(SetCatalog.Scan(folder, task.Id), s => s.Header.RunId == first);
        string target = TestPlace.NewFolder("restore-receipt");
        File.SetUnixFileMode(target, Closed);
        string[] start = ["restore", "start", "--from", folder, "--set", first, "--to", target, "--manifest-sha256"];
        Assert.Equal(1, await Commands.RunAsync([.. start, "not-a-digest"]));
        Assert.Equal(1, await Commands.RunAsync([.. start, firstDigest, "--existing", "overwrite"]));
        Assert.Equal(1, await Commands.RunAsync([.. start, firstDigest, "--dumps-to", target]));
        var invalid = new RestoreStartRequest { Folder = folder, Location = set.Location, SetRunId = first, TargetFolder = target };
        await Invalid(invalid);
        invalid.ManifestSha256 = firstDigest;
        await Invalid(invalid, PipeProtocol.Methods.RestoreStart);
        invalid.Destination = new TaskDestination();
        await Invalid(invalid);
        invalid.Destination = null;
        File.SetUnixFileMode(target, Closed | UnixFileMode.GroupRead);
        await Invalid(invalid);
        File.SetUnixFileMode(target, Closed);
        invalid.TargetFolder = Directory.CreateSymbolicLink(target + "-alias", target).FullName;
        await Invalid(invalid);
        invalid.TargetFolder = Directory.CreateDirectory(Path.Combine(folder, "nested"), Closed).FullName;
        await Invalid(invalid);
        string sentinel = Path.Combine(target, "existing");
        File.WriteAllText(sentinel, "keep");
        Assert.Equal(1, await Commands.RunAsync([.. start, firstDigest]));
        Assert.Equal(sentinel, Assert.Single(Directory.GetFileSystemEntries(target)));
        Assert.Equal("keep", File.ReadAllText(sentinel));
        File.Delete(sentinel);

        await Reject(secondDigest);
        string manifest = Path.Combine(set.Location, SetManifest.FileName);
        string data = Assert.Single(Directory.GetFiles(set.Location, "revision.txt", SearchOption.AllDirectories));
        foreach (string file in new[] { manifest, data }.Concat(set.Header.Databases.Select(db => Path.Combine(set.Location, db.File!))))
        {
            byte[] original = File.ReadAllBytes(file);
            File.AppendAllText(file, " ");
            await Reject(firstDigest);
            File.WriteAllBytes(file, original);
        }

        // Even a link to the correct bytes must be refused. A link to a manifest must also be ignored at discovery.
        File.Move(data, data + "-moved");
        File.CreateSymbolicLink(data, data + "-moved");
        await Reject(firstDigest);
        File.Delete(data);
        File.Move(data + "-moved", data);
        string alias = Directory.CreateDirectory(Path.Combine(folder, "alias")).FullName;
        File.CreateSymbolicLink(Path.Combine(alias, SetManifest.FileName), manifest);
        Assert.Equal(0, await Commands.RunAsync([.. start, firstDigest.ToLowerInvariant()]));
        CheckFiles("one");
        target = TestPlace.NewFolder("restore-another-date");
        File.SetUnixFileMode(target, Closed);
        Assert.Equal(0, await Commands.RunAsync(["restore", "start", "--from", folder, "--set", second, "--to", target,
            "--manifest-sha256", secondDigest]));
        CheckFiles("two");

        async Task<string> Capture(string revision)
        {
            File.WriteAllText(Path.Combine(lab.Media, "revision.txt"), revision);
            var run = await service.RunAsync(task.Id);
            Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage);
            return run.RunId;
        }

        async Task<string> Receipt(string id) => (await Send(new("receipt", task.Id, task.Revision)
        {
            SetRunId = id, DestinationId = source.Id,
        })).ManifestSha256!;

        async Task Invalid(RestoreStartRequest request, string method = PipeProtocol.Methods.RestoreApplication)
        {
            var error = await Assert.ThrowsAsync<ServiceRequestException>(() => service.RequestAsync(method, request,
                IpcJsonContext.Default.RestoreStartRequest, IpcJsonContext.Default.RestoreStartResult));
            Assert.Equal(PipeProtocol.Errors.Invalid, error.Code);
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }

        async Task Reject(string digest)
        {
            Assert.Equal(1, await Commands.RunAsync([.. start, digest]));
            Assert.Empty(Directory.GetFileSystemEntries(target));
            var status = await service.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance,
                IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.RestoreStatusResult);
            Assert.Equal(Messages.RestoreReceiptMismatch, status.Result?.ErrorMessage);
            string directory = Path.Combine(DataFolders.RunLogs, "applications");
            Assert.StartsWith(directory + "/", status.LogFile!, StringComparison.Ordinal);
            Assert.Equal(Closed, File.GetUnixFileMode(directory));
        }

        void CheckFiles(string text)
        {
            string revision = Assert.Single(Directory.GetFiles(target, "revision.txt", SearchOption.AllDirectories));
            Assert.Equal(text, File.ReadAllText(revision));
            Assert.Equal(2, Directory.GetFiles(target, "*.sql", SearchOption.AllDirectories).Length);
        }
    }

    private Task<ApplicationResponse> Send(ApplicationRequest request) =>
        service.RequestAsync(ApplicationRequest.Method, request, ApplicationJson.Default.ApplicationRequest,
            ApplicationJson.Default.ApplicationResponse);
}
