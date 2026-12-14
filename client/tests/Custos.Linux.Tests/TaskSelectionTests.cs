using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;

namespace Custos.Linux.Tests;

public sealed class TaskSelectionTests
{
    [Theory]
    [InlineData("Documents")]
    [InlineData("DOCUMENTS")]
    public void Ambiguous_names_require_an_id_even_when_one_match_has_the_requested_case(string duplicate)
    {
        var first = new TaskDefinition { Name = "Documents" };
        var second = new TaskDefinition { Name = duplicate };
        var snapshot = new AgentSnapshot { Tasks = [first, second] };

        var error = Assert.Throws<ServiceRequestException>(() => Commands.FindTask(snapshot, first.Name));
        Assert.Equal(PipeProtocol.Errors.Invalid, error.Code);
        Assert.Contains(first.Id, error.Message, StringComparison.Ordinal);
        Assert.Contains(second.Id, error.Message, StringComparison.Ordinal);
        Assert.Same(second, Commands.FindTask(snapshot, second.Id));
    }

    [Fact]
    public void Ids_take_precedence_and_a_unique_name_ignores_case()
    {
        var task = new TaskDefinition { Name = "Photos" };
        var snapshot = new AgentSnapshot { Tasks = [new TaskDefinition { Name = task.Id }, task] };
        Assert.Same(task, Commands.FindTask(snapshot, task.Id));
        Assert.Same(task, Commands.FindTask(snapshot, "photos"));
        var error = Assert.Throws<ServiceRequestException>(() => Commands.FindTask(snapshot, "Videos"));
        Assert.Equal(PipeProtocol.Errors.NotFound, error.Code);
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("-a")]
    public async Task Run_all_rejects_an_extra_task_name_before_contacting_the_agent(string option) =>
        Assert.Equal(1, await Commands.RunAsync(["run", option, "Photos"]));
}
