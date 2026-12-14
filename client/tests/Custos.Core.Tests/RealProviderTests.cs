using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Tests;

/// <summary>
/// Real binary exports, configured only in the isolated lab (tools/ci-native-providers.sh).
/// CUSTOS_TEST_&lt;ENGINE&gt; = bin|host|port|user|password|database[|stage[|service|directory]].
/// An optional sibling _OUTPUT names a new file to reimport with the vendor's restore tool.
/// </summary>
public sealed class RealProviderTests
{
    [Theory]
    [InlineData(DbEngines.MongoDb, ".archive")]
    [InlineData(DbEngines.Firebird, ".fbk")]
    [InlineData(DbEngines.SqlServer, ".bak")]
    [InlineData(DbEngines.Oracle, ".dmp")]
    public void One_database_survives_verified_zip_and_restore(string engine, string extension)
    {
        string key = "CUSTOS_TEST_" + engine.ToUpperInvariant();
        string? value = Environment.GetEnvironmentVariable(key);
        Assert.SkipWhen(string.IsNullOrEmpty(value), $"{key} names no test server.");
        string[] fields = value.Split('|');
        Assert.Equal(engine switch { DbEngines.Oracle => 9, DbEngines.SqlServer => 7, _ => 6 }, fields.Length);

        using var temp = new TempFolder();
        var platform = new TestPlatform();
        var log = new TestLog();
        bool firebird = engine == DbEngines.Firebird;
        var server = new TaskDatabaseServer
        {
            Engine = engine,
            BinDir = fields[0],
            Host = fields[1],
            Port = int.Parse(fields[2], CultureInfo.InvariantCulture),
            DatabasePath = firebird ? fields[5] : null,
            AllDatabases = firebird,
            Include = firebird ? [] : [fields[5]],
            BackupDirectory = fields.ElementAtOrDefault(6),
            ServiceName = fields.ElementAtOrDefault(7),
            DirectoryObject = fields.ElementAtOrDefault(8),
        };
        if (fields[3].Length > 0)
        {
            server.CredentialId = "test";
            platform.DbAccounts[server.CredentialId] = new DbAccount(fields[3], fields[4]);
        }

        string backup = temp.Combine("Backup");
        var task = new TaskDefinition
        {
            Name = "Database export",
            BackupType = BackupTypes.Full,
            Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = backup }],
            DbServers = [server],
            Vss = new VssOptions { Enabled = false },
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip },
            Verify = new VerifyOptions { EveryRuns = 1 },
        };

        using var gate = new PauseGate();
        var token = TestContext.Current.CancellationToken;
        var result = new BackupEngine(platform, new MemoryFileStateStore(), log).Run(new BackupRequest
        {
            Task = task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = DateTimeOffset.UtcNow,
            TimeZone = TimeZoneInfo.Utc,
        }, gate, token);

        Assert.True(result.Status == RunStatuses.Success, string.Join(Environment.NewLine, log.Lines.Select(l => l.Message)));
        Assert.True(Assert.Single(result.Databases).Ok);
        var access = new ArchiveAccess(platform.Archives, null);
        var sets = SetCatalog.Scan(backup, task.Id, access);
        var set = Assert.Single(sets);
        var database = Assert.Single(set.Header.Databases);
        Assert.Equal(engine, database.Engine);
        Assert.True(database.Ok);
        Assert.NotNull(database.File);
        Assert.EndsWith(extension, database.File, StringComparison.Ordinal);
        Assert.True(database.Bytes > 0);
        string target = temp.Combine("Restored");
        var restore = new RestoreEngine(log).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = target, Access = access, Existing = RestoreExisting.Overwrite,
        }, token);
        Assert.True(restore.Status == RunStatuses.Success, string.Join(Environment.NewLine, log.Lines.Select(l => l.Message)));
        string path = Path.Combine(target, database.File);
        using var input = File.OpenRead(path);
        Assert.Equal(database.Bytes, input.Length);
        Assert.Equal(database.Sha256, Convert.ToHexString(SHA256.HashData(input)), ignoreCase: true);
        if (Environment.GetEnvironmentVariable(key + "_OUTPUT") is { Length: > 0 } output)
        {
            File.Copy(path, output, overwrite: false);
        }
    }
}
