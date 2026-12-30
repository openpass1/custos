using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Cloud;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class MonitorServerAddressTests
{
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "http://custos.example.lan", false)]
    [InlineData("HTTPS://CUSTOS.EXAMPLE.LAN:443/Team/", "https://custos.example.lan/Team", true)]
    [InlineData("http://custos.example.lan:80/", "http://CUSTOS.EXAMPLE.LAN", true)]
    [InlineData("https://custos.example.lan/Team", "https://custos.example.lan/team", false)]
    [InlineData("https://custos.example.lan/Team", "https://custos.example.lan/Other", false)]
    [InlineData("https://custos.example.lan:8443/Team", "https://custos.example.lan/Team", false)]
    [InlineData("http://custos.example.lan/Team", "https://custos.example.lan/Team", false)]
    public void Monitor_addresses_use_canonical_origin_and_case_sensitive_path(string? first, string? second, bool same) =>
        Assert.Equal(same, MonitorClient.HaveSameServerUrl(first, second));
}

public sealed class RegistrationCodeTests
{
    [Fact]
    public void A_code_is_read_as_the_site_shows_it_or_typed_loosely()
    {
        var code = RegistrationCode.TryParse(" k7qhm-2xarv-4ntb6 ewz3p-lc5dq # 3f2a-91c0-77de-0b14 ", out string? problem);

        Assert.Null(problem);
        Assert.NotNull(code);
        Assert.Equal("K7QHM2XARV4NTB6EWZ3PLC5DQ", code.Key);
        Assert.Equal("3F2A91C077DE0B14", code.Fingerprint);
        Assert.Equal("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14", code.Display());
        Assert.Null(RegistrationCode.TryParse("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ", out _)!.Fingerprint);
    }

    [Fact]
    public void The_connection_line_of_the_site_splits_into_the_address_and_the_code()
    {
        Assert.True(RegistrationCode.TrySplitConnection(" http://custos.example.lan/#K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14 ", out string url, out string code));
        Assert.Equal("http://custos.example.lan", url);
        Assert.Equal("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14", code);
        Assert.NotNull(RegistrationCode.TryParse(code, out _));

        Assert.True(RegistrationCode.TrySplitConnection("HTTPS://custos.example.lan:8443#K7QHM2XARV4NTB6EWZ3PLC5DQ", out url, out code));
        Assert.Equal("HTTPS://custos.example.lan:8443", url);
        Assert.Equal("K7QHM2XARV4NTB6EWZ3PLC5DQ", code);

        // A bare code and a bare address are left as they are.
        Assert.False(RegistrationCode.TrySplitConnection("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B14", out _, out _));
        Assert.False(RegistrationCode.TrySplitConnection("https://custos.example.lan", out _, out _));
        Assert.False(RegistrationCode.TrySplitConnection(null, out _, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("K7QHM-2XARV-4NTB6-EWZ3P")]
    [InlineData("K7QHM-2XARV-4NTB6-EWZ3P-LC5D1")]
    [InlineData("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0")]
    [InlineData("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ#3F2A-91C0-77DE-0B1X")]
    public void Wrong_codes_are_refused_with_a_reason(string text)
    {
        Assert.Null(RegistrationCode.TryParse(text, out string? problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }
}

public sealed class MonitorCryptoTests
{
    private static readonly Lazy<RSA> Key = new(MonitorCrypto.NewKey);

    [Fact]
    public void A_secret_of_the_server_is_decrypted_and_a_changed_one_is_refused()
    {
        string encrypted = MonitorCrypto.EncryptSecret(Key.Value, "pa$$wörd");
        Assert.Equal("pa$$wörd", MonitorCrypto.DecryptSecret(Key.Value, encrypted));

        byte[] raw = Convert.FromBase64String(encrypted);
        raw[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => MonitorCrypto.DecryptSecret(Key.Value, Convert.ToBase64String(raw)));
        Assert.ThrowsAny<CryptographicException>(() => MonitorCrypto.DecryptSecret(Key.Value, "not base64!"));
    }

    [Fact]
    public void Signatures_hold_only_for_the_same_text_and_key()
    {
        string signature = MonitorCrypto.Sign(Key.Value, "200\n1760000000\nabc\nhash");
        using var publicKey = MonitorCrypto.LoadPublicPem(MonitorCrypto.PublicPem(Key.Value));

        Assert.True(MonitorCrypto.Verify(publicKey, "200\n1760000000\nabc\nhash", signature));
        Assert.False(MonitorCrypto.Verify(publicKey, "200\n1760000001\nabc\nhash", signature));
        Assert.False(MonitorCrypto.Verify(publicKey, "200\n1760000000\nabc\nhash", "garbage"));
        Assert.False(MonitorCrypto.Verify(null, "200\n1760000000\nabc\nhash", signature));
        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", MonitorCrypto.Fingerprint(Key.Value));
    }
}

public sealed class LinkStoreTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_binding_and_the_key_survive_a_restart_and_the_code_is_not_stored_plainly()
    {
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());
        store.Load();
        string fingerprint = MonitorCrypto.Fingerprint(store.AgentKey);
        store.Update(s =>
        {
            s.RegistrationCodeDpapi = store.ProtectCode("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ");
            s.AgentId = "agent-1";
            s.Status = "approved";
        });
        store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 3, UpdatedBy = "local:admin" });
        store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 4, UpdatedBy = "local:admin" });
        store.NoteDeleted("t2");

        var reloaded = new LinkStore(_temp.Combine("config"), new XorProtector());
        reloaded.Load();

        Assert.Equal(fingerprint, MonitorCrypto.Fingerprint(reloaded.AgentKey));
        Assert.Equal("agent-1", reloaded.Get().AgentId);
        Assert.Equal("K7QHM-2XARV-4NTB6-EWZ3P-LC5DQ", reloaded.GetCode());
        Assert.Equal(4, Assert.Single(reloaded.Get().Changed).Revision);
        Assert.Equal(["t2"], reloaded.Get().DeletedTaskIds);
        Assert.DoesNotContain("K7QHM", File.ReadAllText(_temp.Combine("config", LinkStore.FileName)), StringComparison.Ordinal);
        Assert.Empty(reloaded.Problems);
    }

    [Fact]
    public void Profile_deletion_is_reported_by_omission_without_exposing_a_stale_id()
    {
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());
        store.Load();
        store.NoteChanged(new TaskChangeNote { TaskId = "profile", Revision = 2 });
        store.NoteDeleted("ordinary");
        store.NoteDeleted("profile", profile: true);
        Assert.Empty(store.Get().Changed);
        Assert.Equal(["ordinary"], store.Get().DeletedTaskIds);
    }

    [Fact]
    public void A_missing_key_cannot_replace_the_identity_of_a_bound_agent()
    {
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());
        Assert.True(store.Load());
        store.Update(s => s.AgentId = "agent-1");
        string key = _temp.Combine("config", LinkStore.KeyFileName);
        string path = _temp.Combine("config", LinkStore.FileName);
        byte[] binding = File.ReadAllBytes(path);
        File.Move(key, key + ".saved");

        Assert.False(store.Load());
        Assert.False(File.Exists(key));
        Assert.Equal(binding, File.ReadAllBytes(path));
        Assert.Throws<InvalidOperationException>(() => store.AgentKey);
        Assert.Throws<InvalidOperationException>(() => store.Update(s => s.AgentId = null));

        File.Move(key + ".saved", key);
        Assert.True(store.Load(expectBinding: true));
        Assert.Equal("agent-1", store.Get().AgentId);
    }

    [Theory]
    [InlineData(LinkStore.FileName, "{ not json")]
    [InlineData(LinkStore.FileName, "null")]
    [InlineData(LinkStore.KeyFileName, "not base64")]
    [InlineData(LinkStore.KeyFileName, "YWJjZA==")]
    public void A_damaged_identity_file_is_reported_in_place_without_creating_a_new_key(string file, string content)
    {
        Directory.CreateDirectory(_temp.Combine("config"));
        string path = _temp.Combine("config", file);
        File.WriteAllText(path, content);
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());

        Assert.False(store.Load());
        Assert.Contains(file, Assert.Single(store.Problems), StringComparison.Ordinal);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_temp.Combine("config"))));
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void Partial_account_restore_does_not_authorize_a_fresh_agent_key()
    {
        string directory = _temp.Combine("config");
        var protector = new UnavailableProtector();
        var config = new ConfigStore(directory, protector);
        config.Load();
        config.SaveCredential(new Credential { User = "account" }, "original");
        int writes = protector.Writes;
        var store = new LinkStore(directory, protector);

        Assert.False(store.Load());
        Assert.Equal(writes, protector.Writes);
        Assert.False(File.Exists(Path.Combine(directory, LinkStore.KeyFileName)));
    }

    [Fact]
    public void A_configured_server_with_no_binding_is_not_a_fresh_installation()
    {
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());
        Assert.False(store.Load(expectBinding: true));
        Assert.Empty(Directory.GetFiles(_temp.Combine("config")));
    }

    [Fact]
    public void Access_denied_then_retry_preserves_identity_permissions_and_pending_notes()
    {
        string directory = _temp.Combine("config");
        var protector = new UnavailableProtector();
        var store = new LinkStore(directory, protector);
        Assert.True(store.Load());
        string fingerprint = MonitorCrypto.Fingerprint(store.AgentKey);
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), FakeMonitorServer.Url, "0123456789ABCDEF", true,
            [new WorkspaceAnchor("/srv/backup", new string('b', 64))]);
        store.Update(s =>
        {
            s.AgentId = "agent-1";
            s.Status = ServerLinkStates.Approved;
            s.RegistrationCodeDpapi = store.ProtectCode(FakeMonitorServer.RegistrationKey);
            s.Workspace = grant;
        });
        store.NoteDeleted("yesterday");
        string key = Path.Combine(directory, LinkStore.KeyFileName);
        string binding = Path.Combine(directory, LinkStore.FileName);
        byte[] before = File.ReadAllBytes(key);
        byte[] state = File.ReadAllBytes(binding);
        int writes = protector.Writes;
        foreach (var error in new Exception[] { new CryptographicException("private"), new UnauthorizedAccessException(),
            new IOException(), new FileNotFoundException() })
        {
            protector.Error = error;
            Assert.False(store.Load());
            Assert.DoesNotContain("private", Assert.Single(store.Problems), StringComparison.Ordinal);
            Assert.Equal(writes, protector.Writes);
            Assert.Equal(before, File.ReadAllBytes(key));
            Assert.Equal(state, File.ReadAllBytes(binding));
            Assert.Equal(2, Directory.GetFiles(directory).Length);
        }

        protector.Error = null;
        Assert.True(store.Load());
        Assert.Empty(store.Problems);
        Assert.Equal(fingerprint, MonitorCrypto.Fingerprint(store.AgentKey));
        Assert.Equal("agent-1", store.Get().AgentId);
        Assert.Equal(FakeMonitorServer.RegistrationKey, store.GetCode());
        Assert.Equal("yesterday", Assert.Single(store.Get().DeletedTaskIds));
        Assert.Equal(grant.Nonce, store.Get().Workspace!.Nonce);
        Assert.False(store.Get().Workspace!.Revoked);
    }

    private sealed class UnavailableProtector : ISecretProtector
    {
        private readonly XorProtector _inner = new();
        public Exception? Error { get; set; }
        public int Writes { get; private set; }

        public byte[] Protect(byte[] data)
        {
            Writes++;
            return _inner.Protect(data);
        }

        public byte[] Unprotect(byte[] data) => Error is null ? _inner.Unprotect(data) : throw Error;
    }

    [Fact]
    public void A_snapshot_sent_clears_only_what_it_carried()
    {
        var store = new LinkStore(_temp.Combine("config"), new XorProtector());
        store.Load();
        store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 1 });
        var sent = store.Get();
        store.NoteChanged(new TaskChangeNote { TaskId = "t2", Revision = 1 });
        store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 2 });

        store.SnapshotSent(sent);

        Assert.Equal(["t1", "t2"], store.Get().Changed.Select(c => c.TaskId).Order(StringComparer.Ordinal));
        Assert.Equal(2, store.Get().Changed.Single(c => c.TaskId == "t1").Revision);
    }
}

public sealed class OutboxTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly AgentDatabase _database;

    public OutboxTests()
    {
        _database = new AgentDatabase(_temp.Combine("db", "custos.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public void Reports_keep_their_order_and_a_key_keeps_only_the_newest()
    {
        _database.AddReport("agent/runs/start", "a"u8.ToArray());
        _database.AddReport(ServerLink.InventoryPath, "inv-1"u8.ToArray(), ServerLink.InventoryKey);
        _database.AddReport("agent/runs/finish", "b"u8.ToArray());
        _database.AddReport(ServerLink.InventoryPath, "inv-2"u8.ToArray(), ServerLink.InventoryKey);

        var reports = _database.GetReports(10);
        Assert.Equal(["a", "b", "inv-2"], reports.Select(r => Encoding.UTF8.GetString(r.Body)));

        _database.ReplaceReport(reports[1].Seq, "b2"u8.ToArray());
        _database.DeleteReport(reports[0].Seq);
        Assert.Equal(["b2", "inv-2"], _database.GetReports(10).Select(r => Encoding.UTF8.GetString(r.Body)));
        Assert.Equal(2, _database.CountReports());

        _database.ClearReports();
        Assert.Equal(0, _database.CountReports());
    }

    [Fact]
    public void Set_checks_are_kept_per_set_and_forgotten_with_the_task()
    {
        var at = new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);
        _database.SaveSetChecks("task", [new SetCheck("dest-a", "Set 1", true), new SetCheck("dest-a", "Set 2", false)], at);
        _database.SaveSetChecks("task", [new SetCheck("DEST-A", "Set 1", false, "new")], at.AddDays(1));
        _database.SaveSetChecks("task", [new SetCheck("dest-a", "Set 1", true, "old")], at);

        var checks = _database.GetSetChecks("task");
        Assert.Equal((at.AddDays(1), false, "new"), checks[("DEST-A", "Set 1")]);
        Assert.Equal((at, false, (string?)null), checks[("DEST-A", "Set 2")]);

        _database.ForgetTask("task");
        Assert.Empty(_database.GetSetChecks("task"));
    }

    [Fact]
    public void The_verification_of_a_run_is_kept_in_the_history()
    {
        var start = new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);
        _database.SaveRun(new RunRecord
        {
            RunId = "run-1", TaskId = "task", TaskName = "Docs", BackupType = BackupTypes.Full, Trigger = RunTriggers.Manual,
            StartedAt = start, FinishedAt = start.AddMinutes(1), Status = RunStatuses.Success,
            Verify = new RunVerify { Ok = true, Scope = VerifyScopes.New, SetsChecked = 1 },
        });
        _database.SaveRun(new RunRecord
        {
            RunId = "run-2", TaskId = "task", TaskName = "Docs", BackupType = BackupTypes.Full, Trigger = RunTriggers.Manual,
            StartedAt = start.AddHours(1), FinishedAt = start.AddHours(1).AddMinutes(1), Status = RunStatuses.Error,
            Verify = new RunVerify { Ok = false, Scope = VerifyScopes.Stored, SetsChecked = 3, FailedSets = ["Set 2"] },
        });
        _database.SaveRun(new RunRecord
        {
            RunId = "run-3", TaskId = "task", TaskName = "Docs", BackupType = BackupTypes.Full, Trigger = RunTriggers.Manual,
            StartedAt = start.AddHours(2), FinishedAt = start.AddHours(2).AddMinutes(1), Status = RunStatuses.Success,
        });

        var history = _database.GetHistory("task", 10).ToDictionary(r => r.RunId);

        Assert.True(history["run-1"].Verify!.Ok);
        Assert.Equal(VerifyScopes.New, history["run-1"].Verify!.Scope);
        Assert.False(history["run-2"].Verify!.Ok);
        Assert.Equal(["Set 2"], history["run-2"].Verify!.FailedSets);
        Assert.Equal(3, history["run-2"].Verify!.SetsChecked);
        Assert.Null(history["run-3"].Verify);
    }
}

public sealed class InventorySetTests
{
    [Fact]
    public void Inventory_distinguishes_omissions_from_verified_bytes_and_unknown_dump_results()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var dump = new ManifestDatabase { Engine = DbEngines.MySql, File = "db/PRIVATE.sql", Ok = false };
        var header = new SetManifestHeader
        {
            SetName = "copy", Status = RunStatuses.Success, BackupType = BackupTypes.Full,
            StartedAt = checkedAt.AddMinutes(-1), Databases = [dump],
        };
        var set = new StoredSet("PRIVATE", header) { Storage = SetStorage.Archive, Bytes = 123 };
        var failed = InventorySet.FromSet(set, checkedAt, true);
        dump.Ok = null;
        var provisional = InventorySet.FromSet(set, checkedAt, true);
        dump.Error = "PRIVATE";
        Assert.True(InventorySet.FromSet(set, null, null).Incomplete);
        dump.Error = null;
        dump.Ok = true;
        var complete = InventorySet.FromSet(set, checkedAt, true);
        dump.File = null;
        Assert.True(InventorySet.FromSet(set, checkedAt, true).Incomplete);

        var inventory = new InventoryBody
        {
            Destinations = [new InventoryDestination
            {
                TaskId = "task", DestinationId = "dest", Kind = DestinationKinds.Local, Sets = [failed, provisional, complete],
            }],
        };
        string json = JsonSerializer.Serialize(inventory, MonitorJsonContext.Default.InventoryBody);
        Assert.DoesNotContain("PRIVATE", json, StringComparison.Ordinal);
        var sets = JsonNode.Parse(json)!["destinations"]![0]!["sets"]!.AsArray();
        Assert.True(sets[0]!["incomplete"]!.GetValue<bool>());
        Assert.True(sets[0]!["verify_ok"]!.GetValue<bool>());
        Assert.False(sets[1]!.AsObject().ContainsKey("incomplete"));
        Assert.False(sets[2]!["incomplete"]!.GetValue<bool>());
        Assert.Equal(123, sets[2]!["bytes"]!.GetValue<long>());
    }

    [Theory]
    [InlineData(RunStatuses.Error, true, true)]
    [InlineData(RunStatuses.Aborted, null, true)]
    [InlineData(RunStatuses.Success, true, false)]
    [InlineData(RunStatuses.Success, null, null)]
    [InlineData(RunStatuses.Success, false, null)]
    [InlineData(RunStatuses.Warning, true, null)]
    [InlineData("", true, null)]
    public void Only_a_verified_successful_set_confirms_completeness(string status, bool? verified, bool? expected)
    {
        var set = new StoredSet("dir", new SetManifestHeader { Status = status });
        var result = InventorySet.FromSet(set, verified.HasValue ? DateTimeOffset.UtcNow : null, verified);
        Assert.Equal(verified, result.VerifyOk);
        Assert.Equal(expected, result.Incomplete);
    }
}

public sealed class RunReportsTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_failed_run_sends_its_whole_log_and_a_good_one_only_the_tail()
    {
        string log = _temp.Combine("run.log");
        File.WriteAllLines(log, Enumerable.Range(1, 250).Select(i => $"line {i}"));

        var failed = RunReports.Finish(Record(RunStatuses.Error), new BackupResult { BackupType = BackupTypes.Full }, log);
        var good = RunReports.Finish(Record(RunStatuses.Success), new BackupResult { BackupType = BackupTypes.Full }, log);

        string[] tail = failed.LogTail!.Split('\n');
        Assert.Equal(RunReports.TailLines, tail.Length);
        Assert.Equal("line 151", tail[0]);
        Assert.Equal("line 250", tail[^1]);
        using (var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(failed.LogGzB64!)), CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
        {
            Assert.Equal(File.ReadAllText(log), reader.ReadToEnd());
        }

        Assert.Null(good.LogGzB64);
        Assert.Equal(failed.LogTail, good.LogTail);
        Assert.Null(RunReports.Pack(log, maxPacked: 10));
        Assert.Null(RunReports.Tail(_temp.Combine("missing.log"), 10));
    }

    [Fact]
    public void The_verification_and_the_trigger_go_as_the_protocol_says()
    {
        var record = Record(RunStatuses.Success);
        record.Verify = new RunVerify { Ok = true, Scope = VerifyScopes.Stored, SetsChecked = 4 };
        var finish = RunReports.Finish(record, new BackupResult { BackupType = BackupTypes.Full }, null);
        var json = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(finish, MonitorJsonContext.Default.RunFinishBody))!;

        Assert.True(json["verify"]!["performed"]!.GetValue<bool>());
        Assert.Equal("stored", json["verify"]!["scope"]!.GetValue<string>());
        Assert.Equal(4, json["verify"]!["sets_checked"]!.GetValue<int>());
        Assert.Null(json["log_tail"]);

        var unverified = RunReports.Finish(Record(RunStatuses.Success), new BackupResult { BackupType = BackupTypes.Full }, null);
        Assert.False(unverified.Verify.Performed);

        var manual = RunReports.Start(Record(null), 7);
        Assert.Null(manual.ScheduledFor);
        Assert.Equal(7, manual.TaskRevision);
    }

    [Fact]
    public void Application_reports_preserve_counters_without_sending_logs_names_or_free_text()
    {
        const string sentinel = "PRIVATE_MARKER";
        string log = _temp.Combine("application.log");
        File.WriteAllText(log, sentinel);
        var record = Record(RunStatuses.Error);
        record.ErrorMessage = sentinel;
        record.Errors = 2;
        record.Destinations.Add(new DestinationResult
        {
            DestinationId = Guid.NewGuid().ToString(), Status = RunStatuses.Error, SetName = sentinel, Error = sentinel,
        });
        record.Verify = new RunVerify { Ok = false, SetsChecked = 1, FailedSets = [sentinel] };
        record.Databases.Add(new DatabaseResult { Engine = "mysql", Name = sentinel, Error = sentinel });
        record.Remote = new RemoteResult { HelperVersion = sentinel };

        var result = RunReports.Finish(record, new BackupResult { BackupType = BackupTypes.Full }, log, application: true);
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(result, MonitorJsonContext.Default.RunFinishBody), StringComparison.Ordinal);
        Assert.Null(result.LogTail);
        Assert.Null(result.LogGzB64);
        Assert.Null(result.Databases);
        Assert.Equal(2, result.Errors);
        Assert.Equal(RunStatuses.Error, Assert.Single(result.Destinations).Status);
        Assert.False(result.Verify.Ok);
        Assert.Equal(sentinel, record.ErrorMessage);
    }

    [Fact]
    public void Helper_reports_only_exact_local_reasons_without_hosts_paths_or_log_content()
    {
        const string sentinel = "PRIVATE_MARKER";
        var result = new BackupResult { BackupType = BackupTypes.Full };
        var record = Record(RunStatuses.Error);
        record.Errors = 1;
        record.Remote = new RemoteResult { HelperVersion = sentinel };
        record.Destinations.Add(new DestinationResult { DestinationId = sentinel, Status = RunStatuses.Error, Error = sentinel });
        record.Verify = new RunVerify { Ok = false, SetsChecked = 1, FailedSets = [sentinel] };
        foreach (string reason in new[] { Messages.SnapshotRequired, Messages.SnapshotNoSpace,
            Messages.SnapshotReviewRequired, Messages.SnapshotCleanup, Messages.SnapshotHostKey, Messages.SnapshotInvalid })
        {
            record.ErrorMessage = reason;
            var report = RunReports.FinishHelper(record, result);
            Assert.Equal(reason, report.ErrorMessage);
            Assert.Equal(1, report.Errors);
            Assert.Empty(report.Destinations);
            Assert.Null(report.LogTail);
            Assert.Null(report.LogGzB64);
            Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(report, MonitorJsonContext.Default.RunFinishBody), StringComparison.Ordinal);
        }

        foreach (string message in new[] { sentinel, Messages.SnapshotRequired + "\n" + sentinel,
            Messages.SnapshotReviewRequired + " ", Messages.Format(Messages.SnapshotLost, sentinel) })
        {
            record.ErrorMessage = message;
            Assert.Equal(Messages.HelperCheckLog, RunReports.FinishHelper(record, result).ErrorMessage);
            Assert.Equal(message, record.ErrorMessage);
        }
        Assert.Null(RunReports.FinishHelper(Record(RunStatuses.Success), result).ErrorMessage);
        Assert.Null(RunReports.FinishHelper(Record(RunStatuses.Aborted), result).ErrorMessage);
    }

    [Fact]
    public void Database_workspace_reports_follow_plan_order_without_names_paths_or_error_details()
    {
        const string sentinel = "PRIVATE_MARKER";
        var task = new TaskDefinition
        {
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.PostgreSql, Include = ["first", sentinel] }],
            Destinations = [new TaskDestination { Path = "/backup" }, new TaskDestination { Path = "/" + sentinel }],
        };
        var record = Record(RunStatuses.Error);
        record.Destinations.Add(new DestinationResult
        {
            DestinationId = task.Destinations[1].Id, Status = RunStatuses.Error, SetName = sentinel, Error = sentinel,
        });
        record.Databases.Add(new DatabaseResult { Engine = DbEngines.PostgreSql, Name = sentinel, Error = sentinel, Bytes = 12 });
        record.Databases.Add(new DatabaseResult { Engine = DbEngines.PostgreSql, Name = "not approved", Ok = true });
        record.ErrorMessage = Messages.WorkspaceDbSource + sentinel;
        var result = new BackupResult { BackupType = BackupTypes.Full };
        var report = RunReports.FinishWorkspaceDatabase(record, result, task);
        Assert.Equal("#2", Assert.Single(report.Databases!).Name);
        Assert.Equal("#2", Assert.Single(report.Destinations).SetName);
        Assert.Equal("workspace_database:failed", report.ErrorMessage);
        Assert.DoesNotContain(sentinel, JsonSerializer.Serialize(report, MonitorJsonContext.Default.RunFinishBody), StringComparison.Ordinal);
        record.ErrorMessage = Messages.WorkspaceDbSource;
        Assert.Equal("workspace_database:source", RunReports.FinishWorkspaceDatabase(record, result, task).ErrorMessage);
    }

    private static RunRecord Record(string? status) => new()
    {
        RunId = "8e0b6f4c-0d55-4f38-9a49-3c9d2a1b0c11",
        TaskId = "2f6c1f9e-7d1a-4c55-8f0e-1a2b3c4d5e6f",
        TaskName = "Docs",
        BackupType = BackupTypes.Full,
        Trigger = RunTriggers.Manual,
        ScheduledFor = Start,
        StartedAt = Start,
        FinishedAt = status is null ? null : Start.AddMinutes(5),
        Status = status,
    };
}

public sealed class ServerConfigTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);
    private static readonly string TaskId = "2f6c1f9e-7d1a-4c55-8f0e-1a2b3c4d5e6f";
    private static readonly string CredentialId = "5d0b1c7e-3f3a-4d4e-9a8b-7c6d5e4f3a2b";

    private readonly TempFolder _temp = new();
    private readonly ConfigStore _store;

    public ServerConfigTests()
    {
        _store = new ConfigStore(_temp.Combine("config"), new XorProtector());
        _store.Load();
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_task_from_the_server_is_saved_with_its_account()
    {
        var change = _store.UpsertFromServer(TaskJson("From the site", "server:alice"), 0,
            [new ServerCredential(CredentialId, CredentialKinds.Windows, "backup", "OFFICE", "secret")], Now);

        Assert.Null(change.Previous);
        Assert.Null(change.Overwritten);
        var task = _store.GetTask(TaskId)!;
        Assert.Equal("From the site", task.Name);
        Assert.Equal(1, task.Revision);
        Assert.Equal("server:alice", task.UpdatedBy);
        Assert.Equal("secret", _store.GetPassword(CredentialId));

        var snapshot = JsonNode.Parse(_store.BuildSnapshot(new LinkState()))!;
        var credential = snapshot["credentials"]!.AsArray().Single()!;
        Assert.True(credential["has_secret"]!.GetValue<bool>());
        Assert.Null(credential["secret"]);
        Assert.DoesNotContain("secret\"", snapshot["credentials"]!.ToJsonString().Replace("has_secret", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(TaskId, snapshot["tasks"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void An_edit_over_a_newer_local_version_wins_and_the_local_one_is_kept_for_the_server()
    {
        _store.UpsertFromServer(TaskJson("v1", "server:alice"), 0, [], Now);
        var local = _store.GetTask(TaskId)!;
        local.Comment = "changed here";
        _store.SaveTask(local, 1, "local:admin", Now);

        var change = _store.UpsertFromServer(TaskJson("v2", "nobody"), 1, [], Now);

        Assert.NotNull(change.Overwritten);
        Assert.Equal("changed here", change.Overwritten.Comment);
        var saved = _store.GetTask(TaskId)!;
        Assert.Equal("v2", saved.Name);
        Assert.Equal(3, saved.Revision);
        Assert.Equal("server:site", saved.UpdatedBy);
    }

    [Fact]
    public void Template_delivery_checks_the_local_revision_before_saving_accounts_or_recreating_a_deleted_task()
    {
        var json = TaskJson("Vault", "server:alice");
        var credential = new ServerCredential(CredentialId, CredentialKinds.Windows, "backup", "OFFICE", "initial");
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.UpsertFromServer(json, 1, [credential], Now, requireBaseRevision: true)).IsConflict);
        Assert.Empty(_store.GetTasks());
        _store.UpsertFromServer(json, 0, [credential], Now, requireBaseRevision: true);
        var local = _store.GetTask(TaskId)!;
        local.Comment = "keep this edit";
        _store.SaveTask(local, 1, "local:admin", Now);
        var replacement = new ServerCredential(CredentialId, CredentialKinds.Windows, "backup", "OFFICE", "next");
        foreach (int stale in new[] { 0, 1, 3 })
        {
            Assert.True(Assert.Throws<ConfigException>(() =>
                _store.UpsertFromServer(json, stale, [replacement], Now, requireBaseRevision: true)).IsConflict);
            Assert.Equal("initial", _store.GetPassword(CredentialId));
            Assert.Equal("keep this edit", _store.GetTask(TaskId)!.Comment);
        }
        var other = new ServerCredential(CredentialId, CredentialKinds.Windows, "other", "OFFICE", "conflict");
        Assert.True(Assert.Throws<ConfigException>(() =>
            _store.UpsertFromServer(json, 2, [other], Now, requireBaseRevision: true)).IsConflict);
        Assert.Equal("initial", _store.GetPassword(CredentialId));
        var result = _store.UpsertFromServer(json, 2, [replacement], Now, requireBaseRevision: true);
        Assert.Equal(3, result.Saved.Revision);
        Assert.Null(result.Overwritten);
        Assert.Equal("next", _store.GetPassword(CredentialId));
    }

    [Fact]
    public void Template_delivery_pins_the_exact_A6_cloud_label_before_writing_other_accounts()
    {
        const string user = "Cafe\u0301 Иван +测试@example.org";
        const string digest = "6ed082b3694366afd64fc65fcf6a962b71078dc75e40ff6c4cde612cf612f40c";
        var drive = _store.SaveCloudAccount(null, CredentialKinds.GDrive, user, "first-token", "lab");
        var account = new ServerCredential(CredentialId, CredentialKinds.Windows, "operator", "OFFICE", "initial");
        var task = new TaskDefinition
        {
            Id = TaskId, Name = "Files", Enabled = false,
            Destinations =
            [
                new TaskDestination { Kind = drive.Kind, CredentialId = drive.Id, Path = "first" },
                new TaskDestination { Kind = drive.Kind, CredentialId = drive.Id, Path = "second" },
                new TaskDestination { Kind = DestinationKinds.Unc, CredentialId = account.Id, Path = @"\\nas\files" },
            ],
        };
        var json = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        var bindings = JsonSerializer.SerializeToElement(new JsonObject { [drive.Id] = digest }, TestJson.Default.JsonNode);
        var initial = _store.UpsertFromServer(json, 0, [account], Now, requireBaseRevision: true, cloudBindings: bindings);
        Assert.Equal(1, initial.Saved.Revision);
        _store.UpdateCloudToken(drive.Id, "refreshed-token");
        var updated = _store.UpsertFromServer(json, 1, [], Now, requireBaseRevision: true, cloudBindings: bindings);
        Assert.Equal(2, updated.Saved.Revision);
        Assert.Null(updated.Saved.ExtensionData);
        foreach (string text in new[] { File.ReadAllText(_temp.Combine("config", ConfigStore.TasksFileName)),
                     Encoding.UTF8.GetString(_store.BuildSnapshot(new LinkState())) })
        {
            Assert.DoesNotContain("cloud_bindings", text, StringComparison.Ordinal);
            Assert.DoesNotContain(digest, text, StringComparison.Ordinal);
            Assert.DoesNotContain("refreshed-token", text, StringComparison.Ordinal);
        }

        var reconnected = _store.SaveCloudAccount(drive.Id, drive.Kind, "another@example.org", "new-token", "lab");
        Assert.Equal(drive.Id, reconnected.Id);
        long before = _store.ConfigRevision;
        var replacement = account with { Secret = "replacement" };
        var conflict = Assert.Throws<ConfigException>(() =>
            _store.UpsertFromServer(json, 2, [replacement], Now, requireBaseRevision: true, cloudBindings: bindings));
        Assert.True(conflict.IsConflict);
        Assert.Equal(ServerTaskRevision.Conflict, conflict.Message);
        Assert.Equal(before, _store.ConfigRevision);
        Assert.Equal("initial", _store.GetPassword(account.Id));
        Assert.Equal("new-token", _store.GetPassword(drive.Id));
        Assert.Equal(2, _store.GetTask(task.Id)!.Revision);

        // A deployment issued by an older Panel has no account digest.
        Assert.Equal(3, _store.UpsertFromServer(json, 2, [], Now, requireBaseRevision: true).Saved.Revision);
    }

    [Fact]
    public void Cloud_bindings_require_a_complete_unique_set_of_known_accounts_and_providers()
    {
        const string digest = "906c3bf7546e06532daedb048004a8ad382ad51f36bc6f1eadde28f347c82f0a";
        var first = _store.SaveCloudAccount(null, CredentialKinds.Dropbox, "Cloud@Example.ORG", "first-token", "lab");
        var second = _store.SaveCloudAccount(null, CredentialKinds.YaDisk, first.User, "second-token", "lab");
        var disconnected = new Credential { Id = CredentialId, Kind = first.Kind, User = first.User };
        _store.Import([], [(disconnected, null)], "local:admin", Now, keepIds: true);
        var task = new TaskDefinition
        {
            Id = TaskId, Name = "Two clouds", Enabled = false,
            Destinations =
            [
                new TaskDestination { Kind = first.Kind, CredentialId = first.Id },
                new TaskDestination { Kind = second.Kind, CredentialId = second.Id },
            ],
        };
        long before = _store.ConfigRevision;
        JsonElement Definition() => JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        static string Pair(string id, string hash = digest) => "\"" + id + "\":\"" + hash + "\"";
        string Map(string head) => "{" + head + "," + Pair(second.Id) + "}";
        string valid = Map(Pair(first.Id));
        void Reject(string map, bool strict = true)
        {
            using var bindings = JsonDocument.Parse(map);
            Assert.True(Assert.Throws<ConfigException>(() =>
                _store.UpsertFromServer(Definition(), 0, [], Now, strict, bindings.RootElement)).IsConflict);
            Assert.Equal(before, _store.ConfigRevision);
            Assert.Empty(_store.GetTasks());
        }
        foreach (string invalid in new[] { "null", "[]", "{}", "true", "{\"bad\":1}", "{" + Pair(first.Id) + "}",
                     Map(Pair(first.Id) + "," + Pair(first.Id)), Map(Pair(first.Id.ToUpperInvariant()) + "," + Pair(first.Id)),
                     Map(Pair(first.Id) + "," + Pair(CredentialId)), Map(Pair(first.Id, digest.ToUpperInvariant())),
                     Map(Pair(first.Id, digest[..63])), Map(Pair(first.Id, new string('0', 64))), Map("\"" + first.Id + "\":null") })
        {
            Reject(invalid);
        }
        Reject(valid, strict: false);
        task.Destinations[0].Kind = second.Kind;
        Reject(valid);
        task.Destinations[0].Kind = first.Kind;
        task.Destinations[0].CredentialId = null;
        Reject(valid);
        task.Destinations[0].CredentialId = CredentialId;
        Reject(Map(Pair(CredentialId)));
        string unknown = Guid.NewGuid().ToString();
        task.Destinations[0].CredentialId = unknown;
        Reject(Map(Pair(unknown)));
        task.Destinations[0].CredentialId = first.Id;
        using var accepted = JsonDocument.Parse(valid);
        Assert.Equal(1, _store.UpsertFromServer(Definition(), 0, [], Now, true, accepted.RootElement).Saved.Revision);
    }

    [Fact]
    public void The_server_cannot_send_an_ssh_key_or_a_task_without_an_id()
    {
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(TaskJson("x", "server:a"), 0,
            [new ServerCredential(CredentialId, CredentialKinds.SshKey, "root", null, "key")], Now));

        var noId = JsonSerializer.SerializeToElement(new JsonObject { ["name"] = "x" }, TestJson.Default.JsonNode);
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(noId, 0, [], Now));
        Assert.Empty(_store.GetTasks());
    }

    [Fact]
    public void The_key_of_a_destination_server_is_confirmed_here_and_never_taken_from_the_site()
    {
        const string confirmed = "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU";
        const string foreign = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var credential = new ServerCredential(CredentialId, CredentialKinds.Sftp, "backup", null, "secret");

        // A new task from the site: whatever key it names, the server is not trusted yet.
        _store.UpsertFromServer(SftpTaskJson("backup.example.org", foreign), 0, [credential], Now);
        Assert.Null(_store.GetTask(TaskId)!.Destinations[0].ServerFingerprint);

        // The administrator confirms the key on this computer («Test access»).
        var local = _store.GetTask(TaskId)!;
        local.Destinations[0].ServerFingerprint = confirmed;
        _store.SaveTask(local, local.Revision, "local:admin", Now);

        // An edit from the site that leaves the server alone keeps it, with or without the field.
        _store.UpsertFromServer(SftpTaskJson("backup.example.org", null), 2, [], Now);
        Assert.Equal(confirmed, _store.GetTask(TaskId)!.Destinations[0].ServerFingerprint);
        _store.UpsertFromServer(SftpTaskJson("BACKUP.example.org", foreign), 3, [], Now);
        Assert.Equal(confirmed, _store.GetTask(TaskId)!.Destinations[0].ServerFingerprint);

        // Another server has to be confirmed anew: neither the old key nor the one the site sends goes with it.
        _store.UpsertFromServer(SftpTaskJson("other.example.org", confirmed), 4, [], Now);
        Assert.Null(_store.GetTask(TaskId)!.Destinations[0].ServerFingerprint);
    }

    [Fact]
    public void Remote_edits_keep_only_the_local_profile_and_the_locally_confirmed_ssh_host()
    {
        var key = _store.CreateSshKey("custos", "test");
        var source = new TaskSource
        {
            Kind = SourceKinds.Ssh, Host = "files.example.org", Port = 22, User = "custos",
            CredentialId = key.Id, HostKeySha256 = "SHA256:" + new string('A', 43),
        };
        var incoming = new TaskDefinition { Name = "Files", Sources = [source], ProfileSid = "from-monitor" };
        TaskDefinition Accept(int revision) => _store.UpsertFromServer(
            JsonSerializer.SerializeToElement(incoming, ConfigJsonContext.Default.TaskDefinition), revision, [], Now).Saved;

        var created = Accept(0);
        Assert.Null(created.ProfileSid);
        Assert.Null(created.Sources[0].HostKeySha256);

        string localKey = "SHA256:" + new string('B', 43);
        created.Sources[0].HostKeySha256 = localKey;
        created.ProfileSid = "local-profile";
        _store.SaveTask(created, 1, "local:a", Now);
        source.Host = "FILES.example.org";
        var updated = Accept(2);
        Assert.Equal("local-profile", updated.ProfileSid);
        Assert.Equal(localKey, updated.Sources[0].HostKeySha256);

        source.Port = 2222;
        Assert.Null(Accept(3).Sources[0].HostKeySha256);
        source.Host = "other.example.org";
        Assert.Null(Accept(4).Sources[0].HostKeySha256);
    }

    [Theory]
    [InlineData(CredentialKinds.SshKey)]
    [InlineData(CredentialKinds.GDrive)]
    [InlineData(CredentialKinds.ArchivePassword)]
    public void New_accounts_are_checked_against_their_use_before_import_or_monitor_save(string requiredKind)
    {
        var task = new TaskDefinition { Name = "Documents" };
        switch (requiredKind)
        {
            case CredentialKinds.SshKey:
                task.Sources.Add(new TaskSource { Kind = SourceKinds.Ssh, Host = "files.example.org", User = "custos", CredentialId = CredentialId });
                break;
            case CredentialKinds.GDrive:
                task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.GDrive, CredentialId = CredentialId });
                break;
            case CredentialKinds.ArchivePassword:
                task.Archive = new ArchiveOptions { Encrypt = true, Format = ArchiveFormats.Zip, PasswordCredentialId = CredentialId };
                break;
        }

        var wrong = new Credential { Id = CredentialId, Kind = CredentialKinds.Sftp, User = "user" };
        var sent = new ServerCredential(wrong.Id, wrong.Kind, wrong.User, null, "test");
        var json = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(json, 0, [sent], Now));
        Assert.Throws<ConfigException>(() => _store.Import([task], [(wrong, "test")], "local:a", Now, keepIds: true));
        Assert.Empty(_store.GetCredentials());
        Assert.Empty(_store.GetTasks());
        _store.SaveCredential(wrong, "test");
        Assert.Throws<ConfigException>(() => _store.SaveTask(task, null, "local:a", Now));
    }

    [Fact]
    public void Settings_from_the_server_never_touch_the_local_ones()
    {
        _store.SetServerUrl("https://custos.example.lan");
        long revision = _store.ConfigRevision;
        var changes = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["log_retention_days"] = 30,
            ["history_retention_days"] = 400,
            ["server_url"] = "https://evil.example.lan",
            ["allow_remote_edit"] = false,
            ["debug_logging"] = true,
        }, TestJson.Default.JsonNode);

        var changed = _store.UpdateSettingsFromServer(changes);

        Assert.Equal(["log_retention_days", "history_retention_days"], changed);
        Assert.Equal(30, _store.GetSettings().LogRetentionDays);
        Assert.Equal(400, _store.GetSettings().HistoryRetentionDays);
        var badDays = JsonSerializer.SerializeToElement(new JsonObject { ["history_retention_days"] = 0 }, TestJson.Default.JsonNode);
        Assert.Throws<ConfigException>(() => _store.UpdateSettingsFromServer(badDays));
        Assert.Equal(400, _store.GetSettings().HistoryRetentionDays);
        Assert.Equal("https://custos.example.lan", _store.GetSettings().ServerUrl);
        Assert.True(_store.GetSettings().AllowRemoteEdit);
        Assert.False(_store.GetSettings().DebugLogging);
        Assert.True(_store.ConfigRevision > revision);

        var badHash = JsonSerializer.SerializeToElement(new JsonObject { ["program_password_hash"] = "plain-password" }, TestJson.Default.JsonNode);
        Assert.Throws<ConfigException>(() => _store.UpdateSettingsFromServer(badHash));
        string hash = "pbkdf2-sha256$200000$" + Convert.ToBase64String(new byte[16]) + "$" + Convert.ToBase64String(new byte[32]);
        Assert.True(ConfigStore.IsPasswordHash(hash));
    }

    [Fact]
    public void Deleted_tasks_are_listed_only_while_they_are_gone()
    {
        _store.UpsertFromServer(TaskJson("v1", "server:a"), 0, [], Now);
        var notes = new LinkState { DeletedTaskIds = [TaskId, "0b8f5a2e-1c3d-4e5f-8a9b-0c1d2e3f4a5b"] };

        var snapshot = JsonNode.Parse(_store.BuildSnapshot(notes))!;

        Assert.Equal(["0b8f5a2e-1c3d-4e5f-8a9b-0c1d2e3f4a5b"], snapshot["deleted_task_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void An_approved_application_has_a_local_only_definition_and_cannot_be_replaced_from_monitor()
    {
        const string sentinel = "PRIVATE_MARKER";
        _store.SaveCredential(new Credential { Id = CredentialId, Kind = CredentialKinds.Db, User = sentinel }, "secret");
        var app = new TaskDefinition
        {
            Id = TaskId, Name = "Blog", BackupType = BackupTypes.Full, Comment = sentinel,
            Application = new ApplicationReference("wordpress", new string('A', 64)) { CredentialId = CredentialId },
            Destinations = [new TaskDestination { Path = "/backup/" + sentinel }],
            ExtensionData = new() { [sentinel] = TaskJson("hidden", "local:admin") },
        };
        var task = _store.SaveApplication(app, null, _store.ConfigRevision, "local:admin", Now).Saved;
        var local = JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition);
        var json = JsonNode.Parse(_store.BuildSnapshot(new LinkState { Overwritten = [local] }))!;
        var snapshot = Assert.Single(json["tasks"]!.AsArray())!;
        Assert.DoesNotContain(sentinel, json.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(CredentialId, json.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(json["overwritten"]!.AsArray());
        Assert.Empty(snapshot["destinations"]!.AsArray());
        Assert.Equal(3, snapshot["application"]!.AsObject().Count);
        Assert.Equal(app.Application.PlanId, snapshot["application"]!["plan_id"]!.GetValue<string>());
        Assert.Equal(task.Revision, Assert.Single(_store.GetApplicationTasks()).Revision);

        Assert.Throws<ConfigException>(() => _store.SetEnabled(task.Id, false, "server:alice", Now));
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(TaskJson("ordinary", "server:alice"), task.Revision, [], Now));
        app.Id = Guid.NewGuid().ToString();
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(JsonSerializer.SerializeToElement(app, ConfigJsonContext.Default.TaskDefinition), 0, [], Now));
        app.Application = null;
        Assert.Throws<ConfigException>(() => _store.UpsertFromServer(JsonSerializer.SerializeToElement(app, ConfigJsonContext.Default.TaskDefinition),
            0, [new ServerCredential(CredentialId, CredentialKinds.Db, "other", null, "changed")], Now));
        Assert.Equal("secret", _store.GetPassword(CredentialId));
        Assert.Equal(CredentialId, Assert.Single(_store.GetTasks()).Application!.CredentialId);
    }

    [Theory]
    [InlineData("logical")]
    [InlineData("lvm")]
    public void Profile_snapshots_hide_unnegotiated_tasks_and_only_project_the_approved_reference(string capture)
    {
        const string sentinel = "PRIVATE_MARKER";
        bool strict = capture == "lvm";
        if (!strict)
        {
            _store.SaveCredential(new Credential { Id = CredentialId, Kind = CredentialKinds.Db, User = sentinel }, "secret");
        }
        var app = new TaskDefinition
        {
            Id = TaskId, Name = "Example", BackupType = BackupTypes.Full, Comment = sentinel,
            Application = new ApplicationReference("example", new string('A', 64), 2)
            {
                Capture = capture, CredentialId = strict ? null : CredentialId,
            },
            Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Vss = new() { Enabled = true, OnFailure = VssFailureActions.Abort },
            Destinations = [new TaskDestination { Path = "/backup/" + sentinel }],
            ExtensionData = new() { [sentinel] = TaskJson("hidden", "local:admin") },
        };
        var task = _store.SaveApplication(app, null, _store.ConfigRevision, "local:admin", Now).Saved;
        var notes = new LinkState
        {
            IncludeCarbonio = true,
            Changed = [new() { TaskId = task.Id, Revision = task.Revision }],
            Overwritten = [TaskJson(sentinel, "local:admin"), JsonSerializer.SerializeToElement(task, ConfigJsonContext.Default.TaskDefinition)],
        };
        Assert.Equal(Guid.Parse(task.Id), Assert.Single(_store.GetProfileTaskIds()));
        string hidden = Encoding.UTF8.GetString(_store.BuildSnapshot(notes));
        Assert.DoesNotContain(task.Id, hidden, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sentinel, hidden, StringComparison.Ordinal);
        Assert.DoesNotContain(CredentialId, hidden, StringComparison.Ordinal);
        notes.IncludeProfiles = true;
        notes.IncludeCarbonio = false;
        var snapshot = JsonNode.Parse(_store.BuildSnapshot(notes))!;
        var shown = Assert.Single(snapshot["tasks"]!.AsArray())!;
        var reference = shown["application"]!.AsObject();
        Assert.Equal(4, reference.Count);
        Assert.Equal(2, reference["version"]!.GetValue<int>());
        Assert.Equal(capture, reference["capture"]!.GetValue<string>());
        Assert.Equal("example", reference["kind"]!.GetValue<string>());
        Assert.Equal(app.Application.PlanId, reference["plan_id"]!.GetValue<string>());
        Assert.Empty(shown["destinations"]!.AsArray());
        Assert.Empty(snapshot["overwritten"]!.AsArray());
        Assert.Single(snapshot["changed"]!.AsArray());
        Assert.DoesNotContain(sentinel, snapshot.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(CredentialId, snapshot.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(task.Destinations[0].Id, snapshot.ToJsonString(), StringComparison.Ordinal);
    }

    private static JsonElement SftpTaskJson(string host, string? fingerprint) => JsonSerializer.SerializeToElement(new JsonObject
    {
        ["id"] = TaskId,
        ["name"] = "To a server",
        ["updated_by"] = "server:alice",
        ["enabled"] = false,
        ["destinations"] = new JsonArray(new JsonObject
        {
            ["id"] = "d1",
            ["kind"] = "sftp",
            ["host"] = host,
            ["path"] = "/srv/backup",
            ["credential_id"] = CredentialId,
            ["object_lock_days"] = 0,
            ["server_fingerprint"] = fingerprint,
        }),
    }, TestJson.Default.JsonNode);

    private static JsonElement TaskJson(string name, string updatedBy) => JsonSerializer.SerializeToElement(new JsonObject
    {
        ["id"] = TaskId,
        ["name"] = name,
        ["revision"] = 5,
        ["updated_by"] = updatedBy,
        ["enabled"] = false,
    }, TestJson.Default.JsonNode);
}

public sealed class ServerLinkTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeMonitorServer _server = new();
    private readonly FakeMonitorHost _host = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero));
    private readonly LinkStore _store;
    private readonly AgentDatabase _database;
    private readonly MonitorClient _client;
    private readonly ServerLink _link;

    public ServerLinkTests()
    {
        _store = new LinkStore(_temp.Combine("config"), new XorProtector());
        _store.Load();
        _database = new AgentDatabase(_temp.Combine("db", "custos.db"));
        _client = new MonitorClient(_server);
        _link = new ServerLink(_store, _database, _host, _client, _time);
    }

    public void Dispose()
    {
        _link.Dispose();
        _client.Dispose();
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string State => _link.Describe().State;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class WriteFailureProtector : ISecretProtector
    {
        private readonly XorProtector _inner = new();
        public bool Fail { get; set; }
        public byte[] Protect(byte[] data) => Fail ? throw new CryptographicException() : _inner.Protect(data);
        public byte[] Unprotect(byte[] data) => _inner.Unprotect(data);
    }

    [Fact]
    public void A_blocked_import_cannot_leave_cloud_app_settings_behind_without_importing_the_task()
    {
        string directory = _temp.Combine("blocked-import");
        var config = new ConfigStore(directory, new XorProtector());
        config.Load();
        config.SaveCloudApps(new CloudAppsFile { Dropbox = new CloudApp { ClientId = "local" } });
        string path = Path.Combine(directory, ConfigStore.CloudAppsFileName);
        byte[] before = File.ReadAllBytes(path);
        config.BlockCredentialChanges("identity unavailable");

        var apps = new CloudAppsFile { Gdrive = new CloudApp { ClientId = "from-file" } };
        var task = new TaskDefinition { Name = "Files", Enabled = false };
        var error = Assert.Throws<ConfigException>(() => config.Import([task], [], "local", DateTimeOffset.UtcNow, keepIds: true, cloudApps: apps));
        Assert.Equal("identity unavailable", error.Message);

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Null(config.GetCloudApps().Gdrive);
        Assert.Empty(config.GetTasks());
    }

    [Fact]
    public void A_blocked_identity_cannot_write_or_delete_an_account_before_an_existing_secret_is_read()
    {
        string directory = _temp.Combine("partial");
        var protector = new XorProtector();
        var config = new ConfigStore(directory, protector);
        config.Load();
        var account = config.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "old" }, "original");
        string path = Path.Combine(directory, ConfigStore.CredentialsFileName);
        byte[] before = File.ReadAllBytes(path);
        config.Load();
        config.BlockCredentialChanges("identity unavailable");
        Assert.Throws<ConfigException>(() => config.SaveCredential(account, "replacement"));
        Assert.Throws<ConfigException>(() => config.DeleteCredential(account.Id));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("original", config.GetPassword(account.Id));
    }

    [Theory]
    [InlineData(ConfigStore.SettingsFileName, false)]
    [InlineData(ConfigStore.TasksFileName, true)]
    public void An_interrupted_address_change_never_reuses_the_previous_site_at_a_new_url(string blocked, bool addressWritten)
    {
        string directory = _temp.Combine("interrupted");
        var protector = new XorProtector();
        var config = new ConfigStore(directory, protector);
        config.Load();
        var store = new LinkStore(directory, protector);
        Assert.True(store.Load());
        using var link = new ServerLink(store, _database, _host, _client, _time);
        link.Connect(config, FakeMonitorServer.Url, _server.Code);
        store.Update(s => s.AgentId = "original");
        link.Enqueue(RunReports.StartPath, "{}"u8.ToArray());
        const string next = "https://second.example";
        string temporary = Path.Combine(directory, blocked + ".tmp");
        Directory.CreateDirectory(temporary);
        var error = Record.Exception(() => link.Connect(config, next, "new-code"));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Directory.Delete(temporary);

        string expected = addressWritten ? next : FakeMonitorServer.Url;
        Assert.Equal(expected, config.GetSettings().ServerUrl);
        Assert.Equal(addressWritten ? null : "original", store.Get().AgentId);
        Assert.Equal(addressWritten ? null : _server.Code, store.GetCode());
        Assert.Equal(1, _database.CountReports());
        config.Load();
        Assert.Equal(expected, config.GetSettings().ServerUrl);
        Assert.True(store.Load(expectBinding: true));
        Assert.Equal(addressWritten ? null : "original", store.Get().AgentId);
        Assert.Equal(addressWritten ? null : _server.Code, store.GetCode());
        link.Connect(config, next, "new-code");
        Assert.Equal(next, config.GetSettings().ServerUrl);
        Assert.Null(store.Get().AgentId);
        Assert.Equal("new-code", store.GetCode());
        Assert.Equal(0, _database.CountReports());
    }

    [Theory]
    [InlineData(LinkStore.FileName, false)]
    [InlineData(ConfigStore.SettingsFileName, false)]
    [InlineData(ConfigStore.TasksFileName, true)]
    public void An_interrupted_reset_keeps_reports_and_never_orphans_a_usable_registration(string blocked, bool addressWritten)
    {
        string directory = _temp.Combine("reset");
        var protector = new XorProtector();
        var config = new ConfigStore(directory, protector);
        config.Load();
        var store = new LinkStore(directory, protector);
        Assert.True(store.Load());
        using var link = new ServerLink(store, _database, _host, _client, _time);
        link.Connect(config, FakeMonitorServer.Url, _server.Code);
        store.Update(s => s.AgentId = "original");
        link.Enqueue(RunReports.StartPath, "{}"u8.ToArray());
        // LinkStore uses random temporary names. Block its final rename instead.
        bool blockRename = blocked == LinkStore.FileName;
        string temporary = Path.Combine(directory, blockRename ? blocked : blocked + ".tmp");
        if (blockRename)
        {
            File.Move(temporary, temporary + ".saved");
        }
        Directory.CreateDirectory(temporary);
        var error = Record.Exception(() => link.TryReset(config, null));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Directory.Delete(temporary);
        if (blockRename)
        {
            File.Move(temporary + ".saved", temporary);
        }

        config.Load();
        Assert.True(store.Load(expectBinding: !addressWritten));
        Assert.Equal(addressWritten ? null : FakeMonitorServer.Url, config.GetSettings().ServerUrl);
        Assert.Equal(addressWritten ? null : "original", store.Get().AgentId);
        Assert.Equal(addressWritten ? null : _server.Code, store.GetCode());
        Assert.Equal(1, _database.CountReports());
        Assert.True(link.TryReset(config, null));
        Assert.Null(config.GetSettings().ServerUrl);
        Assert.Null(store.GetCode());
        Assert.Equal(0, _database.CountReports());
    }

    [Fact]
    public void An_unavailable_secret_store_cannot_discard_the_current_site_when_switching()
    {
        string directory = _temp.Combine("switch");
        var protector = new WriteFailureProtector();
        var config = new ConfigStore(directory, protector);
        config.Load();
        var store = new LinkStore(directory, protector);
        Assert.True(store.Load());
        using var link = new ServerLink(store, _database, _host, _client, _time);
        link.Connect(config, FakeMonitorServer.Url, _server.Code);
        store.Update(s => s.AgentId = "original");
        link.Enqueue(RunReports.StartPath, "{}"u8.ToArray());
        const string next = "https://second.example";
        protector.Fail = true;
        Assert.Throws<CryptographicException>(() => link.Connect(config, next, "new-code"));
        Assert.Equal(FakeMonitorServer.Url, config.GetSettings().ServerUrl);
        Assert.Equal("original", store.Get().AgentId);
        Assert.Equal(_server.Code, store.GetCode());
        Assert.Equal(1, _database.CountReports());
        protector.Fail = false;
        link.Connect(config, next, "new-code");
        Assert.Equal(next, config.GetSettings().ServerUrl);
        Assert.Null(store.Get().AgentId);
        Assert.Equal("new-code", store.GetCode());
        Assert.Equal(0, _database.CountReports());
    }

    [Fact]
    public void Linux_client_type_is_optional_and_independent_of_the_update_edition()
    {
        var registration = _host.DescribeMachine("test");
        var heartbeat = _host.DescribeState();
        JsonObject Register() => JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(registration, MonitorJsonContext.Default.RegisterBody))!.AsObject();
        JsonObject Beat() => JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(heartbeat, MonitorJsonContext.Default.HeartbeatBody))!.AsObject();
        Assert.False(Register().ContainsKey("linux_client"));
        Assert.False(Beat().ContainsKey("linux_client"));
        registration.Edition = heartbeat.Edition = "linux";
        registration.LinuxClient = "cli";
        heartbeat.LinuxClient = "cli_gui";
        Assert.Equal("cli", Register()["linux_client"]!.GetValue<string>());
        Assert.Equal("cli_gui", Beat()["linux_client"]!.GetValue<string>());
        Assert.Equal("linux", Beat()["edition"]!.GetValue<string>());
    }

    [Fact]
    public async Task Signed_heartbeats_can_refresh_the_OS_without_registering_again()
    {
        await Approved();
        _server.Requests.Clear();
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);
        Assert.False(Assert.Single(_server.To("agent/heartbeat")).Json.AsObject().ContainsKey("os"));
        _server.Requests.Clear();
        _host.HeartbeatOs = "Windows 11 Pro 25H2 (26200.1234)";
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);
        var beat = Assert.Single(_server.To("agent/heartbeat"));
        Assert.True(beat.SignatureValid);
        Assert.Equal(_host.HeartbeatOs, beat.Json["os"]!.GetValue<string>());
        Assert.Empty(_server.To("agent/register"));
    }

    [Fact]
    public async Task Signed_heartbeats_distinguish_unsupported_pending_and_finished_path_checks()
    {
        await Approved();

        async Task<JsonObject> NextHeartbeat()
        {
            _server.Requests.Clear();
            _time.Advance(TimeSpan.FromSeconds(61));
            await _link.StepAsync(Token);
            var beat = Assert.Single(_server.To("agent/heartbeat"));
            Assert.True(beat.SignatureValid);
            return beat.Json.AsObject();
        }

        Assert.False((await NextHeartbeat()).ContainsKey("task_path_checks"));
        _host.TaskPathChecks = [];
        Assert.Empty((await NextHeartbeat())["task_path_checks"]!.AsArray());

        var id = Guid.NewGuid();
        var time = new DateTimeOffset(2026, 12, 4, 17, 3, 5, 800, TimeSpan.FromHours(3));
        _host.TaskPathChecks.Add(new(id, 4, time, 4_000_000_000, 3, true, false));
        var check = Assert.Single((await NextHeartbeat())["task_path_checks"]!.AsArray())!.AsObject();
        Assert.Equal(7, check.Count);
        Assert.Equal(id.ToString("D"), check["task_id"]!.GetValue<string>());
        Assert.Equal(4, check["task_revision"]!.GetValue<int>());
        Assert.Equal("2026-12-04T14:03:05Z", check["checked_at"]!.GetValue<string>());
        Assert.Equal(4_000_000_000, check["issues"]!.GetValue<long>());
        Assert.Equal(3, check["unresolved_issues"]!.GetValue<long>());
        Assert.True(check["incomplete"]!.GetValue<bool>());
        Assert.False(check["check_failed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Registration_pins_the_server_key_and_waits_for_approval()
    {
        _link.Connect(_server.Code, newServer: true);

        await _link.StepAsync(Token);

        var register = Assert.Single(_server.To("agent/register"));
        Assert.True(register.SignatureValid);
        Assert.Equal("TESTPC", register.Json["hostname"]!.GetValue<string>());
        Assert.Equal(_server.AgentId, _store.Get().AgentId);
        Assert.True(MonitorCrypto.SameKey(MonitorCrypto.PublicPem(_server.ServerKey), _store.Get().ServerPublicKey));
        Assert.Equal(ServerLinkStates.Pending, State);
        Assert.Equal("Test office", _link.Describe().ServerName);

        await _link.StepAsync(Token);
        Assert.Single(_server.To("agent/heartbeat"));
        Assert.Equal(ServerLinkStates.Pending, State);
        Assert.Empty(_server.Reports());

        _server.Status = "approved";
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.Approved, State);
        Assert.True(_link.Online);
        Assert.Equal(1, _host.InventoryRequests);
        Assert.All(_server.Requests, r => Assert.True(r.SignatureValid));
    }

    [Fact]
    public async Task A_server_with_another_key_than_the_code_says_is_refused()
    {
        _link.Connect(new RegistrationCode(FakeMonitorServer.RegistrationKey, "0000111122223333").Display(), newServer: true);

        var wait = await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.Refused, State);
        Assert.Null(_store.Get().AgentId);
        Assert.Null(_store.Get().ServerPublicKey);
        Assert.Equal(ServerLink.RegistrationRetry, wait);
    }

    [Fact]
    public async Task A_wrong_registration_key_is_shown_as_such()
    {
        _link.Connect("AAAAA-BBBBB-CCCCC-DDDDD-EEEEE", newServer: true);

        await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.KeyRejected, State);
        Assert.Null(_store.Get().AgentId);
    }

    [Fact]
    public async Task Without_a_code_nothing_is_sent()
    {
        var wait = await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.NoCode, State);
        Assert.Equal(Timeout.InfiniteTimeSpan, wait);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task An_answer_signed_by_another_key_is_not_believed()
    {
        await Approved();
        _server.SignWith = MonitorCrypto.NewKey();
        _server.Status = "disabled";
        _time.Advance(TimeSpan.FromSeconds(61));

        var wait = await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.Offline, State);
        Assert.Equal("approved", _store.Get().Status);
        Assert.Equal(TimeSpan.FromMinutes(1), wait);
    }

    [Fact]
    public async Task Reports_go_in_order_and_wait_while_the_server_fails()
    {
        await Approved();
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());
        _link.Enqueue("agent/runs/finish", """{"n":2}"""u8.ToArray());
        _link.Enqueue("agent/runs/start", """{"n":3}"""u8.ToArray());
        int failures = 0;
        _server.Reply = r => r.Body == """{"n":2}""" && failures++ < 2 ? FakeMonitorServer.Error(500, "server_error") : null;

        var wait = await _link.StepAsync(Token);
        Assert.Equal(TimeSpan.FromMinutes(1), wait);
        Assert.Equal(2, _database.CountReports());

        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), await _link.StepAsync(Token));
        _time.Advance(TimeSpan.FromSeconds(30));
        await _link.StepAsync(Token);
        Assert.Equal(2, _database.CountReports());
        _time.Advance(TimeSpan.FromMinutes(1));
        await _link.StepAsync(Token);

        Assert.Equal(0, _database.CountReports());
        Assert.Equal(["""{"n":1}""", """{"n":2}""", """{"n":2}""", """{"n":2}""", """{"n":3}"""], _server.Reports().Select(r => r.Body));
    }

    [Fact]
    public async Task A_report_the_server_calls_wrong_is_dropped_and_the_rest_go_on()
    {
        await Approved();
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());
        _link.Enqueue("agent/runs/start", """{"n":2}"""u8.ToArray());
        _server.Reply = r => r.Body == """{"n":1}""" ? FakeMonitorServer.Error(400, "bad_request") : null;

        await _link.StepAsync(Token);

        Assert.Equal(0, _database.CountReports());
        Assert.Contains(_host.Events, e => e.Kind == LinkEvent.Error);
    }

    [Fact]
    public async Task A_report_too_large_goes_again_without_the_whole_log()
    {
        await Approved();
        _link.Enqueue("agent/runs/finish", """{"run_id":"r","log_tail":"end","log_gz_b64":"AAAA"}"""u8.ToArray());
        _server.Reply = r => r.Body.Contains("log_gz_b64", StringComparison.Ordinal) ? FakeMonitorServer.Error(413, "too_large") : null;

        await _link.StepAsync(Token);

        Assert.Equal(0, _database.CountReports());
        var last = _server.Reports().Last().Json;
        Assert.Null(last["log_gz_b64"]);
        Assert.Equal("end", last["log_tail"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_unsigned_413_from_a_proxy_drops_the_log_but_not_a_report_without_one()
    {
        await Approved();
        _link.Enqueue("agent/runs/finish", """{"run_id":"r","log_gz_b64":"AAAA"}"""u8.ToArray());
        _link.Enqueue("agent/runs/finish", """{"run_id":"s","log_gz_b64":null}"""u8.ToArray());
        _server.Reply = r => r.Body.Contains("\"s\"", StringComparison.Ordinal) || r.Body.Contains("AAAA", StringComparison.Ordinal)
            ? new FakeMonitorServer.Answer(413, "<html>413 Request Entity Too Large</html>", Signed: false) : null;

        await _link.StepAsync(Token);

        var left = Assert.Single(_database.GetReports(10));
        Assert.Contains("\"s\"", Encoding.UTF8.GetString(left.Body), StringComparison.Ordinal);
        Assert.Equal(ServerLinkStates.Offline, State);
    }

    [Fact]
    public async Task Rate_limiting_waits_as_long_as_the_server_says()
    {
        await Approved();
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());
        _server.Reply = r => r.Path == "agent/runs/start" ? FakeMonitorServer.Error(429, "rate_limited", retryAfter: 120) : null;

        var wait = await _link.StepAsync(Token);

        Assert.Equal(TimeSpan.FromSeconds(120), wait);
        Assert.Equal(1, _database.CountReports());
    }

    [Fact]
    public async Task An_agent_the_server_forgot_registers_again_with_the_same_server_key()
    {
        await Approved();
        string firstId = _store.Get().AgentId!;
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());
        _server.Reply = r => r.Path == "agent/heartbeat" && r.AgentId == firstId ? FakeMonitorServer.Error(404, "unknown_agent") : null;
        _time.Advance(TimeSpan.FromSeconds(61));

        await _link.StepAsync(Token);
        Assert.Null(_store.Get().AgentId);

        await _link.StepAsync(Token);
        await _link.StepAsync(Token);

        Assert.NotEqual(firstId, _store.Get().AgentId);
        Assert.True(Assert.Single(_server.To("agent/register")).SignatureValid);
        Assert.Equal(ServerLinkStates.Approved, State);
        Assert.Equal(0, _database.CountReports());
    }

    [Fact]
    public async Task Five_minutes_without_the_server_are_reported_once_and_so_is_its_return()
    {
        await Approved();
        _server.Down = true;
        var waits = new List<TimeSpan>();
        _time.Advance(TimeSpan.FromMinutes(1));
        for (int i = 0; i < 5; i++)
        {
            var wait = await _link.StepAsync(Token);
            waits.Add(wait);
            _time.Advance(wait);
        }

        // A.11: 1, 2, 5, 10, 10… minutes.
        Assert.Equal([1, 2, 5, 10, 10], waits.Select(w => (int)w.TotalMinutes));
        Assert.Single(_host.Events, e => e.Kind == LinkEvent.ConnectionLost);
        Assert.NotNull(_link.Describe().OfflineSince);

        _server.Down = false;
        _time.Advance(TimeSpan.FromMinutes(10));
        await _link.StepAsync(Token);

        Assert.Single(_host.Events, e => e.Kind == LinkEvent.ConnectionRestored);
        Assert.Equal(ServerLinkStates.Approved, State);
        Assert.Null(_link.Describe().OfflineSince);
    }

    [Fact]
    public async Task A_local_change_is_sent_ten_seconds_later_and_at_the_server_s_request_at_once()
    {
        await Approved();
        _link.ConfigChanged();

        await _link.StepAsync(Token);
        Assert.Empty(_server.To("agent/config"));

        _time.Advance(ServerLink.ConfigDelay);
        await _link.StepAsync(Token);
        Assert.Single(_server.To("agent/config"));

        _server.WantConfig = true;
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);
        Assert.Equal(2, _server.To("agent/config").Count());
    }

    [Fact]
    public async Task Carbonio_is_advertised_only_after_a_signed_capability_and_refreshes_the_same_revision_on_upgrade()
    {
        var config = new ConfigStore(_temp.Combine("tasks"), new XorProtector());
        config.Load();
        TaskDefinition Save(string profile) => config.SaveApplication(new TaskDefinition
        {
            Name = profile, BackupType = BackupTypes.Full,
            Application = new ApplicationReference(profile, new string('A', 64)),
            Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            Vss = new() { Enabled = true, OnFailure = VssFailureActions.Abort },
            Destinations = [new TaskDestination { Path = "/backup/PRIVATE_MARKER/" + profile }],
        }, null, config.ConfigRevision, "local:admin", _time.Now).Saved;
        Save("dovecot");
        var task = Save("carbonio");
        var status = new ApplicationStatus(Guid.Parse(task.Id), task.Revision, task.Application!.PlanId, false, "ready",
            null, _time.Now, [new(Guid.Parse(task.Destinations[0].Id), "unknown", null, null, null, null)]);
        Assert.True(ApplicationChecks.Matches(task, status));
        Assert.False(ApplicationChecks.Matches(task, status with { Remote = true }));
        Assert.False(ApplicationChecks.Allows(status, CommandKinds.TaskRun, status.TaskId, status.TaskRevision, status.PlanId));
        _host.ConfigRevision = config.ConfigRevision;
        _host.ApplicationChecks = [status];
        _host.Snapshot = config.BuildSnapshot;
        await Approved();

        async Task Beat(int? version)
        {
            _server.CarbonioVersion = version;
            _time.Advance(TimeSpan.FromSeconds(61));
            await _link.StepAsync(Token);
        }
        string[] Profiles()
        {
            var snapshot = _server.To("agent/config").Last().Json;
            Assert.DoesNotContain("PRIVATE_MARKER", snapshot.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(config.ConfigRevision, snapshot["config_revision"]!.GetValue<long>());
            return [.. snapshot["tasks"]!.AsArray().Select(t => t!["application"]!["kind"]!.GetValue<string>())];
        }

        _server.WantConfig = true;
        await Beat(null);
        Assert.Equal(["dovecot"], Profiles());
        var check = Assert.Single(_server.To("agent/heartbeat")).Json["application_checks"]![0]!;
        Assert.Null(check["kind"]);
        Assert.False(check["remote"]!.GetValue<bool>());
        await Beat(1);
        Assert.Equal(["dovecot", "carbonio"], Profiles());
        await Beat(1);
        Assert.Equal(2, _host.Snapshots);
        await Beat(2);
        Assert.Equal(["dovecot"], Profiles());
        await Beat(1);
        await Beat(null);
        Assert.Equal(["dovecot"], Profiles());
        Assert.Equal(5, _host.Snapshots);
    }

    [Fact]
    public async Task Profile_visibility_requires_a_signed_v2_answer_and_is_renegotiated_after_restart()
    {
        var id = Guid.NewGuid();
        var ordinary = Guid.NewGuid();
        var profile = new ApplicationStatus(id, 1, new string('C', 64), false, "ready", null, _time.Now,
            [new(Guid.NewGuid(), "unknown", null, null, null, null)]);
        _host.ApplicationChecks = [profile, profile with { TaskId = ordinary, Remote = true }];
        _host.ProfileTaskIds = [id];
        _host.Running = new() { TaskId = id.ToString(), RunId = Guid.NewGuid().ToString() };
        _host.Queue = [id.ToString(), ordinary.ToString()];
        _host.TaskPathChecks = [new(id, 1, _time.Now, 0, 0, false, false)];
        _server.CarbonioVersion = 1;
        var snapshots = new List<bool>();
        _host.Snapshot = notes =>
        {
            snapshots.Add(notes.IncludeProfiles);
            return "{}"u8.ToArray();
        };
        await Approved();

        async Task<JsonNode> Beat(int? version)
        {
            _server.ProfileVersion = version;
            _time.Advance(TimeSpan.FromSeconds(61));
            await _link.StepAsync(Token);
            return _server.To("agent/heartbeat").Last().Json;
        }

        void Hidden(JsonNode beat)
        {
            Assert.DoesNotContain(id.ToString(), beat.ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HeartbeatStates.Idle, beat["state"]!.GetValue<string>());
            Assert.Null(beat["running"]);
            Assert.Equal(ordinary.ToString(), Assert.Single(beat["queue"]!.AsArray())!.GetValue<string>());
            Assert.Equal(ordinary.ToString(), Assert.Single(beat["application_checks"]!.AsArray())!["task_id"]!.GetValue<string>());
        }

        Hidden(await Beat(1));
        Hidden(await Beat(2));
        var visible = await Beat(2);
        Assert.Equal(1, visible["application_version"]!.GetValue<int>());
        Assert.Null(visible["profile_task_ids"]);
        Assert.Equal(id.ToString(), visible["running"]!["task_id"]!.GetValue<string>());
        Assert.False(visible["application_checks"]![0]!["remote"]!.GetValue<bool>());
        Assert.Equal([false, true], snapshots);

        // Even a previously acknowledged capability is forgotten on an unsigned answer.
        _server.Reply = _ => new(200, """{"status":"approved","profile_version":2}""", Signed: false);
        await Beat(2);
        Assert.False(_link.Online);
        _server.Reply = null;
        Hidden(await Beat(2));

        // A receipt on disk never authorizes the first heartbeat after a restart.
        var reloaded = new LinkStore(_temp.Combine("config"), new XorProtector());
        reloaded.Load();
        Assert.True(reloaded.Get().SentProfiles);
        Assert.False(reloaded.Get().IncludeProfiles);
        using var restarted = new ServerLink(reloaded, _database, _host, _client, _time);
        _server.ProfileVersion = null;
        await restarted.StepAsync(Token);
        Hidden(_server.To("agent/heartbeat").Last().Json);
        Assert.False(reloaded.Get().SentProfiles);
        Assert.Equal([false, true, false], snapshots);
    }

    [Fact]
    public async Task Profile_run_reports_survive_the_outbox_but_do_not_go_to_an_older_server()
    {
        _host.ApplicationChecks = [];
        _server.ProfileVersion = 2;
        await Approved();
        _host.CurrentProgress = new() { RunId = "profile", Phase = "copy", ProfileRun = true };
        _link.Enqueue(RunReports.StartPath, """{"run_id":"profile"}"""u8.ToArray(), profileRun: true);
        _link.Enqueue(RunReports.FinishPath, """{"run_id":"profile"}"""u8.ToArray(), profileRun: true);
        await _link.StepAsync(Token);
        Assert.Equal([RunReports.StartPath, RunReports.FinishPath, "agent/runs/progress"], _server.Reports().Select(r => r.Path));
        Assert.All(_server.Reports(), report => Assert.Null(report.Json["profile_run"]));

        _server.Requests.Clear();
        _server.ProfileVersion = 3;
        _link.Enqueue(RunReports.StartPath, """{"run_id":"hidden"}"""u8.ToArray(), profileRun: true);
        _link.Enqueue(RunReports.FinishPath, """{"run_id":"hidden"}"""u8.ToArray(), profileRun: true);
        _link.Enqueue(RunReports.StartPath, """{"run_id":"ordinary"}"""u8.ToArray());
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);
        Assert.Equal("ordinary", Assert.Single(_server.To(RunReports.StartPath)).Json["run_id"]!.GetValue<string>());
        Assert.Empty(_server.To(RunReports.FinishPath));
        Assert.Empty(_server.To("agent/runs/progress"));
        Assert.Empty(_database.GetReports(10));
        Assert.False(_store.Get().SentProfiles);
    }

    [Fact]
    public async Task Profiles_cannot_offer_remote_control_even_if_a_stale_check_says_they_can()
    {
        var id = Guid.NewGuid();
        string plan = new('D', 64);
        _host.ApplicationChecks = [new(id, 4, plan, true, "ready", null, _time.Now, [])];
        _host.ProfileTaskIds = [id];
        _server.ProfileVersion = 2;
        await Approved();
        var payload = new JsonObject { ["task_id"] = id.ToString(), ["task_revision"] = 4, ["plan_id"] = plan };
        _server.Command(CommandKinds.ApplicationAnalyze, payload, _time.Now.AddMinutes(4));
        _server.Command(CommandKinds.TaskRun, payload, _time.Now.AddMinutes(4));
        _time.Advance(TimeSpan.FromSeconds(61));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.Reports().Count(r => r.Path.EndsWith("/result", StringComparison.Ordinal)) >= 2, "profile command results");
        await stop.CancelAsync();
        await loop;
        Assert.Empty(_host.Executed);
        Assert.All(_server.Reports(), r => Assert.Equal(CommandStatuses.Rejected, r.Json["status"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Pending_and_disabled_agents_keep_their_reports()
    {
        await Approved();
        _server.Status = "disabled";
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());

        _time.Advance(TimeSpan.FromSeconds(61));
        var wait = await _link.StepAsync(Token);

        Assert.Equal(ServerLinkStates.Disabled, State);
        // As often as the server says for a disabled agent (A.4).
        Assert.Equal(TimeSpan.FromMinutes(5), wait);
        Assert.Equal(1, _database.CountReports());
    }

    [Fact]
    public async Task Commands_run_once_and_the_wrong_ones_are_refused()
    {
        await Approved();
        _host.AllowRemoteEdit = false;
        var run = _server.Command(CommandKinds.TaskRun, new JsonObject { ["task_id"] = "t" });
        _server.Command(CommandKinds.TaskRun, new JsonObject { ["task_id"] = "t" }, id: run.Id);
        var expired = _server.Command(CommandKinds.TaskStop, expiresAt: _time.Now.AddMinutes(-1));
        var unknown = _server.Command("task.explode");
        var edit = _server.Command(CommandKinds.TaskDelete, new JsonObject { ["task_id"] = "t" });
        _server.Command(CommandKinds.TaskRun, id: "not-a-guid");
        _time.Advance(TimeSpan.FromSeconds(61));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.Reports().Count(r => r.Path.EndsWith("/result", StringComparison.Ordinal)) >= 4, "four command results");
        await stop.CancelAsync();
        await loop;

        Assert.Equal([run.Id], _host.Executed.Select(c => c.Id));
        var results = _server.Reports().Where(r => r.Path.EndsWith("/result", StringComparison.Ordinal))
            .ToDictionary(r => r.Path.Split('/')[2], r => r.Json["status"]!.GetValue<string>());
        Assert.Equal(CommandStatuses.Done, results[run.Id]);
        Assert.Equal(CommandStatuses.Rejected, results[expired.Id]);
        Assert.Equal(CommandStatuses.Rejected, results[unknown.Id]);
        Assert.Equal(CommandStatuses.Rejected, results[edit.Id]);
        Assert.Equal(4, results.Count);
    }

    [Fact]
    public void Application_reports_accept_only_matching_local_destinations_and_closed_status_codes()
    {
        var task = new TaskDefinition
        {
            Revision = 3, Application = new ApplicationReference("dovecot", new string('A', 64)),
            Destinations = [new(), new()],
        };
        var first = new ApplicationDestination(Guid.Parse(task.Destinations[0].Id), "unknown", null, null, null, null);
        var second = first with { DestinationId = Guid.Parse(task.Destinations[1].Id) };
        var status = new ApplicationStatus(Guid.Parse(task.Id), 3, task.Application.PlanId, true,
            "ready", null, _time.Now, [first, second]);

        Assert.True(ApplicationChecks.Matches(task, status));
        Assert.False(ApplicationChecks.Matches(task, status with { Reason = "/private/path" }));
        Assert.False(ApplicationChecks.Matches(task, status with { TaskRevision = 2 }));
        Assert.False(ApplicationChecks.Matches(task, status with { PlanId = new string('B', 64) }));
        Assert.False(ApplicationChecks.Matches(task, status with { Destinations = [first, first] }));
        Assert.False(ApplicationChecks.Matches(task, status with { Destinations = [first] }));
        Assert.False(ApplicationChecks.Matches(task, status with { Destinations = [first, second with { State = "/private/path" }] }));
        Assert.False(ApplicationChecks.Matches(task, status with { Destinations = [first, second with { DestinationId = Guid.NewGuid() }] }));
        var attempt = new ApplicationAttempt(Guid.NewGuid(), _time.Now, RunStatuses.Aborted);
        Assert.True(ApplicationChecks.Matches(task, status with { LastAttempt = attempt }));
        Assert.False(ApplicationChecks.Matches(task, status with { LastAttempt = attempt with { RunId = Guid.Empty } }));
        Assert.False(ApplicationChecks.Matches(task, status with { LastAttempt = attempt with { StartedAt = default } }));
        Assert.False(ApplicationChecks.Matches(task, status with { LastAttempt = attempt with { Status = "/private/path" } }));
        Assert.False(ApplicationChecks.Allows(status with { Reason = "approval" }, CommandKinds.ApplicationAnalyze,
            status.TaskId, status.TaskRevision, status.PlanId));
    }

    [Fact]
    public async Task A_new_registration_discards_late_application_results_even_if_the_agent_id_is_reused()
    {
        await Approved();
        var earlier = new MonitorCommand
        {
            Id = Guid.NewGuid().ToString(), Kind = CommandKinds.ApplicationAnalyze, ApplicationBinding = _link.ApplicationBinding,
        };
        Assert.NotNull(earlier.ApplicationBinding);
        await Approved();
        Assert.NotEqual(earlier.ApplicationBinding, _link.ApplicationBinding);
        _link.Finish(earlier, CommandOutcome.Failed("/private/path"));
        Assert.Equal(0, _database.CountReports());
    }

    [Fact]
    public async Task Application_heartbeat_distinguishes_an_attempt_from_the_last_verified_backup()
    {
        var task = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var verified = Guid.NewGuid();
        var destination = new ApplicationDestination(Guid.NewGuid(), "incomplete", _time.Now, attempt, _time.Now.AddDays(-1), verified);
        var interrupted = Guid.NewGuid();
        _host.ApplicationChecks = [new(task, 7, new string('C', 64), true, "blocked", "database", _time.Now, [destination])
        {
            LastAttempt = new(interrupted, _time.Now, RunStatuses.Aborted),
        }];
        _link.Connect(_server.Code, newServer: true);
        await _link.StepAsync(Token);
        var registration = Assert.Single(_server.To("agent/register")).Json;
        Assert.Equal(1, registration["application_version"]!.GetValue<int>());
        Assert.Null(registration["application_checks"]);
        await _link.StepAsync(Token);
        Assert.Null(Assert.Single(_server.To("agent/heartbeat")).Json["application_checks"]);

        _server.Status = "approved";
        _time.Advance(TimeSpan.FromMinutes(6));
        await _link.StepAsync(Token);
        _server.Requests.Clear();
        _time.Advance(TimeSpan.FromMinutes(6));
        await _link.StepAsync(Token);
        var beat = Assert.Single(_server.To("agent/heartbeat"));
        Assert.True(beat.SignatureValid);
        var report = Assert.Single(beat.Json["application_checks"]!.AsArray())!;
        Assert.Equal(task.ToString(), report["task_id"]!.GetValue<string>());
        Assert.Equal(7, report["task_revision"]!.GetValue<int>());
        Assert.Equal("blocked", report["readiness"]!.GetValue<string>());
        Assert.Equal("database", report["reason"]!.GetValue<string>());
        var latest = report["last_attempt"]!.AsObject();
        Assert.Equal(3, latest.Count);
        Assert.Equal(interrupted.ToString(), latest["run_id"]!.GetValue<string>());
        Assert.Equal("2026-11-12T09:00:00Z", latest["started_at"]!.GetValue<string>());
        Assert.Equal("aborted", latest["status"]!.GetValue<string>());
        var item = Assert.Single(report["destinations"]!.AsArray())!;
        Assert.Equal("incomplete", item["state"]!.GetValue<string>());
        Assert.Equal(attempt.ToString(), item["run_id"]!.GetValue<string>());
        Assert.Equal(verified.ToString(), item["verified_run_id"]!.GetValue<string>());
        Assert.Equal("2026-11-11T09:00:00Z", item["verified_at"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true, true, true, "ready", 2)]
    [InlineData(true, true, true, "blocked", 1)]
    [InlineData(true, true, false, "ready", 0)]
    [InlineData(true, false, true, "ready", 0)]
    [InlineData(false, true, true, "ready", 0)]
    public async Task Only_offered_current_application_references_can_run(bool capability, bool edit, bool remote, string readiness, int executed)
    {
        var id = Guid.NewGuid();
        string plan = new('D', 64);
        _host.ApplicationChecks = capability ? [new(id, 4, plan, remote, readiness, null, _time.Now, [])] : null;
        _host.AllowRemoteEdit = edit;
        _host.Execute = _ => CommandOutcome.Done("/private/path");
        await Approved();
        _time.Advance(TimeSpan.FromSeconds(61));
        var expiry = _time.Now.AddMinutes(5);
        JsonObject Payload() => new() { ["task_id"] = id.ToString(), ["task_revision"] = 4, ["plan_id"] = plan };
        var check = _server.Command(CommandKinds.ApplicationAnalyze, Payload(), expiry);
        _server.Command(CommandKinds.ApplicationAnalyze, Payload(), expiry, check.Id);
        var run = _server.Command(CommandKinds.TaskRun, Payload(), expiry);
        var stale = Payload();
        stale["task_revision"] = 3;
        _server.Command(CommandKinds.ApplicationAnalyze, stale, expiry);
        var wrong = Payload();
        wrong["plan_id"] = new string('A', 64);
        _server.Command(CommandKinds.ApplicationAnalyze, wrong, expiry);
        var extra = Payload();
        extra["root"] = "/private/path";
        _server.Command(CommandKinds.ApplicationAnalyze, extra, expiry);
        _server.Command(CommandKinds.ApplicationAnalyze, Payload(), expiry.AddSeconds(1));
        _server.Command(CommandKinds.ApplicationAnalyze, Payload(), _time.Now);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.Reports().Count(r => r.Path.EndsWith("/result", StringComparison.Ordinal)) >= 7, "application results");
        await stop.CancelAsync();
        await loop;
        Assert.Equal(executed, _host.Executed.Count);
        var results = _server.Reports().Where(r => r.Path.EndsWith("/result", StringComparison.Ordinal))
            .ToDictionary(r => r.Path.Split('/')[2], r => r.Json);
        Assert.Equal(executed > 0 ? CommandStatuses.Done : CommandStatuses.Rejected, results[check.Id]["status"]!.GetValue<string>());
        Assert.Equal(executed > 1 ? CommandStatuses.Done : CommandStatuses.Rejected, results[run.Id]["status"]!.GetValue<string>());
        Assert.All(results.Values, r => Assert.Null(r["message"]));
        Assert.Equal(7, results.Count);
    }

    [Fact]
    public async Task New_restricted_agent_reserves_its_permissions_then_sends_them_before_editable_configuration()
    {
        _host.LinuxProfileLab = true;
        _host.AllowRemoteEdit = true;
        _host.Workspace = new WorkspaceCapabilities(1, new string('b', 64), true, true, false);
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), FakeMonitorServer.Url, "0123456789ABCDEF", false,
            [new WorkspaceAnchor("/srv/backup", new string('a', 64))]);
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        await _link.StepAsync(Token);
        var registration = Assert.Single(_server.To("agent/register"));
        Assert.True(registration.Json["workspace_managed"]!.GetValue<bool>());
        Assert.DoesNotContain("/srv/backup", registration.Body, StringComparison.Ordinal);
        _server.Status = "approved";
        _server.WantConfig = true;
        Assert.Equal(TimeSpan.Zero, await _link.StepAsync(Token));
        Assert.Null(Assert.Single(_server.To("agent/heartbeat")).Json["workspace"]);
        Assert.Empty(_server.To("agent/config"));
        await _link.StepAsync(Token);
        Assert.Equal(_host.Workspace.Revision, _server.To("agent/heartbeat").Last().Json["workspace"]!["revision"]!.GetValue<string>());
        Assert.Single(_server.To("agent/config"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_previous_contact_time_only_survives_a_reconnect_to_the_same_panel(bool reset)
    {
        await Approved();
        var contact = _link.Describe().LastContact;
        Assert.NotNull(contact);
        _link.Connect(_server.Code, newServer: false);
        Assert.Equal(contact, _link.Describe().LastContact);
        if (reset)
        {
            _link.Reset();
        }
        else
        {
            _host.ServerUrl = "https://next.example.test";
            _link.Connect(_server.Code, newServer: true);
        }
        Assert.Null(_link.Describe().LastContact);
    }

    [Fact]
    public async Task A_log_and_its_result_only_go_to_the_panel_that_requested_them()
    {
        await Approved();
        var old = new MonitorCommand
        {
            Id = Guid.NewGuid().ToString(), Kind = CommandKinds.LogFetch, ApplicationBinding = _link.ApplicationBinding,
        };
        var runId = Guid.NewGuid();
        string path = $"agent/runs/{runId:D}/log";
        byte[] body = """{"log_gz_b64":"AAAA"}"""u8.ToArray();
        Assert.Equal(CommandStatuses.Done, (await _link.SendLogAsync(old, runId, body, Token)).Status);
        Assert.True(Assert.Single(_server.To(path)).SignatureValid);
        _host.ServerUrl = "https://next.example.test";
        _link.Connect(_server.Code, newServer: true);
        await _link.StepAsync(Token);
        Assert.NotEqual(old.ApplicationBinding, _link.ApplicationBinding);
        var result = await _link.SendLogAsync(old, runId, body, Token);
        Assert.Equal(CommandStatuses.Rejected, result.Status);
        Assert.Single(_server.To(path));
        _link.Finish(old, result);
        Assert.Empty(_database.GetReports(10));
    }

    [Fact]
    public async Task A_changed_workspace_blocks_the_log_but_keeps_the_refusal_on_the_same_panel()
    {
        await Approved();
        var command = new MonitorCommand
        {
            Id = Guid.NewGuid().ToString(), Kind = CommandKinds.LogFetch, ApplicationBinding = _link.ApplicationBinding,
        };
        _store.Update(s => s.Workspace = new WorkspaceGrant("changed", FakeMonitorServer.Url, "0123456789ABCDEF",
            false, [new WorkspaceAnchor("/srv/backup", new string('b', 64))]));
        var result = await _link.SendLogAsync(command, Guid.NewGuid(), "{}"u8.ToArray(), Token);
        Assert.Equal(CommandStatuses.Rejected, result.Status);
        Assert.Null(result.Message);
        Assert.Empty(_server.Reports());
        _link.Finish(command, result);
        var reply = Assert.Single(_database.GetReports(10));
        Assert.Equal($"agent/commands/{command.Id}/result", reply.Path);
        Assert.Equal(CommandStatuses.Rejected, JsonNode.Parse(reply.Body)!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Reconnecting_while_preparing_a_snapshot_stops_delivery_even_at_the_same_url()
    {
        await Approved();
        _link.ConfigChanged();
        _time.Advance(TimeSpan.FromSeconds(11));
        _host.Snapshot = _ =>
        {
            _link.Connect(_server.Code, newServer: false);
            return "{}"u8.ToArray();
        };
        await _link.StepAsync(Token);
        Assert.Equal(1, _host.Snapshots);
        Assert.Empty(_server.To("agent/config"));
        Assert.Equal(ServerLinkStates.Connecting, State);
        _host.Snapshot = null;
        await _link.StepAsync(Token);
        Assert.Single(_server.To("agent/config"));
    }

    [Fact]
    public async Task An_unsigned_progress_response_cannot_mark_the_next_panel_offline()
    {
        await Approved();
        _host.CurrentProgress = new() { RunId = "r", Phase = "copy" };
        _server.Reply = request =>
        {
            if (request.Path != "agent/runs/progress")
            {
                return null;
            }
            _host.ServerUrl = "https://next.example.test";
            _link.Connect(_server.Code, newServer: true);
            return new FakeMonitorServer.Answer(503, "unavailable", Signed: false);
        };
        await _link.StepAsync(Token);
        Assert.Single(_server.To("agent/runs/progress"));
        Assert.Equal(ServerLinkStates.Connecting, State);
        Assert.Null(_store.Get().LastInventoryAt);
        await _link.StepAsync(Token);
        Assert.Equal(ServerLinkStates.Approved, State);
    }

    [Theory]
    [InlineData(RunReports.StartPath, 404)]
    [InlineData("agent/config", 404)]
    [InlineData("agent/config", 403)]
    [InlineData("agent/heartbeat", 404)]
    public async Task A_late_signed_refusal_cannot_change_the_new_panels_grant_or_status(string path, int status)
    {
        _host.LinuxProfileLab = true;
        await Approved();
        string previous = _store.Get().AgentId!;
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), "https://next.example.test",
            MonitorCrypto.NormalizeFingerprint(MonitorCrypto.Fingerprint(_server.ServerKey)), true,
            [new WorkspaceAnchor("/srv/backup", new string('b', 64))]);
        if (path == RunReports.StartPath)
        {
            _link.Enqueue(path, "{}"u8.ToArray());
        }
        else
        {
            _server.WantConfig = path == "agent/config";
            _time.Advance(TimeSpan.FromSeconds(61));
        }
        _server.Reply = request =>
        {
            if (request.Path != path)
            {
                return null;
            }
            // The old panel received the request, but the administrator switched before its signed reply.
            _host.ServerUrl = grant.Url;
            _link.Connect(_server.Code, newServer: true, workspace: grant);
            return FakeMonitorServer.Error(status, status == 404 ? "unknown_agent" : "disabled");
        };

        await _link.StepAsync(Token);
        Assert.Equal(previous, Assert.Single(_server.To(path)).AgentId);
        Assert.Equal(ServerLinkStates.Connecting, State);
        var saved = _store.Get();
        Assert.Null(saved.Status);
        Assert.Equal(grant.Nonce, saved.Workspace!.Nonce);
        Assert.Equal(grant.Roots, saved.Workspace.Roots);
        Assert.True(saved.Workspace.Helper);

        await _link.StepAsync(Token);
        Assert.NotEqual(previous, _store.Get().AgentId);
        Assert.Equal(_server.AgentId, _store.Get().AgentId);
        Assert.Equal(ServerLinkStates.Approved, State);
        Assert.Equal(grant.Roots, _store.Get().Workspace!.Roots);
    }

    [Theory]
    [InlineData(413)]
    [InlineData(429)]
    [InlineData(200)]
    public async Task Switching_during_a_report_ends_the_batch_without_retrying_or_delaying_the_next_panel(int status)
    {
        await Approved();
        _link.Enqueue("agent/runs/finish", """{"run_id":"old","log_gz_b64":"AAAA"}"""u8.ToArray());
        _link.Enqueue(RunReports.StartPath, "{}"u8.ToArray());
        _server.Reply = request =>
        {
            if (request.Path != "agent/runs/finish")
            {
                return null;
            }
            _host.ServerUrl = "https://next.example.test";
            _link.Connect(_server.Code, newServer: true);
            _link.Enqueue(RunReports.StartPath, """{"run_id":"new"}"""u8.ToArray());
            return status switch
            {
                413 => FakeMonitorServer.Error(413, "too_large"),
                429 => FakeMonitorServer.Error(429, "rate_limited", retryAfter: 120),
                _ => null,
            };
        };

        await _link.StepAsync(Token);
        Assert.Single(_server.Reports());
        Assert.Equal("""{"run_id":"new"}""", Encoding.UTF8.GetString(Assert.Single(_database.GetReports(10)).Body));
        Assert.Equal(ServerLinkStates.Connecting, State);
        await _link.StepAsync(Token);
        Assert.Equal(ServerLinkStates.Approved, State);
    }

    [Fact]
    public async Task An_old_config_acknowledgement_cannot_consume_the_new_panels_notes_or_inventory()
    {
        await Approved();
        _store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 1 });
        _link.ConfigChanged();
        _time.Advance(TimeSpan.FromSeconds(11));
        _server.Reply = request =>
        {
            if (request.Path == "agent/config")
            {
                _host.ServerUrl = "https://next.example.test";
                _link.Connect(_server.Code, newServer: true);
                _store.NoteChanged(new TaskChangeNote { TaskId = "t1", Revision = 1 });
            }
            return null;
        };

        await _link.StepAsync(Token);
        Assert.Single(_server.To("agent/config"));
        Assert.Equal("t1", Assert.Single(_store.Get().Changed).TaskId);
        Assert.Null(_store.Get().LastInventoryAt);
        Assert.Equal(1, _host.InventoryRequests);
    }

    [Fact]
    public async Task A_late_registration_cannot_attach_the_old_panel_to_a_new_local_grant()
    {
        _link.Connect(_server.Code, newServer: true);
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), "https://next.example.test", "0123456789ABCDEF", false,
            [new WorkspaceAnchor("/srv/backup", new string('b', 64))]);
        _server.Reply = request =>
        {
            if (request.Path == "agent/register")
            {
                _host.ServerUrl = grant.Url;
                _link.Connect(_server.Code, newServer: true, workspace: grant);
            }
            return null;
        };
        await _link.StepAsync(Token);
        Assert.NotNull(_server.AgentId);
        Assert.Null(_store.Get().AgentId);
        Assert.Null(_store.Get().ServerPublicKey);
        Assert.Equal(grant.Nonce, _store.Get().Workspace!.Nonce);
    }

    [Fact]
    public void Workspace_database_access_is_independent_and_existing_revisions_keep_the_same_bytes()
    {
        const string previous = """{"nonce":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","url":"https://panel.test","fingerprint":"0123456789ABCDEF","helper":true,"roots":[{"path":"/srv/backup","identity":"abcd"}],"revoked":false}""";
        const string advertised = """{"version":1,"revision":"abc","browse":true,"check":true,"helper":true}""";
        var json = MonitorJsonContext.Default;
        var grant = JsonSerializer.Deserialize(previous, json.WorkspaceGrant)!;
        var caps = JsonSerializer.Deserialize(advertised, json.WorkspaceCapabilities)!;
        Assert.False(grant.Database);
        Assert.False(caps.Allows(CommandKinds.WorkspaceDatabase));
        Assert.True(caps.Allows(CommandKinds.WorkspaceHelper));
        Assert.Equal(previous, JsonSerializer.Serialize(grant, json.WorkspaceGrant));
        Assert.Equal(advertised, JsonSerializer.Serialize(caps, json.WorkspaceCapabilities));

        grant = grant with { Url = FakeMonitorServer.Url };
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        var extended = grant with { Nonce = Guid.NewGuid().ToString("N"), Database = true };
        _link.Connect(_server.Code, newServer: false, workspace: extended);
        _link.Connect(_server.Code, newServer: false);
        _store.Load();
        Assert.Equal(extended.Nonce, _store.Get().Workspace!.Nonce);
        Assert.True(_store.Get().Workspace!.Database);
        Assert.Equal("helper+database", _link.Describe().WorkspaceMode);
        Assert.False(extended.Suspend().Database);
        _link.Connect(_server.Code, newServer: false, workspace: grant);
        Assert.False(_store.Get().Workspace!.Database);
        Assert.Equal("helper", _link.Describe().WorkspaceMode);
    }

    [Fact]
    public void Application_scope_is_never_implied_by_database_and_is_bound_to_the_local_roots_and_templates()
    {
        const string previous = """{"nonce":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","url":"https://panel.test","fingerprint":"0123456789ABCDEF","helper":true,"roots":[{"path":"/srv/backup","identity":"abcd"}],"revoked":false,"database":true}""";
        const string advertised = """{"version":1,"revision":"abc","browse":true,"check":true,"helper":true,"database":true}""";
        var json = MonitorJsonContext.Default;
        var old = JsonSerializer.Deserialize(previous, json.WorkspaceGrant)!;
        var caps = JsonSerializer.Deserialize(advertised, json.WorkspaceCapabilities)!;
        Assert.Null(old.Application);
        Assert.False(caps.Allows(CommandKinds.WorkspaceApplication));
        Assert.Equal(previous, JsonSerializer.Serialize(old, json.WorkspaceGrant));
        Assert.Equal(advertised, JsonSerializer.Serialize(caps, json.WorkspaceCapabilities));

        var source = new WorkspaceAnchor("/srv/web", new string('b', 64));
        var template = new WorkspaceTemplate(TaskDefinition.NewId(), 1, new string('c', 64));
        var grant = old with
        {
            Url = FakeMonitorServer.Url,
            Application = new WorkspaceApplicationGrant([source], [template]),
        };
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        _link.Connect(_server.Code, newServer: false);
        _store.Load();
        Assert.True(_link.Describe().WorkspaceApplicationGranted);
        Assert.Equal(source, Assert.Single(_store.Get().Workspace!.Application!.Roots));
        Assert.Equal(template, Assert.Single(_store.Get().Workspace!.Application!.Templates));
        Assert.Null(grant.Suspend().Application);

        var replace = grant with { Nonce = Guid.NewGuid().ToString("N") };
        _link.Connect(_server.Code, newServer: false, workspace: replace);
        Assert.Equal(grant.Nonce, _store.Get().Workspace!.Nonce);
        replace = replace with { Application = new WorkspaceApplicationGrant([source], [template with { Digest = new string('d', 64) }]) };
        _link.Connect(_server.Code, newServer: false, workspace: replace);
        Assert.Equal(replace.Nonce, _store.Get().Workspace!.Nonce);
        _link.Connect(_server.Code, newServer: false, workspace: old with { Url = FakeMonitorServer.Url });
        Assert.False(_link.Describe().WorkspaceApplicationGranted);
        Assert.Null(_store.Get().Workspace!.Application);
        Assert.True(_store.Get().Workspace!.Database);
    }

    [Fact]
    public void Workspace_choice_is_local_and_preserved_only_when_reconnecting_to_the_same_panel()
    {
        var anchor = new WorkspaceAnchor("/srv/backup", new string('b', 64));
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), FakeMonitorServer.Url, "0123456789ABCDEF", true, [anchor]);
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        _link.Connect(_server.Code, newServer: false);
        _store.Load();
        Assert.Equal(grant.Nonce, _store.Get().Workspace!.Nonce);
        Assert.Equal("helper", _link.Describe().WorkspaceMode);
        Assert.Equal(anchor, Assert.Single(_store.Get().Workspace!.Roots));
        _link.Connect(_server.Code, newServer: false, workspace: grant with { Nonce = Guid.NewGuid().ToString("N") });
        Assert.Equal(grant.Nonce, _store.Get().Workspace!.Nonce);
        _link.Connect(_server.Code, newServer: false, workspace: grant with { Roots = [], Helper = false, Revoked = true });
        Assert.True(_store.Get().Workspace!.Revoked);
        Assert.Equal("off", _link.Describe().WorkspaceMode);
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        _link.Connect(_server.Code, newServer: true);
        Assert.Null(_store.Get().Workspace);
        _link.Connect(_server.Code, newServer: true, workspace: grant);
        _link.Reset();
        Assert.Null(_store.Get().Workspace);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task Workspace_results_only_go_to_the_current_panel_after_approval(bool edit, bool optIn, bool accepted)
    {
        _host.LinuxProfileLab = true;
        _host.ApplicationChecks = [];
        string revision = new('c', 64);
        _host.Workspace = optIn ? new WorkspaceCapabilities(1, revision, true, true, false) : null;
        _host.AllowRemoteEdit = edit;
        await Approved();
        var operation = _server.Command(CommandKinds.WorkspaceList, new JsonObject { ["revision"] = revision, ["path"] = "" },
            _time.Now.AddMinutes(4));
        string path = $"agent/commands/{operation.Id}/result";
        _host.Execute = _ => CommandOutcome.Done() with
        {
            Workspace = new WorkspaceResult { Revision = revision, Entries = [new WorkspaceEntry("folder", "/private/folder")], Truncated = false },
        };
        _time.Advance(TimeSpan.FromSeconds(61));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.To(path).Any(), "workspace reply");
        await stop.CancelAsync();
        await loop;
        var reply = Assert.Single(_server.To(path));
        Assert.True(reply.SignatureValid);
        Assert.Null(reply.Json["message"]);
        Assert.Equal(accepted ? CommandStatuses.Done : CommandStatuses.Rejected, reply.Json["status"]!.GetValue<string>());
        Assert.DoesNotContain(_server.To("agent/heartbeat"), r => r.Body.Contains("/private/", StringComparison.Ordinal));
        Assert.Equal(0, _database.CountReports());
        if (accepted)
        {
            var executed = Assert.Single(_host.Executed);
            Assert.Equal(_host.Workspace, executed.OfferedWorkspace);
            Assert.Equal(_link.ApplicationBinding, executed.ApplicationBinding);
            Assert.Equal(revision, reply.Json["workspace"]!["revision"]!.GetValue<string>());
        }
        else
        {
            Assert.Empty(_host.Executed);
            Assert.Equal("not_allowed", reply.Json["workspace"]!["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_application_commands_need_their_own_permission_and_never_advertise_local_grants(bool allowed)
    {
        _host.LinuxProfileLab = true;
        string revision = new('c', 64);
        _host.Workspace = new WorkspaceCapabilities(1, revision, true, true, !allowed, Database: !allowed, Application: allowed);
        await Approved();
        var operation = _server.Command(CommandKinds.WorkspaceApplication, new JsonObject
        {
            ["revision"] = revision,
            ["application"] = new JsonObject { ["operator_id"] = new string('b', 64), ["action"] = "discover" },
        }, _time.Now.AddMinutes(4));
        string path = $"agent/commands/{operation.Id}/result";
        _host.Execute = _ => CommandOutcome.Done() with
        {
            Workspace = new WorkspaceResult { Revision = revision, Application = JsonElement.Parse("""{"ok":true,"discovery":{"sites":[]}}""") },
        };
        _time.Advance(TimeSpan.FromSeconds(61));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.To(path).Any(), "workspace application reply");
        await stop.CancelAsync();
        await loop;
        var beat = Assert.Single(_server.To("agent/heartbeat")).Json["workspace"]!;
        Assert.Equal(allowed, beat["application"]?.GetValue<bool>() ?? false);
        Assert.Null(beat["roots"]);
        Assert.Null(beat["templates"]);
        var reply = Assert.Single(_server.To(path));
        Assert.True(reply.SignatureValid);
        Assert.Equal(0, _database.CountReports());
        var result = reply.Json["workspace"]!;
        Assert.Null(result["helper"]);
        Assert.Null(result["database"]);
        if (allowed)
        {
            Assert.Equal(_host.Workspace, Assert.Single(_host.Executed).OfferedWorkspace);
            Assert.True(result["application"]!["ok"]!.GetValue<bool>());
        }
        else
        {
            Assert.Empty(_host.Executed);
            Assert.Equal("not_allowed", result["code"]!.GetValue<string>());
            Assert.Null(result["application"]);
        }
    }

    [Theory]
    [InlineData(true, false, 4, null)]
    [InlineData(false, false, 4, "not_allowed")]
    [InlineData(true, true, 4, "stale_revision")]
    [InlineData(true, false, 1, "expired")]
    [InlineData(true, false, 7, "expired")]
    public async Task Workspace_database_operations_need_current_approval_and_a_short_expiry(bool database, bool stale,
        int minutes, string? error)
    {
        _host.LinuxProfileLab = true;
        string revision = new('c', 64);
        _host.Workspace = new WorkspaceCapabilities(1, revision, true, true, !database, database);
        await Approved();
        var operation = _server.Command(CommandKinds.WorkspaceDatabase, new JsonObject
        {
            ["revision"] = stale ? new string('d', 64) : revision,
            ["database"] = new JsonObject { ["operator_id"] = new string('b', 64), ["action"] = "discover" },
        }, _time.Now.AddMinutes(minutes));
        string path = $"agent/commands/{operation.Id}/result";
        _host.Execute = _ => CommandOutcome.Done() with
        {
            Workspace = new WorkspaceResult { Revision = revision, Database = JsonElement.Parse("""{"ok":true,"instances":[]}""") },
        };
        _time.Advance(TimeSpan.FromSeconds(61));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.To(path).Any(), "workspace database reply");
        await stop.CancelAsync();
        await loop;
        var beat = Assert.Single(_server.To("agent/heartbeat"));
        Assert.Equal(database, beat.Json["workspace"]!["database"]?.GetValue<bool>() ?? false);
        var reply = Assert.Single(_server.To(path));
        Assert.True(reply.SignatureValid);
        var result = reply.Json["workspace"]!;
        Assert.Null(result["helper"]);
        Assert.Equal(0, _database.CountReports());
        if (error is null)
        {
            Assert.Equal(_host.Workspace, Assert.Single(_host.Executed).OfferedWorkspace);
            Assert.Equal(CommandStatuses.Done, reply.Json["status"]!.GetValue<string>());
            Assert.True(result["database"]!["ok"]!.GetValue<bool>());
            Assert.Empty(result["database"]!["instances"]!.AsArray());
            Assert.Equal(revision, result["revision"]!.GetValue<string>());
        }
        else
        {
            Assert.Empty(_host.Executed);
            Assert.Equal(CommandStatuses.Rejected, reply.Json["status"]!.GetValue<string>());
            Assert.Equal(error, result["code"]!.GetValue<string>());
            Assert.Null(result["database"]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_enrolled_machine_never_falls_back_to_unscoped_legacy_commands(bool enabled)
    {
        _host.LinuxProfileLab = true;
        await Approved();
        string revision = new('c', 64);
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), FakeMonitorServer.Url, "0123456789ABCDEF", false,
            [new WorkspaceAnchor("/srv/backup", new string('b', 64))]);
        _link.Connect(_server.Code, newServer: false, workspace: enabled ? grant : grant.Suspend());
        _host.Workspace = enabled ? new WorkspaceCapabilities(1, revision, true, true, false) : null;
        _server.Command(CommandKinds.TaskUpsert);
        _server.Command(CommandKinds.SettingsUpdate);
        _server.Command(CommandKinds.RestoreStart);
        _server.Command(CommandKinds.UpdateInstall);
        _server.Command(CommandKinds.TaskRun).WorkspaceRevision = new string('d', 64);
        var owned = _server.Command(CommandKinds.TaskRun);
        owned.WorkspaceRevision = revision;
        _time.Advance(TimeSpan.FromSeconds(61));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = _link.RunAsync(stop.Token);
        await Waiting.Until(() => _server.Reports().Count(r => r.Path.EndsWith("/result", StringComparison.Ordinal)) >= 6, "traditional replies");
        await stop.CancelAsync();
        await loop;
        Assert.Equal(enabled ? [owned.Id] : Array.Empty<string>(), _host.Executed.Select(c => c.Id));
    }

    [Fact]
    public async Task Only_a_signed_local_release_announces_the_end_of_managed_mode()
    {
        _host.LinuxProfileLab = true;
        await Approved();
        var grant = new WorkspaceGrant(Guid.NewGuid().ToString("N"), FakeMonitorServer.Url, "0123456789ABCDEF", false, [], Revoked: true);
        _link.Connect(_server.Code, newServer: false, grant);
        _host.WorkspaceRevoked = true;
        _host.AllowRemoteEdit = false;
        await _link.StepAsync(Token);
        var first = Assert.Single(_server.To("agent/heartbeat"));
        Assert.False(first.Json.AsObject().ContainsKey("workspace_revoked"));
        _host.AllowRemoteEdit = true;
        _server.Requests.Clear();
        _time.Advance(TimeSpan.FromSeconds(61));
        await _link.StepAsync(Token);
        var release = Assert.Single(_server.To("agent/heartbeat"));
        Assert.True(release.SignatureValid);
        Assert.True(release.Json["workspace_revoked"]!.GetValue<bool>());
        Assert.False(release.Json.AsObject().ContainsKey("workspace"));
    }

    [Fact]
    public async Task Resetting_forgets_the_server_and_the_queue()
    {
        await Approved();
        _link.Enqueue("agent/runs/start", """{"n":1}"""u8.ToArray());
        _host.ServerUrl = null;

        _link.Reset();

        Assert.Null(_store.Get().AgentId);
        Assert.Null(_store.Get().ServerPublicKey);
        Assert.Null(_store.GetCode());
        Assert.Equal(0, _database.CountReports());
        Assert.Equal(ServerLinkStates.Off, State);
    }

    /// <summary>Registered and approved, with the first inventory requested and nothing else pending.</summary>
    private async Task Approved()
    {
        _server.Status = "approved";
        _link.Connect(_server.Code, newServer: true);
        await _link.StepAsync(Token);
        await _link.StepAsync(Token);
        Assert.Equal(ServerLinkStates.Approved, State);
        _server.Requests.Clear();
    }
}
