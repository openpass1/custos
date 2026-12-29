#if CUSTOS_MAC || CUSTOS_LINUX
using System.Runtime.InteropServices;
using System.Security.Cryptography;
#if CUSTOS_LINUX
using System.Text.Json;
#endif
using Custos.Core.Agent;
using Custos.Core.Monitor;

namespace Custos.Service.Platform;

/// <summary>The CK1 credential format shared by the Linux and macOS agents.</summary>
internal abstract class UnixSecretProtector(KeyStore store) : ISecretProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Header = "CK1"u8.ToArray();

    public byte[] Protect(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] result = new byte[Header.Length + NonceSize + TagSize + data.Length];
        Header.CopyTo(result, 0);
        var nonce = result.AsSpan(Header.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(store.GetForWrite(), TagSize);
        aes.Encrypt(nonce, data, result.AsSpan(Header.Length + NonceSize + TagSize), result.AsSpan(Header.Length + NonceSize, TagSize), Header);
        return result;
    }

    public byte[] Unprotect(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < Header.Length + NonceSize + TagSize || !data.AsSpan(0, Header.Length).SequenceEqual(Header))
        {
            throw new CryptographicException("Not protected by this computer.");
        }

        return store.Read(key =>
        {
            byte[] plain = new byte[data.Length - Header.Length - NonceSize - TagSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data.AsSpan(Header.Length, NonceSize), data.AsSpan(Header.Length + NonceSize + TagSize), data.AsSpan(Header.Length + NonceSize, TagSize), plain, Header);
            return plain;
        });
    }
}

internal interface IKeychain
{
    /// <summary>Null only for errSecItemNotFound. An inaccessible item is an error.</summary>
    byte[]? Find();
    void Add(byte[] key);
}

internal sealed class KeyStore(string directory, IKeychain? keychain = null)
{
    private const int KeySize = 32;
    private readonly Lock _lock = new();
    private byte[]? _key;
    private bool _awaitingRead;
    private bool _fileBacked;

    // An ad-hoc macOS replacement cannot assume access to a System keychain item. Only
    // accept a file the running service actually used and could still reopen on restart.
    // This probe must never initialize a store, change the cached key or query Keychain.
    internal bool HasCurrentFileKey()
    {
        lock (_lock)
        {
            if (!_fileBacked || _key is null || _awaitingRead)
            {
                return false;
            }

            var uid = Native.geteuid();
            if (Path.GetDirectoryName(directory) is not { } parent
                || Native.Stat(parent) is not { } data || data.Uid != uid || (data.Mode & 0xf012) != 0x4000
                || Native.Stat(directory) is not { Mode: 0x41c0 } config || config.Uid != uid) // directory, 0700
            {
                return false; // No symlinks or directories writable by other users.
            }

            string path = Path.Combine(directory, "credentials.key");
            if (Native.Stat(path) is not { } stat || !PrivateKeyFile(stat))
            {
                return false;
            }

            Span<byte> candidate = stackalloc byte[KeySize];
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length != KeySize)
                {
                    return false;
                }
                file.ReadExactly(candidate);
                return CryptographicOperations.FixedTimeEquals(candidate, _key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidate);
            }
        }
    }

    private static bool PrivateKeyFile((uint Uid, uint Gid, uint Mode) stat) =>
        stat.Mode is 0x8100 or 0x8180 && stat.Uid == Native.geteuid(); // regular file, 0400 or 0600

    internal byte[] Read(Func<byte[], byte[]> decrypt)
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return decrypt(_key);
            }

            // Even a key of the right size can be the wrong one. Authenticate the first record before
            // caching a key or allowing writes. A later retry can read the original key once restored.
            _awaitingRead = true;
            byte[] candidate = Load(create: false);
            try
            {
                byte[] result = decrypt(candidate);
                _key = candidate;
                _awaitingRead = false;
                return result;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(candidate);
                throw;
            }
        }
    }

    internal byte[] GetForWrite()
    {
        lock (_lock)
        {
            if (_awaitingRead)
            {
                throw new CryptographicException("Cannot verify the original CUSTOS credentials key.");
            }
            return _key ??= Load(create: true);
        }
    }

    private byte[] Load(bool create)
    {
        try
        {
            return LoadCore(create);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new CryptographicException("Cannot access the CUSTOS credentials key.", ex);
        }
    }

    private byte[] LoadCore(bool create)
    {
        _fileBacked = false;
        string path = Path.Combine(directory, "credentials.key");
        // File.Exists also returns false for access errors. Only ENOENT permits trying the System keychain.
        if (Native.Stat(path) is { } stat)
        {
            if (!PrivateKeyFile(stat))
            {
                throw new CryptographicException("Unexpected credentials.key file or permissions.");
            }

            using var file = File.OpenRead(path);
            if (file.Length != KeySize)
            {
                throw new CryptographicException("Damaged credentials.key file.");
            }

            byte[] stored = new byte[KeySize];
            file.ReadExactly(stored);
            _fileBacked = true;
            return stored;
        }
        if (Marshal.GetLastPInvokeError() != 2)
        {
            throw new CryptographicException("Cannot inspect credentials.key.");
        }

        if (keychain?.Find() is { } found)
        {
            return found.Length == KeySize ? found : throw new CryptographicException("Invalid CUSTOS keychain item.");
        }

        if (!create)
        {
            throw new CryptographicException("The CUSTOS credentials key is missing.");
        }

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Directory.EnumerateFileSystemEntries(directory).Any(HasProtectedState))
        {
            throw new CryptographicException("The credentials key for this CUSTOS installation is missing.");
        }

        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            if (keychain is not null)
            {
                keychain.Add(key);
            }
            else
            {
                WriteNewFile(path, key);
                _fileBacked = true;
            }

            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    // Include backups and files set aside by previous versions. server-setup.json can exist on a fresh install.
    private static bool HasProtectedState(string path)
    {
        string name = Path.GetFileName(path);
#if CUSTOS_LINUX
        if (name.Equals(ConfigStore.TasksFileName, StringComparison.OrdinalIgnoreCase)
            || name.Equals(ConfigStore.TasksFileName + ".bak", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(ConfigStore.TasksFileName + ".damaged", StringComparison.OrdinalIgnoreCase))
        {
            return HasTemplateHistory(path);
        }
#endif
        if (name.Equals("helper-v2", StringComparison.OrdinalIgnoreCase)
            || name.Equals("workspace-databases", StringComparison.OrdinalIgnoreCase)
            || name.Equals("application-presets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("applications", StringComparison.OrdinalIgnoreCase))
        {
            // Some writers open a temporary file before protecting their first record.
            return Native.Stat(path) is not { } entry || (entry.Mode & 0xf000) != 0x4000
                || Directory.EnumerateFileSystemEntries(path).Any(file => Path.GetExtension(file) is ".bin" or ".connection" or ".permission");
        }

        return name.StartsWith(LinkStore.KeyFileName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(LinkStore.FileName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(ConfigStore.CredentialsFileName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("application-profiles.bin", StringComparison.OrdinalIgnoreCase);
    }

#if CUSTOS_LINUX
    // Ordinary tasks can predate the first key. A single template history entry,
    // even in a backup, can be the only remaining record protected by the lost key.
    private static bool HasTemplateHistory(string path)
    {
        // Pin a regular file before reading. Never follow a link or open a FIFO.
        using var stream = Native.OpenProfile(path);
        try
        {
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            return root.ValueKind != JsonValueKind.Object
                || root.TryGetProperty("template_history", out var history) && history.ValueKind != JsonValueKind.Null
                && (history.ValueKind != JsonValueKind.Object || history.GetPropertyCount() != 0);
        }
        catch (JsonException)
        {
            // A damaged or ambiguous file cannot establish that the store is empty.
            return true;
        }
    }
#endif

    private static void WriteNewFile(string path, byte[] key)
    {
        string temporary = path + "." + Path.GetRandomFileName();
        var file = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        try
        {
            using (file)
            {
                file.Write(key);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
#endif
