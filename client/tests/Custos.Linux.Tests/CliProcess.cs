using System.Diagnostics;
using System.Text;

namespace Custos.Linux.Tests;

/// <summary>Run the actual CLI on a pipe, or in a Linux pseudo-terminal with one reply per observed prompt.</summary>
internal static class CliProcess
{
    internal sealed record Reply(string Prompt, string Input, Func<Task>? BeforeReply = null);

    internal static async Task<string> RunAsync(int expected, string[] arguments, string? input = null, Reply[]? replies = null,
        CancellationToken cancellationToken = default)
    {
        replies ??= [];
        string cli = Path.Combine(AppContext.BaseDirectory, "custos");
        var command = new ProcessStartInfo(replies.Length == 0 ? cli : "script")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (replies.Length == 0)
        {
            foreach (string argument in arguments)
            {
                command.ArgumentList.Add(argument);
            }
        }
        else
        {
            Assert.Null(input);
            // script -c invokes a shell. Only fixed variable names go into the command, never their values.
            var line = new StringBuilder("exec \"$LAB_CLI\"");
            command.Environment["LAB_CLI"] = cli;
            for (int i = 0; i < arguments.Length; i++)
            {
                command.Environment["LAB_ARG_" + i] = arguments[i];
                line.Append(" \"$LAB_ARG_").Append(i).Append('"');
            }
            foreach (string option in new[] { "-qef", "--echo=never", "-c", line.ToString(), "/dev/null" })
            {
                command.ArgumentList.Add(option);
            }
        }

        using var process = Process.Start(command)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        void Stop()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        using var stop = token.Register(Stop);
        try
        {
            var errors = process.StandardError.ReadToEndAsync(token);
            var transcript = new StringBuilder();
            var buffer = new char[512];
            foreach (var reply in replies)
            {
                int start = transcript.Length;
                while (!transcript.ToString(start, transcript.Length - start).Contains(reply.Prompt, StringComparison.Ordinal))
                {
                    int count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), token);
                    Assert.True(count > 0 && transcript.Length < 16384, "Expected terminal prompt: " + reply.Prompt);
                    transcript.Append(buffer, 0, count);
                }
                if (reply.BeforeReply is not null)
                {
                    await reply.BeforeReply().WaitAsync(token);
                }
                await process.StandardInput.WriteAsync(reply.Input.AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
            }
            var output = process.StandardOutput.ReadToEndAsync(token);
            if (replies.Length == 0)
            {
                if (input is not null)
                {
                    await process.StandardInput.WriteAsync(input.AsMemory(), token);
                }
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(token);
            Assert.Equal(expected, process.ExitCode);
            return transcript.Append(await output).Append(await errors).ToString();
        }
        finally
        {
            Stop();
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}
