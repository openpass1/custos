extern alias SshHelper;

using System.Security.Cryptography;
using System.Text;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Databases = SshHelper::Custos.Helper.SnapshotDatabases;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Scope = SshHelper::Custos.Core.Remote.SnapshotScope;

namespace Custos.Linux.Tests;

/// <summary>Export the lab's shop database for the shell test to import on a fresh server.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperGrantLabTests
{
    [Fact]
    public async Task Only_a_verified_Helper_2_dump_is_saved_for_the_grant_restore()
    {
        const string lab = "/run/custos-grants";
        string engine = Environment.GetEnvironmentVariable("CUSTOS_HELPER_GRANTS_LAB") ?? "";
        Assert.SkipUnless(engine is DbEngines.MySql or DbEngines.MariaDb, "Only in the disposable grants lab.");
        Assert.True(TestPlace.IsRoot && !TestPlace.Installed && File.Exists("/.dockerenv"));
        Assert.True(Native.Stat(lab) is { Uid: 0, Mode: 0x41c0 }); // directory, 0700
        Assert.True(File.Exists(lab + "/backup.ready"));

        var token = TestContext.Current.CancellationToken;
        var scope = new Scope(["/srv/data"], [], engine, 3306, ["shop"]);
        string id = Assert.Single(Databases.Resolve(scope, token));
        var policy = new Policy("/srv", "/srv/data", "ext4", "test-origin", 16, 45) { Scope = scope, DatabaseIds = [id] };
        byte[] pin = SnapshotWire.DatabasePin(SHA256.HashData("shop-test-grant"u8), id);
        using var wire = new MemoryStream();
        await Databases.ExportAsync(policy, pin, id, (bytes, _) => wire.Write(bytes), token);
        byte[] sql = HelperDatabaseLabTests.Read(wire.ToArray(), pin, committed: true);
        Assert.NotEmpty(sql);
        // This fixture contains only two tables. Keep the dump out of assertion messages.
        string text = Encoding.UTF8.GetString(sql);
        Assert.False(text.Contains("CREATE USER", StringComparison.OrdinalIgnoreCase)
            || text.Contains("GRANT ", StringComparison.OrdinalIgnoreCase), "Unexpected account or grant in the shop dump.");

        await using var output = new FileStream(lab + "/helper2.sql", new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        await output.WriteAsync(sql, token);
    }
}
