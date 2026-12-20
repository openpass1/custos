using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Linux.Cli;
using Custos.Service.Agent;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class ServiceSettingsTests(ServiceFixture service)
{
    [Theory]
    [InlineData("--log-days 0")]
    [InlineData("--history-days 3651")]
    [InlineData("--priority high")]
    [InlineData("--language other")]
    [InlineData("--log-level debug")]
    [InlineData("--debug yes")]
    [InlineData("--debug on --debug off")]
    [InlineData("--allow-remote-edit true")]
    [InlineData("--log-days 10 --history-days")]
    public void Invalid_service_options_do_not_reach_the_service(string arguments) =>
        Assert.Null(Commands.ParseSettings(arguments.Split(' ')));

    [Fact]
    public void Changes_contain_only_explicitly_named_options_with_the_wire_types()
    {
        var patch = Commands.ParseSettings(["--log-days", "1", "--history-days", "3650", "--debug", "off", "--log-level", "files",
            "--priority", "normal", "--language", "en"]);
        Assert.True(patch.HasValue);
        Assert.Equal(6, patch.Value.EnumerateObject().Count());
        Assert.Equal(1, patch.Value.GetProperty("log_retention_days").GetInt32());
        Assert.Equal(3650, patch.Value.GetProperty("history_retention_days").GetInt32());
        Assert.False(patch.Value.GetProperty("debug_logging").GetBoolean());
        Assert.Equal("files", patch.Value.GetProperty("default_log_level").GetString());
        Assert.Equal("normal", patch.Value.GetProperty("process_priority").GetString());
        Assert.Equal("en", patch.Value.GetProperty("language").GetString());
    }

    [Fact]
    public async Task Settings_require_an_administrator_and_preserve_local_permissions()
    {
        Task<OkResult> Send(JsonElement changes) => service.RequestAsync(AgentService.ServiceSettingsMethod, changes,
            ConfigJsonContext.Default.JsonElement, IpcJsonContext.Default.OkResult);
        var original = (await service.SnapshotAsync()).Settings;
        var patch = JsonElement.Parse($$"""{"debug_logging":{{(original.DebugLogging ? "false" : "true")}},"allow_all_users_edit":true,"allow_remote_edit":false}""");
        if (!service.Hello.IsAdmin)
        {
            var denied = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(patch));
            Assert.Equal(PipeProtocol.Errors.Forbidden, denied.Code);
            return;
        }

        Assert.SkipWhen(TestPlace.Installed, "Only the isolated service changes its local logging options.");
        var invalid = await Assert.ThrowsAsync<ServiceRequestException>(() => Send(JsonElement.Parse("""{"log_retention_days":0}""")));
        Assert.Equal(PipeProtocol.Errors.Invalid, invalid.Code);
        try
        {
            Assert.True((await Send(patch)).Ok);
            var current = (await service.SnapshotAsync()).Settings;
            Assert.NotEqual(original.DebugLogging, current.DebugLogging);
            Assert.Equal(original.AllowAllUsersEdit, current.AllowAllUsersEdit);
            Assert.Equal(original.AllowRemoteEdit, current.AllowRemoteEdit);
            Assert.Equal(original.LogRetentionDays, current.LogRetentionDays);
        }
        finally
        {
            await Send(Commands.ParseSettings(["--debug", original.DebugLogging ? "on" : "off"])!.Value);
        }
    }
}
