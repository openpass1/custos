using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Custos.Core.Remote;
using Custos.Service.Platform;

namespace Custos.Helper;

/// <summary>One immutable view. Optional SQLite images precede the tar on the same SSH stream.</summary>
internal static class SnapshotExport
{
    internal delegate void Send(ReadOnlySpan<byte> data, CancellationToken token);

    internal static async Task ExportAsync(SourcePolicy policy, byte[] policyHash, Send send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        var mount = ReadSource(policy);
        bool native = mount.FileSystem is "btrfs" or "zfs";
        if (Tool.Find("mount") is null || Tool.Find("umount") is null || Tool.Find("tar") is null
            || mount.FileSystem == "zfs" && Tool.Find("zfs") is null
            || !native && (!Lvm.Installed || Tool.Find("lvcreate") is null || Tool.Find("lvremove") is null))
        {
            throw new IOException("A required system tool is missing.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.Unsupported } };
        }

        void ConfirmSource()
        {
            if (ReadSource(policy) != mount)
            {
                throw new IOException("The source mount changed.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.SourceChanged } };
            }
        }

        void Write(ReadOnlySpan<byte> bytes, CancellationToken cancellation)
        {
            try
            {
                send(bytes, cancellation);
            }
            catch (Exception error)
            {
                error.Data[typeof(SnapshotStatus)] = SnapshotStatus.TransferFailed;
                throw;
            }
        }

        byte[]? receipt = null;
        async Task ReadAsync(string view, CancellationToken cancellation)
        {
            ConfirmSource();
            if (SnapshotScope.Sqlite(policy.Scope?.Engine))
            {
                // Refuse the whole selection before disclosing even the first image if a root
                // was replaced by a link between the live checks and the snapshot.
                CheckView(view, policy.RelativeRoots, policyHash);
                try
                {
                    await SnapshotSqlite.ExportAsync(view, policy, policyHash, Write, cancellation).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    error.Data[typeof(SnapshotStatus)] ??= SnapshotStatus.DatabaseFailed;
                    throw;
                }
            }
            try
            {
                receipt = await SendArchiveAsync(view, policy, policyHash, Write, cancellation).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                error.Data[typeof(SnapshotStatus)] ??= SnapshotStatus.ArchiveFailed;
                throw;
            }
            ConfirmSource();
        }

        SnapshotDatabases.Verify(policy, token);
        if (native)
        {
            await StrictLvmSnapshot.ReadNativeAsync(policy, mount, ReadAsync, token).ConfigureAwait(false);
        }
        else
        {
            var volumes = Lvm.List(out string? problem);
            if (problem is not null)
            {
                throw new IOException(problem);
            }
            var origin = Lvm.Find(volumes, mount);
            if (origin is null || !LogicalVolume.IsActiveClassicOrigin(origin.Attributes))
            {
                throw new IOException("A classic LVM origin is required.") { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.Unsupported } };
            }
            await StrictLvmSnapshot.ReadAsync(origin, policy.Extents, mount.FileSystem, policy.OriginUuid, ReadAsync, token).ConfigureAwait(false);
        }

        // A syntactically complete tar can still come from an invalid snapshot. Nothing after
        // the data frames is sent until the watchdog, final validation and cleanup have succeeded.
        SnapshotDatabases.Verify(policy, token);
        ConfirmSource();
        token.ThrowIfCancellationRequested();
        Write(receipt ?? throw new IOException("Missing snapshot receipt."), token);
    }

    private static MountEntry ReadSource(SourcePolicy policy)
    {
        try
        {
            return policy.CheckLive();
        }
        catch (Exception error)
        {
            error.Data[typeof(SnapshotStatus)] ??= SnapshotStatus.SourceChanged;
            throw;
        }
    }

    private static void CheckView(string view, string[] roots, byte[] policyHash)
    {
        try
        {
            foreach (string root in roots)
            {
                SourcePolicy.CheckDirectory(view, root);
            }
        }
        catch (IOException error)
        {
            error.Data[typeof(SnapshotStatus)] = SnapshotStatus.SourceChanged;
            throw;
        }
        if (policyHash.Length != SHA256.HashSizeInBytes)
        {
            throw new InvalidDataException();
        }
    }

    internal static async Task<byte[]> SendArchiveAsync(string view, SourcePolicy policy, byte[] policyHash,
        Send send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        var roots = policy.RelativeRoots;
        CheckView(view, roots, policyHash);
        var excludes = policy.ArchiveExcludes();
        send(SnapshotWire.Magic, token);
        send(policyHash, token);

        var start = new ProcessStartInfo(Tool.Find("tar") ?? throw new IOException("GNU tar is required."))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = view,
        };
        start.Environment.Clear();
        // SnapshotScope.Matches uses the same byte-wise semantics as GNU tar in this locale.
        start.Environment["LC_ALL"] = "C";
        string[] arguments = ["--create", "--file=-", "--format=pax", "--numeric-owner", "--hard-dereference",
            "--one-file-system", "--pax-option=delete=atime,delete=ctime"];
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        if (excludes.Length > 0)
        {
            start.ArgumentList.Add("--anchored");
            start.ArgumentList.Add("--wildcards");
            start.ArgumentList.Add("--no-wildcards-match-slash");
            start.ArgumentList.Add("--no-unquote");
            foreach (string mask in excludes)
            {
                start.ArgumentList.Add("--exclude=" + mask);
            }
        }
        start.ArgumentList.Add("--");
        foreach (string root in roots)
        {
            start.ArgumentList.Add(root);
        }

        using var tar = Process.Start(start) ?? throw new IOException("Cannot start GNU tar.");
        using var cancel = token.Register(() =>
        {
            try
            {
                tar.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already stopped. Reap the child below.
            }
        });
        tar.StandardInput.Close();
        var diagnostics = DrainAsync(tar.StandardError.BaseStream);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[SnapshotWire.BlockLimit + sizeof(int)];
            long total = 0;
            int count;
            while ((count = await tar.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(sizeof(int)), token).ConfigureAwait(false)) > 0)
            {
                total = checked(total + count);
                hash.AppendData(buffer, sizeof(int), count);
                BinaryPrimitives.WriteInt32BigEndian(buffer, count);
                send(buffer.AsSpan(0, sizeof(int) + count), token);
            }

            await tar.WaitForExitAsync(token).ConfigureAwait(false);
            bool warned = await diagnostics.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (tar.ExitCode != 0 || warned || total == 0)
            {
                throw new IOException("GNU tar reported an incomplete archive.");
            }
            byte[] receipt = new byte[sizeof(int) + sizeof(long) + SHA256.HashSizeInBytes];
            BinaryPrimitives.WriteInt64BigEndian(receipt.AsSpan(sizeof(int)), total);
            hash.GetHashAndReset().CopyTo(receipt, sizeof(int) + sizeof(long));
            return receipt;
        }
        finally
        {
            try
            {
                if (!tar.HasExited)
                {
                    tar.Kill();
                }
            }
            catch (InvalidOperationException)
            {
                // The process exited concurrently.
            }
            await tar.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await diagnostics.ConfigureAwait(false);
        }
    }

    private static async Task<bool> DrainAsync(Stream stream)
    {
        byte[] buffer = new byte[4096];
        bool seen = false;
        while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0)
        {
            seen = true;
        }
        return seen;
    }
}
