using System.Text;
using System.Text.Json;
using Custos.Core.Agent;
using Custos.Core.Monitor;

namespace Custos.Core.Tests;

public sealed class ServicePolicyTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ConfigStore _store;

    public ServicePolicyTests()
    {
        _store = new ConfigStore(_temp.Combine("config"), new XorProtector());
        _store.Load();
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Snapshots_report_password_and_debug_state_without_local_details()
    {
        _store.SetProgramPasswordHash(ProgramPassword.Hash("local-only"));
        _store.SetServerUrl("https://local-only.example");
        var settings = _store.GetSettings();
        settings.ExtensionData = new() { ["future_key"] = JsonElement.Parse("42") };
        _store.SaveSettings(settings);
        byte[] bytes = _store.BuildSnapshot(new LinkState());
        using var snapshot = JsonDocument.Parse(bytes);
        var report = snapshot.RootElement.GetProperty("settings");
        Assert.True(report.GetProperty("program_password_set").GetBoolean());
        Assert.False(report.GetProperty("debug_logging").GetBoolean());
        Assert.False(report.TryGetProperty("program_password_hash", out _));
        Assert.False(report.TryGetProperty("future_key", out _));
        Assert.DoesNotContain("local-only", Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("pbkdf2-", Encoding.UTF8.GetString(bytes));
        Assert.True(ProgramPassword.Verify("local-only", _store.GetSettings().ProgramPasswordHash!));
    }

    [Fact]
    public void Unknown_local_extensions_survive_both_edits_and_cannot_be_injected_or_overwritten()
    {
        var settings = _store.GetSettings();
        settings.ExtensionData = new() { ["future_key"] = JsonElement.Parse("42") };
        settings.ProcessPriority = "future_priority";
        _store.SaveSettings(settings);
        long revision = _store.ConfigRevision;
        Assert.Empty(_store.UpdateSettingsFromServer(JsonElement.Parse("""{"future_key":12,"debug_logging":true,"check_updates":false}""")));
        Assert.Equal(revision, _store.ConfigRevision);
        var changes = JsonElement.Parse("""{"language":"ru","future_key":0,"allow_all_users_edit_future":true,"debug_logging":true}""");
        Assert.Equal(["language"], _store.UpdateSettingsFromServer(changes, revision));
        Assert.False(_store.GetSettings().DebugLogging);
        var patch = JsonElement.Parse("""{"debug_logging":true,"allow_all_users_edit":true,"future_key":false,"program_password_hash":"value"}""");
        Assert.Equal(["debug_logging"], _store.UpdateServiceSettings(patch));

        var reloaded = new ConfigStore(_temp.Combine("config"), new XorProtector());
        reloaded.Load();
        var result = reloaded.GetSettings();
        Assert.Equal("ru", result.Language);
        Assert.True(result.DebugLogging);
        Assert.True(result.CheckUpdates);
        Assert.False(result.AllowAllUsersEdit);
        Assert.Null(result.ProgramPasswordHash);
        Assert.Equal("future_priority", result.ProcessPriority);
        Assert.Equal(42, Assert.Single(result.ExtensionData!).Value.GetInt32());
    }

    [Fact]
    public void Stale_duplicate_invalid_and_revoked_writes_never_partially_apply()
    {
        long revision = _store.ConfigRevision;
        _store.UpdateServiceSettings(JsonElement.Parse("""{"log_retention_days":37,"history_retention_days":98}"""));
        var changes = JsonElement.Parse("""{"log_retention_days":1,"history_retention_days":2}""");
        Assert.True(Assert.Throws<ConfigException>(() => _store.UpdateSettingsFromServer(changes, revision)).IsConflict);
        var invalid = JsonElement.Parse("""{"log_retention_days":4,"history_retention_days":3651}""");
        Assert.Throws<ConfigException>(() => _store.UpdateSettingsFromServer(invalid));
        var duplicate = JsonElement.Parse("""{"log_retention_days":4,"log_retention_days":5}""");
        Assert.Throws<ConfigException>(() => _store.UpdateServiceSettings(duplicate));
        var settings = _store.GetSettings();
        settings.AllowRemoteEdit = false;
        _store.SaveSettings(settings);
        Assert.Throws<ConfigException>(() => _store.UpdateSettingsFromServer(changes));
        Assert.Equal(37, _store.GetSettings().LogRetentionDays);
        Assert.Equal(98, _store.GetSettings().HistoryRetentionDays);
    }
}
