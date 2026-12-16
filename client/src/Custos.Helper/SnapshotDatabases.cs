using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Databases;
using Custos.Core.Remote;
using Custos.Service.Platform;

namespace Custos.Helper;

/// <summary>One local instance per grant. A peer can request only an already approved opaque database id.</summary>
internal static partial class SnapshotDatabases
{
    internal static string[] Resolve(SnapshotScope scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        scope.Validate(scope.Roots?.FirstOrDefault() ?? "");
        if (SnapshotScope.Sqlite(scope.Engine))
        {
            return SnapshotSqlite.Resolve(scope, token);
        }
        return scope.Engine.Length == 0 ? [] : InspectAsync(scope, token).GetAwaiter().GetResult().Ids;
    }

    internal static string VerifiedMySqlSocket(SourcePolicy policy, CancellationToken token)
    {
        policy.Validate();
        if (policy.Scope is not { Engine: "mysql" or "mariadb" } scope)
        {
            throw Failure(SnapshotStatus.Refused);
        }
        var (instance, ids) = InspectAsync(scope, token).GetAwaiter().GetResult();
        if (!ids.SequenceEqual(policy.DatabaseIds!, StringComparer.Ordinal))
        {
            throw Failure(SnapshotStatus.SourceChanged);
        }
        return instance.Socket;
    }

    internal static void Verify(SourcePolicy policy, CancellationToken token)
    {
        if (policy.Scope is not { Engine.Length: > 0 } scope)
        {
            return;
        }
        policy.Validate();
        if (!Resolve(scope, token).SequenceEqual(policy.DatabaseIds!, StringComparer.Ordinal))
        {
            throw Failure(SnapshotStatus.SourceChanged);
        }
    }

    private static IOException Failure(SnapshotStatus status = SnapshotStatus.DatabaseFailed) =>
        new("The selected database could not be verified or exported.") { Data = { [typeof(SnapshotStatus)] = status } };

    private static async Task<(Endpoint Instance, string[] Ids)> InspectAsync(SnapshotScope scope, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var instance = Find(scope);
            using var output = new MemoryStream();
            await PumpAsync(Start(instance, scope, null), bytes =>
            {
                if (output.Length + bytes.Length >= SocketInventory.ByteLimit)
                {
                    throw Failure();
                }
                output.Write(bytes);
            }, limit.Token).ConfigureAwait(false);
            if (Find(scope) != instance)
            {
                throw Failure(SnapshotStatus.SourceChanged);
            }
            var inventory = SocketInventory.Parse(Encoding.ASCII.GetString(output.GetBuffer(), 0, (int)output.Length),
                scope.Engine == "postgresql", scope.Port);
            string cluster = inventory.Cluster;
            if (scope.Engine != "postgresql")
            {
                cluster += "\0" + DbFinder.LocalSchemaIdentity(inventory.DataDir, instance.Owner);
            }
            limit.Token.ThrowIfCancellationRequested();
            return (instance, Identities(scope, inventory, instance.Socket, instance.Owner, cluster));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Failure(SnapshotStatus.TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ex.Data[typeof(SnapshotStatus)] ??= SnapshotStatus.DatabaseFailed;
            throw;
        }
    }

    internal static string[] Identities(SnapshotScope scope, SocketInventory inventory, string socket, uint owner, string cluster)
    {
        bool postgres = scope.Engine == "postgresql";
        string version = inventory.Version;
        if (inventory.TooMany || string.IsNullOrWhiteSpace(version)
            || !postgres && version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) != (scope.Engine == "mariadb")
            || inventory.Databases.Distinct(inventory.CaseSensitiveNames ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
                .Count() != inventory.Databases.Count)
        {
            throw Failure(SnapshotStatus.SourceChanged);
        }
        string[] ids = new string[scope.Databases.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            string name = scope.Databases[i];
            string? oid = null;
            if (!inventory.Databases.Contains(name, StringComparer.Ordinal) || postgres && !inventory.Identities.TryGetValue(name, out oid))
            {
                throw Failure(SnapshotStatus.SourceChanged);
            }
            string identity = string.Create(CultureInfo.InvariantCulture,
                $"custos-helper-database-1\0{scope.Engine}\0{scope.Port}\0{owner}\0{socket}\0{cluster}\0{name}\0{oid}");
            ids[i] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
        return ids;
    }

    internal static async Task ExportAsync(SourcePolicy policy, byte[] pin, string id, SnapshotExport.Send send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        int index = policy.DatabaseIds is { } ids ? Array.IndexOf(ids, id) : -1;
        if (pin.Length != SHA256.HashSizeInBytes || index < 0 || SnapshotScope.Sqlite(policy.Scope?.Engine) || policy.Scope is not { Engine.Length: > 0 } scope
            || policy.DatabaseIds is not { } allowed)
        {
            throw Failure(SnapshotStatus.Refused);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));
        void Write(ReadOnlySpan<byte> bytes)
        {
            limit.Token.ThrowIfCancellationRequested();
            try
            {
                send(bytes, limit.Token);
            }
            catch (Exception ex)
            {
                ex.Data[typeof(SnapshotStatus)] = SnapshotStatus.TransferFailed;
                throw;
            }
        }

        try
        {
            var before = await InspectAsync(scope, limit.Token).ConfigureAwait(false);
            if (!before.Ids.SequenceEqual(allowed, StringComparer.Ordinal))
            {
                throw Failure(SnapshotStatus.SourceChanged);
            }

            // Only a local policy name reaches a tool, never the SSH command or a server-supplied path.
            var dump = Start(before.Instance, scope, scope.Databases[index]);
            long length = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await PumpAsync(dump, bytes =>
            {
                if (length == 0)
                {
                    // A slow peer cannot stall the interval between the last check and starting the utility.
                    Write(SnapshotWire.DatabaseMagic);
                    Write(pin);
                }
                Span<byte> size = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
                length = checked(length + bytes.Length);
                hash.AppendData(bytes);
                Write(size);
                Write(bytes);
            }, limit.Token).ConfigureAwait(false);

            // Never acknowledge partial output, a restarted socket, a changed binary or a replaced cluster.
            var after = await InspectAsync(scope, limit.Token).ConfigureAwait(false);
            if (after.Instance != before.Instance || !after.Ids.SequenceEqual(allowed, StringComparer.Ordinal))
            {
                throw Failure(SnapshotStatus.SourceChanged);
            }
            byte[] receipt = new byte[sizeof(int) + sizeof(long) + SHA256.HashSizeInBytes];
            BinaryPrimitives.WriteInt64BigEndian(receipt.AsSpan(sizeof(int)), length);
            hash.GetHashAndReset().CopyTo(receipt, sizeof(int) + sizeof(long));
            Write(receipt);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Failure(SnapshotStatus.TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ex.Data[typeof(SnapshotStatus)] ??= SnapshotStatus.DatabaseFailed;
            throw;
        }
    }
}
