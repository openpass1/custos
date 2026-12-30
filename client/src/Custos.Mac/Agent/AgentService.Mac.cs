using System.Diagnostics;
using Custos.Core;
using Custos.Core.Monitor;
using Custos.Service.Platform;
using Microsoft.Data.Sqlite;

namespace Custos.Service.Agent;

/// <summary>
/// Updates on macOS (A.10): the package of the site or of GitHub (<c>custos-macos-X.Y.Z.zip</c>) holds one file,
/// <c>Custos.pkg</c>, the same installer as the one people download. A small script installs it with the installer
/// of macOS: the scripts of the package stop this service, replace Custos.app and start the new service, which then
/// reads the result. The script is not stopped with the service: the launchd job has AbandonProcessGroup.
/// </summary>
internal sealed partial class AgentService
{
    /// <summary>The installer of CUSTOS inside the update package.</summary>
    internal const string MacPackageFile = "Custos.pkg";

    private const string UpdateScriptFile = "update.sh";

    /// <summary>Without it a package is no CUSTOS for macOS.</summary>
    private static readonly string[] RequiredFiles = [MacPackageFile];

    // Both the local and Control Panel updaters replace the executable. Even a healthy
    // System keychain item now says nothing about the next ad-hoc binary's access.
    private bool CanUpdateMac() => _linkStore is not null && KeychainProtector.HasCurrentFileKey();

    /// <summary>
    /// Installs the package, writes the result in the fields of UpdaterResult, and starts the service again if the
    /// package did not (when it failed after stopping it). Arguments: package, from, to, launchd label,
    /// launchd plist, log file, this attempt's result file.
    /// </summary>
    internal const string UpdateScript = """
        #!/bin/sh
        # Written by the CUSTOS service: installs an update of CUSTOS for macOS and leaves the result for the service.
        pkg="$1"; from="$2"; to="$3"; label="$4"; plist="$5"; log="$6"; result="$7"
        sleep 2
        echo "$(date '+%Y-%m-%d %H:%M:%S') installing CUSTOS $to over $from" >>"$log"
        /usr/sbin/installer -pkg "$pkg" -target / >>"$log" 2>&1
        code=$?
        echo "$(date '+%Y-%m-%d %H:%M:%S') installer exit code $code" >>"$log"
        if [ "$code" = "0" ]; then
          printf '{"ok":true,"from_version":"%s","to_version":"%s","message":null,"rolled_back":false}\n' "$from" "$to" >"$result"
        else
          printf '{"ok":false,"from_version":"%s","to_version":"%s","message":"installer exit %s","rolled_back":false}\n' "$from" "$to" "$code" >"$result"
        fi
        # The package starts the service; if it stopped it and failed, the old one starts again here.
        if ! /bin/launchctl print "system/$label" >/dev/null 2>&1; then
          /bin/launchctl bootstrap system "$plist" >>"$log" 2>&1
        fi
        /bin/launchctl kickstart "system/$label" >>"$log" 2>&1
        # A normal failure from installer, including a refusal before bootout. Do not
        # signal completion when the installer process was interrupted by a signal.
        if [ "$code" -gt 0 ] && [ "$code" -lt 126 ]; then exit 65; fi
        exit 0
        """;

    /// <summary>Only this attempt's script can release the update gate early. A stale
    /// result file, a signal or a successful install without a restart cannot.</summary>
    internal static async Task<string> MacInstallerFailureAsync(Process process, TimeSpan timeout, CancellationToken stopping)
    {
        using (process)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            limit.CancelAfter(timeout);
            var exit = process.WaitForExitAsync(limit.Token);
            await exit.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (exit.IsCompletedSuccessfully && !limit.IsCancellationRequested && process.ExitCode == 65)
            {
                return Messages.MacInstallerRejected;
            }

            await Task.Delay(Timeout.Infinite, limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            stopping.ThrowIfCancellationRequested();
            return Messages.MacInstallerNoStop;
        }
    }

    // A previous installer may still finish after a timeout and a retry of the same
    // version. Keep legacy pending files readable, never accept paths from the JSON.
    internal static string MacReceiptPath(PendingUpdate pending) => pending.MacInstallId is { } id
        ? Path.Combine(DataFolders.Updates, $"mac-result-{id:N}.json") : UpdateResultFile;

    internal static void PrepareMacReceipt(PendingUpdate pending, ProcessStartInfo start)
    {
        pending.MacInstallId = Guid.NewGuid();
        start.ArgumentList.Add(MacReceiptPath(pending));
    }

    private void ResumeMacUpdate(PendingUpdate pending)
    {
        // postinstall starts launchd before Installer returns to the wrapper. Keep the
        // queue and restores paused while letting startup and IPC proceed normally.
        _sevenZipGate.Wait(_stopping);
        lock (_restoreLock)
        {
            _sevenZipUpdating = true;
        }
        Interlocked.Exchange(ref _updateRunning, 1);
        WatchMacUpdate(pending, installer: null);
    }

    private void WatchMacUpdate(PendingUpdate pending, Process? installer)
    {
        string path = MacReceiptPath(pending);
        _ = Task.Run(async () =>
        {
            try
            {
                UpdaterResult? result = null;
                string? failure;
                if (installer is not null)
                {
                    failure = await MacInstallerFailureAsync(installer, UpdateDeadline, _stopping).ConfigureAwait(false);
                }
                else
                {
                    if (info.Version == pending.ToVersion)
                    {
                        result = await ConfirmMacReceiptAsync(pending, path, TimeSpan.FromSeconds(30), _stopping).ConfigureAwait(false);
                    }
                    failure = result is null ? Messages.MacInstallerRejected : null;
                }

                _stopping.ThrowIfCancellationRequested();
                // Let backups and restores proceed even if the outbox needs a retry.
                ReleaseUpdateGate();
                if (installer is not null)
                {
                    // A refused package did not restart us, so startup will not clean its staging files.
                    try
                    {
                        CleanUpdates();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ServiceLog.ConfigProblem(logger, ex.Message);
                    }
                }
                while (!_stopping.IsCancellationRequested)
                {
                    try
                    {
                        CompletePendingUpdate(pending, result, failure, requireUpdaterResult: true);
                        break;
                    }
                    catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                    {
                        ServiceLog.ConfigProblem(logger, ex.Message);
                        await Task.Delay(TimeSpan.FromSeconds(30), _stopping).ConfigureAwait(false);
                    }
                }
                _stopping.ThrowIfCancellationRequested();
                if (failure is not null)
                {
                    ServiceLog.UpdateRejected(logger, pending.ToVersion, failure);
                }
                TryDeleteFile(path);
                Interlocked.Exchange(ref _updateRunning, 0);
                PublishSnapshot();
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                // The new agent reads the pending file after launchd restarts it.
            }
        }, CancellationToken.None);
    }

    internal static async Task<UpdaterResult?> ConfirmMacReceiptAsync(PendingUpdate pending, string path, TimeSpan timeout, CancellationToken stopping)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(timeout);
        while (!limit.IsCancellationRequested)
        {
            var result = ReadUpdateResult(path);
            if (result is not null && pending.FromVersion == result.FromVersion && pending.ToVersion == result.ToVersion)
            {
                return result.Ok && !result.RolledBack ? result : null;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        stopping.ThrowIfCancellationRequested();
        return null;
    }

    private static void PrepareUpdater(string staging, string updaterFolder)
    {
        string script = Path.Combine(updaterFolder, UpdateScriptFile);
        File.WriteAllText(script, UpdateScript.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!File.Exists(Path.Combine(staging, MacPackageFile)))
        {
            throw new IOException(Messages.Format(Messages.MonitorPackageMissingFile, MacPackageFile));
        }
    }

    private ProcessStartInfo UpdaterStart(string staging, string updaterFolder, string version)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = updaterFolder,
        };
        foreach (string argument in new[]
        {
            Path.Combine(updaterFolder, UpdateScriptFile), Path.Combine(staging, MacPackageFile),
            info.Version, version, CustosInfo.MacServiceLabel, MacPaths.LaunchdPlist,
            Path.Combine(CustosInfo.LogsDirectory, "update.log"),
        })
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }
}
