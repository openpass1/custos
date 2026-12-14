#if !CUSTOS_LEGACY
namespace Custos.Core.Tests;

/// <summary>Save the native program's arguments and stdin, then emulate only the requested scenario.</summary>
internal static class StubDbTool
{
    internal static void Write(TempFolder temp, string name, string body)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a POSIX stub executable.");
        if (!OperatingSystem.IsWindows())
        {
            string path = temp.Combine(name);
            const string shell = """
                #!/bin/sh
                set -eu
                cd "$(dirname "$0")"
                printf '%s\n' "$*" > args
                cat > input
                """;
            File.WriteAllText(path, (shell + "\n" + body + "\n").ReplaceLineEndings("\n"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
#endif
