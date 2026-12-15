using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Custos.Core.Remote;

internal interface IParserProcess : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
    void Kill();
    bool WaitForExit(int milliseconds);
    int ExitCode { get; }
}

internal sealed class ParserProcess : IParserProcess
{
    private readonly Process _child;
    private bool _disposed;

    internal static IParserProcess Start()
    {
#if CUSTOS_LEGACY
        throw new PlatformNotSupportedException();
#else
        if (OperatingSystem.IsWindows())
        {
            return WindowsParserProcess.Start(Path.Combine(AppContext.BaseDirectory, "custos-snapshot-parser.exe"));
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException();
        }
        return new ParserProcess(Path.Combine(AppContext.BaseDirectory, "custos-snapshot-parser"));
#endif
    }

    private ParserProcess(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = "/",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Clear();
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
        // Never consult PATH, a task setting or a source for the runtime location.
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime.Parent is { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } })
        {
            start.Environment["DOTNET_ROOT"] = root.FullName;
        }

        _child = Process.Start(start) ?? throw new IOException(Messages.SnapshotIsolation);
    }

    public Stream Input => _child.StandardInput.BaseStream;
    public Stream Output => _child.StandardOutput.BaseStream;
    public int ExitCode => _child.ExitCode;
    public bool WaitForExit(int milliseconds) => _child.WaitForExit(milliseconds);

    public void Kill()
    {
        try
        {
            if (!_child.HasExited)
            {
                _child.Kill();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already exited during cancellation.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Kill();
        _child.WaitForExit(2000);
        _child.Dispose();
    }
}
