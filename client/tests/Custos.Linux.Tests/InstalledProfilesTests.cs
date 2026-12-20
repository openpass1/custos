using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

public sealed class InstalledProfilesTests
{
    private const string Id = "my-office";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static string DirectoryPath()
    {
        string path = TestPlace.NewFolder("profiles");
        File.SetUnixFileMode(path, Private | UnixFileMode.UserExecute);
        return path;
    }

    private static ProfileRequest Request(ECDsa key, int revision = 1, string id = Id, string name = "Office")
    {
        string source = ProfileReaderTests.Example().Replace("office-example", id, StringComparison.Ordinal)
            .Replace("Office example", name, StringComparison.Ordinal)
            .Replace("\"revision\": 1", FormattableString.Invariant($"\"revision\": {revision}"), StringComparison.Ordinal);
        return new("install", Package: SignedProfileTests.Sign(key, Encoding.UTF8.GetBytes(source)),
            Trust: Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())));
    }

    private static ProfileRequest Review(InstalledProfiles store, ProfileRequest request)
    {
        var preview = store.Handle(request, TestContext.Current.CancellationToken);
        Assert.Equal("preview", preview.State);
        Assert.True(ApplicationRequest.ValidDigest(preview.Approval));
        return request with { Accept = preview.Approval };
    }

    [Fact]
    public void Trust_is_explicit_scoped_to_an_id_and_cannot_be_substituted_after_inspection()
    {
        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string directory = DirectoryPath();
        var store = new InstalledProfiles(directory);
        var original = Request(author);
        var untrusted = Request(stranger);
        Assert.Equal("untrusted_publisher", store.Handle(untrusted with { Trust = original.Trust }, TestContext.Current.CancellationToken).Error);
        var reviewed = Review(store, original);
        Assert.Equal("approval_changed", store.Handle(untrusted with { Accept = reviewed.Accept }, TestContext.Current.CancellationToken).Error);
        Assert.Equal("approval_changed", store.Handle(Request(author, id: "another") with { Accept = reviewed.Accept }, TestContext.Current.CancellationToken).Error);
        Assert.Equal("approval_changed", store.Handle(Request(author, name: "Changed") with { Accept = reviewed.Accept }, TestContext.Current.CancellationToken).Error);
        Assert.Empty(Directory.GetFileSystemEntries(directory));
        Assert.Empty(store.Handle(new("list"), TestContext.Current.CancellationToken).Items!);
        Assert.Null(store.Resolve(Id, null));

        var installed = store.Handle(reviewed, TestContext.Current.CancellationToken);
        Assert.Equal("installed", installed.State);
        var entry = Assert.Single(installed.Items!);
        var expected = new ProfilePin(entry.Revision, entry.Sha256) { Publisher = entry.Publisher };
        Assert.Equal(expected, store.Resolve(Id, null)?.Pin);
        Assert.Null(store.Resolve(Id, expected with { Publisher = null }));
        Assert.Null(store.Resolve(Id, expected with { Publisher = untrusted.Trust }));
        Assert.Null(store.Resolve(Id, expected with { Revision = 2 }));
        Assert.Null(store.Resolve(Id, expected with { Sha256 = new string('B', 64) }));
        Assert.Equal("unchanged", store.Handle(Request(author), TestContext.Current.CancellationToken).State);
        Assert.Equal("revision_conflict", store.Handle(Request(author, name: "Changed"), TestContext.Current.CancellationToken).Error);
        Assert.Equal("publisher_changed", store.Handle(Request(stranger, 2), TestContext.Current.CancellationToken).Error);
        Assert.Equal("installed", store.Handle(Review(store, Request(stranger, id: "another")), TestContext.Current.CancellationToken).State);
        Assert.Equal(2, new InstalledProfiles(directory).Handle(new("list"), TestContext.Current.CancellationToken).Items!.Length);
    }

    [Fact]
    public void Competing_updates_are_bound_to_previous_content_and_old_revisions_remain_available()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string directory = DirectoryPath();
        var store = new InstalledProfiles(directory);
        var first = store.Handle(Review(store, Request(key)), TestContext.Current.CancellationToken);
        var original = store.Resolve(Id, null)!.Pin;
        var next = Review(store, Request(key, 2));
        var pending = Review(store, Request(key, 3));
        Assert.Equal("installed", store.Handle(next, TestContext.Current.CancellationToken).State);
        Assert.Equal("approval_changed", store.Handle(pending, TestContext.Current.CancellationToken).Error);
        Assert.Equal("revision_conflict", store.Handle(Request(key), TestContext.Current.CancellationToken).Error);
        Assert.Equal("not_found", store.Handle(new("show", Id, 3), TestContext.Current.CancellationToken).Error);
        Assert.Equal(2, store.Resolve(Id, null)?.Revision);
        Assert.Equal(original, store.Resolve(Id, original)?.Pin);
        Assert.Equal(first.Source, store.Handle(new("show", Id, 1), TestContext.Current.CancellationToken).Source);
        var third = Review(store, Request(key, 3));
        Assert.NotEqual(third.Accept, pending.Accept);
        var reloaded = new InstalledProfiles(directory);
        Assert.Equal("installed", reloaded.Handle(third, TestContext.Current.CancellationToken).State);
        Assert.Equal(3, store.Resolve(Id, null)?.Revision);
        Assert.Equal(3, Assert.Single(store.Active(out bool incomplete)).Revision);
        Assert.False(incomplete);
        Assert.Equal([3, 2, 1], store.Handle(new("list"), TestContext.Current.CancellationToken).Items!.Select(i => i.Revision));
        var read = store.Handle(new("show", Id, 1), TestContext.Current.CancellationToken);
        read.Source![0] = 0;
        Assert.Equal(first.Source, store.Handle(new("show", Id, 1), TestContext.Current.CancellationToken).Source);
    }

    [Fact]
    public void Corrupt_or_replaced_catalog_is_not_used_and_cannot_be_overwritten_by_install()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string directory = DirectoryPath();
        var store = new InstalledProfiles(directory);
        Assert.Equal("installed", store.Handle(Review(store, Request(key)), TestContext.Current.CancellationToken).State);
        var pending = Review(store, Request(key, 2));
        var pin = store.Resolve(Id, null)!.Pin;
        string file = Assert.Single(Directory.GetFiles(directory));
        Assert.Equal(Private, File.GetUnixFileMode(file));
        byte[] intact = File.ReadAllBytes(file);
        Assert.DoesNotContain(Id, Encoding.UTF8.GetString(intact), StringComparison.Ordinal);
        File.SetUnixFileMode(file, Private | UnixFileMode.OtherRead);
        Blocked();
        File.SetUnixFileMode(file, Private);
        byte[] corrupt = [.. intact];
        corrupt[^1] ^= 1;
        File.WriteAllBytes(file, corrupt);
        Blocked();
        Assert.Equal(corrupt, File.ReadAllBytes(file));
        File.WriteAllBytes(file, intact);
        Assert.Equal(pin, store.Resolve(Id, pin)?.Pin);
        string other = Path.Combine(directory, "copy");
        File.Move(file, other);
        File.CreateSymbolicLink(file, other);
        Blocked();
        Assert.Equal(intact, File.ReadAllBytes(other));
        Assert.NotNull(ProfileCatalog.Find("wordpress"));

        void Blocked()
        {
            Assert.Null(store.Resolve(Id, pin));
            Assert.Empty(store.Active(out bool incomplete));
            Assert.True(incomplete);
            Assert.Equal("profile_storage", store.Handle(pending, TestContext.Current.CancellationToken).Error);
            Assert.Equal("profile_storage", store.Handle(new("show", Id), TestContext.Current.CancellationToken).Error);
        }
    }

    [Fact]
    public void Cancelled_update_preserves_the_original_file()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string directory = DirectoryPath();
        var store = new InstalledProfiles(directory);
        Assert.Equal("installed", store.Handle(Review(store, Request(key)), TestContext.Current.CancellationToken).State);
        string file = Assert.Single(Directory.GetFiles(directory));
        byte[] before = File.ReadAllBytes(file);
        var pending = Review(store, Request(key, 2));
        Assert.Throws<OperationCanceledException>(() => store.Handle(pending, new CancellationToken(canceled: true)));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(1, store.Resolve(Id, null)?.Revision);
    }

    [Fact]
    public void Unknown_fields_and_mixed_actions_cannot_reach_the_installer()
    {
        var type = ProfileJson.Default.ProfileRequest;
        foreach (string field in new[] { "destination", "action", "command", "sql", "path", "url", "remote", "profile" })
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize($$"""{"action":"list","{{field}}":"ignore"}""", type));
        }
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var install = Request(signer);
        foreach (var request in new ProfileRequest[]
        {
            new("show", "../escape"), new("list", Id), new("show", Id, 0), new("delete", Id),
            install with { Id = Id }, install with { Revision = 1 }, install with { Accept = "" },
            install with { Package = new byte[SignedProfile.MaxBytes + 1] }, install with { Trust = null },
            install with { Action = "list" }, install with { Action = "show", Id = Id },
        })
        {
            Assert.False(request.IsValid());
            Assert.Equal("invalid_request", new InstalledProfiles(DirectoryPath()).Handle(request, TestContext.Current.CancellationToken).Error);
        }
    }
}

[Collection(ServiceGroup.Name)]
public sealed class ProfileManagementServiceTests(ServiceFixture service)
{
    [Fact]
    public async Task Only_local_administrators_can_manage_profiles_and_unknown_ids_never_plan()
    {
        Task<ProfileResponse> Send(ProfileRequest request) =>
            service.RequestAsync(ProfileRequest.Method, request, ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse);
        if (!service.Hello.IsAdmin)
        {
            foreach (var request in new ProfileRequest[] { new("list"), new("show", "not-installed"), new("install", Package: [1]) })
            {
                var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(request));
                Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            }
            return;
        }
        Assert.Equal("listed", (await Send(new("list"))).State);
        Assert.Equal("invalid_request", (await Send(new("install", Package: [1]))).Error);
        Assert.Equal("not_found", (await Send(new("show", "not-installed"))).Error);
        var template = await ApplicationServiceTests.CreateTemplate(service, new ApplicationLab());
        var plan = template with { Kind = "not-installed", Remote = false };
        Assert.False((plan with { Destination = "/tmp/injected" }).ValidOptions());
        Assert.False((plan with { Remote = true }).ValidOptions());
        var failure = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            service.RequestAsync(ApplicationRequest.Method, plan, ApplicationJson.Default.ApplicationRequest,
                ApplicationJson.Default.ApplicationResponse));
        Assert.Equal(PipeProtocol.Errors.Invalid, failure.Code);
    }
}
