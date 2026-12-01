using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

/// <summary>
/// The backup engine's view of Windows: network logons with stored accounts, shadow copies, sleep prevention, free
/// space, and the programs and services of events (sections 6.3, 6.7, 6.8, 6.9).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsBackupPlatform(ConfigStore config, ShadowCopies shadows) : LocalBackupPlatform
{
    // Only the 7z.dll in the program folder: the service runs as SYSTEM and must not load a DLL from anywhere else.
    private readonly ArchiveProvider _archives = new(Path.Combine(AppContext.BaseDirectory, "7z.dll"));

    public override IArchiveProvider Archives => _archives;

    public override bool SupportsSourceVolume => true;

    public override bool SupportsAdaptiveCompression => true;

    public override string GetArchivePassword(string credentialId)
    {
        var credential = config.GetCredential(credentialId);
        if (credential is null || credential.Kind != CredentialKinds.ArchivePassword)
        {
            throw new BackupException(Messages.ArchivePasswordMissing);
        }

        try
        {
            return config.GetPassword(credentialId) is { Length: > 0 } password ? password : throw new BackupException(Messages.ArchivePasswordMissing);
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }
    }

    public override DbAccount GetDbAccount(string credentialId)
    {
        var credential = config.GetCredential(credentialId);
        if (credential is null || credential.Kind != CredentialKinds.Db)
        {
            throw new BackupException(Messages.DbAccountMissing);
        }

        try
        {
            // A local server of a development panel often has root without a password: an empty one is fine here.
            return new DbAccount(credential.User, config.GetPassword(credentialId) ?? string.Empty);
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }
    }

    public override byte[] GetSshKey(string credentialId)
    {
        var credential = config.GetCredential(credentialId);
        if (credential is null || credential.Kind != CredentialKinds.SshKey)
        {
            throw new BackupException(Messages.RemoteKeyMissing);
        }

        try
        {
            return config.GetSshKey(credentialId);
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }
    }

    public override INetworkSession OpenSession(string? credentialId)
    {
        if (credentialId is null)
        {
            return ProcessSession.Instance;
        }

        var credential = config.GetCredential(credentialId) ?? throw new BackupException(Messages.CredentialNotFound);
        string? password;
        try
        {
            password = config.GetPassword(credentialId);
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }

        if (password is null)
        {
            throw new BackupException(Messages.Format(Messages.CredentialNoPassword, credential.DisplayName));
        }

        return NetworkLogon.Open(credential.User, credential.Domain, password);
    }

    public override ISnapshotSet CreateSnapshots(IReadOnlyCollection<string> localPaths) => shadows.Create(localPaths);

    public override long? GetFreeSpace(string path)
    {
        string directory = Path.TrimEndingDirectorySeparator(path) + "\\";
        return NativeMethods.GetDiskFreeSpaceEx(directory, out ulong available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;
    }

    public override long? GetTotalSpace(string path)
    {
        string directory = Path.TrimEndingDirectorySeparator(path) + "\\";
        return NativeMethods.GetDiskFreeSpaceEx(directory, out _, out ulong total, out _) ? (long)Math.Min(total, long.MaxValue) : null;
    }

    /// <summary>The stored account of an FTP, SFTP or WebDAV server or of an S3 bucket (section 6.3).</summary>
    public override StoreAccount GetStoreAccount(string credentialId)
    {
        var credential = config.GetCredential(credentialId);
        if (credential is null
            || credential.Kind is not (CredentialKinds.Ftp or CredentialKinds.Sftp or CredentialKinds.WebDav or CredentialKinds.S3))
        {
            throw new BackupException(Messages.StoreAccountMissing);
        }

        try
        {
            return new StoreAccount(credential.User, config.GetPassword(credentialId) ?? string.Empty);
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }
    }

    /// <summary>
    /// The connected account of a cloud drive (section 6.3): its refresh token from the store, the access token in
    /// the memory of the service only. A refresh token the service replaces is stored at once.
    /// </summary>
    public override Core.Cloud.CloudAccount GetCloudAccount(string credentialId)
    {
        var credential = config.GetCredential(credentialId);
        if (credential is null || !CredentialKinds.IsCloud(credential.Kind))
        {
            throw new BackupException(Messages.Format(Messages.CloudAccountMissing, credential is null ? "?" : Core.Cloud.CloudService.NameOf(credential.Kind)));
        }

        string token;
        try
        {
            token = config.GetPassword(credentialId) ?? string.Empty;
        }
        catch (ConfigException ex)
        {
            throw new BackupException(ex.Message, ex);
        }

        var service = Core.Cloud.CloudService.Of(credential.Kind);
        var app = Core.Cloud.CloudApps.ForToken(credential.Kind, credential.ClientId, config.GetCloudApps());
        var tokens = new Core.Cloud.OAuthTokens(credentialId, credential.User, service, app, token, replaced => config.UpdateCloudToken(credentialId, replaced));
        return new Core.Cloud.CloudAccount(credential.User, tokens);
    }

    public override IDisposable KeepAwake(string reason) => PowerRequest.Create(reason);

    /// <summary>Console programs write in the OEM code page (866 on Russian Windows), not in UTF-8.</summary>
    protected override Encoding? ConsoleEncoding => OemEncoding.Value;

    private static readonly Lazy<Encoding?> OemEncoding = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)NativeMethods.GetOEMCP());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    });

    /// <summary>
    /// Shuts the computer down, restarts it, or puts it to sleep or into hibernation (section 6.9). Programs that are
    /// still open are closed without asking: everyone signed in had the countdown to cancel it.
    /// </summary>
    /// <exception cref="BackupException">Windows refused.</exception>
    public static void PowerAction(string action)
    {
        try
        {
            Privileges.Enable(Privileges.Shutdown);
            switch (action)
            {
                case AfterActions.Shutdown or AfterActions.Restart:
                    string mode = action == AfterActions.Shutdown ? "/s" : "/r";
                    using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        Path.Combine(Environment.SystemDirectory, "shutdown.exe"), $"{mode} /f /t 0 /d p:0:0")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    }))
                    {
                        if (process is not null && process.WaitForExit(30_000) && process.ExitCode != 0)
                        {
                            throw new BackupException(Messages.Format(Messages.PowerFailed, $"shutdown.exe: {process.ExitCode}"));
                        }
                    }

                    break;
                case AfterActions.Sleep or AfterActions.Hibernate:
                    if (!NativeMethods.SetSuspendState(action == AfterActions.Hibernate, false, false))
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }

                    break;
            }
        }
        catch (Win32Exception ex)
        {
            throw new BackupException(Messages.Format(Messages.PowerFailed, ex.Message), ex);
        }
    }

    public override Func<string, string?> Variables(string? profileSid) => ProfileVariables.For(profileSid);

    public override void LowerIoPriority(SafeFileHandle handle)
    {
        // FILE_IO_PRIORITY_HINT_INFO is one enum value. Network files and some drivers say no: then it stays as it was.
        int hint = NativeMethods.IoPriorityHintLow;
        _ = NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileIoPriorityHintInfo, ref hint, sizeof(int));
    }

    public override byte[]? ReadSecurity(string path, bool folder) => FileSecurityCopy.Read(path, folder);

    public override bool WriteSecurity(string path, bool folder, byte[] descriptor) => FileSecurityCopy.Write(path, folder, descriptor);

    public override void ControlService(string name, bool start, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var service = new ServiceController(name);
            var wanted = start ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
            service.Refresh();
            if (service.Status == wanted)
            {
                return;
            }

            if (start)
            {
                if (service.Status is not (ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending))
                {
                    service.Start();
                }
            }
            else if (service.Status != ServiceControllerStatus.StopPending)
            {
                service.Stop();
            }

            var limit = DateTime.UtcNow + timeout;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var left = limit - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    throw new BackupException(Messages.Format(Messages.EventServiceTimedOut, name, (int)timeout.TotalSeconds));
                }

                try
                {
                    service.WaitForStatus(wanted, left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1));
                    return;
                }
                catch (System.ServiceProcess.TimeoutException)
                {
                    // Not yet: look at the clock and the stop button again.
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            // No such service, no right to control it, or it refused.
            throw new BackupException(Messages.Format(Messages.EventServiceFailed, name, ex.InnerException?.Message ?? ex.Message), ex);
        }
    }
}

/// <summary>
/// A logon with a stored account for network access only (LOGON32_LOGON_NEW_CREDENTIALS): locally the service stays
/// SYSTEM, shares see the account. The password is checked by the share on first access, not here.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class NetworkLogon : INetworkSession
{
    private readonly SafeAccessTokenHandle _token;

    private NetworkLogon(SafeAccessTokenHandle token, string account)
    {
        _token = token;
        Account = account;
    }

    public string? Account { get; }

    /// <exception cref="BackupException">Windows refused the logon.</exception>
    public static NetworkLogon Open(string user, string? domain, string password)
    {
        // A user written as DOMAIN\user or user@domain in the user field works too.
        if (string.IsNullOrEmpty(domain) && user.IndexOf('\\', StringComparison.Ordinal) is int slash and > 0)
        {
            domain = user[..slash];
            user = user[(slash + 1)..];
        }

        string account = string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        string? logonDomain = string.IsNullOrEmpty(domain) ? (user.Contains('@', StringComparison.Ordinal) ? null : ".") : domain;
        if (!NativeMethods.LogonUser(user, logonDomain, password, NativeMethods.LOGON32_LOGON_NEW_CREDENTIALS, NativeMethods.LOGON32_PROVIDER_WINNT50, out var token))
        {
            int error = Marshal.GetLastPInvokeError();
            token.Dispose();
            throw new BackupException(Messages.Format(Messages.LogonFailed, account, new Win32Exception(error).Message));
        }

        return new NetworkLogon(token, account);
    }

    public void Run(Action action) => WindowsIdentity.RunImpersonated(_token, action);

    public T Run<T>(Func<T> action) => WindowsIdentity.RunImpersonated(_token, action);

    public void Dispose() => _token.Dispose();
}

/// <summary>Keeps the computer awake while a run goes on; shown by <c>powercfg /requests</c> with its reason (section 6.7).</summary>
[SupportedOSPlatform("windows")]
internal sealed class PowerRequest : IDisposable
{
    private readonly IntPtr _handle;
    private readonly IntPtr _reason;
    private bool _disposed;

    private PowerRequest(IntPtr handle, IntPtr reason)
    {
        _handle = handle;
        _reason = reason;
    }

    public static IDisposable Create(string reason)
    {
        IntPtr text = Marshal.StringToHGlobalUni(reason);
        var context = new NativeMethods.ReasonContext
        {
            Version = NativeMethods.POWER_REQUEST_CONTEXT_VERSION,
            Flags = NativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            SimpleReasonString = text,
        };
        IntPtr handle = NativeMethods.PowerCreateRequest(ref context);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || !NativeMethods.PowerSetRequest(handle, NativeMethods.PowerRequestSystemRequired))
        {
            // Not being able to stay awake is no reason to skip the backup.
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                NativeMethods.CloseHandle(handle);
            }

            Marshal.FreeHGlobal(text);
            return ProcessSession.Instance;
        }

        return new PowerRequest(handle, text);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NativeMethods.PowerClearRequest(_handle, NativeMethods.PowerRequestSystemRequired);
        NativeMethods.CloseHandle(_handle);
        Marshal.FreeHGlobal(_reason);
    }
}
