using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Agent;

namespace Custos.Core.Monitor;

/// <summary>
/// What the agent keeps about its monitoring server (A.3): its own RSA key in <c>config\agent.key</c> (PKCS#8 under
/// local protection) and the binding in <c>config\server.json</c>. Every change is written at once, through a temporary file.
/// Thread-safe; the objects it returns are copies.
/// </summary>
public sealed class LinkStore
{
    public const string FileName = "server.json";
    public const string KeyFileName = "agent.key";

    /// <summary>Most entries kept in the lists that wait for the next configuration snapshot.</summary>
    private const int MaxNotes = 1000;

    private readonly string _directory;
    private readonly ISecretProtector _protector;
    private readonly Lock _lock = new();
    private readonly List<string> _problems = [];
    private LinkState _state = new();
    private RSA? _key;

    public LinkStore(string directory, ISecretProtector protector)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <summary>What went wrong while loading, for the log and the program window.</summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            lock (_lock)
            {
                return [.. _problems];
            }
        }
    }

    /// <summary>The agent key; made at the first start of the service.</summary>
    public RSA AgentKey
    {
        get
        {
            lock (_lock)
            {
                return _key ?? throw new InvalidOperationException("The agent identity has not been loaded.");
            }
        }
    }

    /// <summary>The public key of the agent, PEM.</summary>
    public string AgentPublicPem => MonitorCrypto.PublicPem(AgentKey);

    /// <summary>
    /// Load both files together. A configured server requires the existing binding, and any binding requires
    /// its original key. A failed read leaves the files intact and the store unavailable until a successful retry.
    /// </summary>
    public bool Load(bool expectBinding = false)
    {
        lock (_lock)
        {
            _problems.Clear();
            _key?.Dispose();
            _key = null;
            _state = new LinkState();
            string file = FileName;
            try
            {
                Directory.CreateDirectory(_directory);
                var state = ReadState(expectBinding);
                file = KeyFileName;
                _key = LoadKey(allowCreation: state is null);
                _state = state ?? new LinkState();
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or IOException
                or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                // Provider messages and JSON exceptions may contain private data.
                _problems.Add(Messages.Format(Messages.MonitorKeyUnreadable, file));
                return false;
            }
        }
    }

    public LinkState Get()
    {
        lock (_lock)
        {
            return Copy(_state);
        }
    }

    // Keep the command's binding check and its local outbox insert together. No host or network calls.
    internal Lock.Scope EnterBindingRead() => _lock.EnterScope();

    /// <summary>Change sites without ever exposing the old registration to the new address.</summary>
    internal bool TrySwitchAddress(ConfigStore config, string? url, Func<LinkState, bool> begin)
    {
        using var binding = config.EnterBindingChange();
        lock (_lock)
        {
            if (_key is null)
            {
                throw new InvalidOperationException("The agent identity has not been loaded.");
            }
            if (!begin(_state))
            {
                return false;
            }
            // Until the two files agree, leave no usable binding on disk. Readers of this
            // store wait for the outcome. Keep the old queue until the address is committed.
            var disconnected = new LinkState();
            Write(disconnected);
            try
            {
                config.SetServerUrl(url);
            }
            catch
            {
                // SetServerUrl also updates the task revision after persisting the address.
                // If only that last step failed it is no longer safe to restore the old binding.
                if (config.GetSettings().ServerUrl == url)
                {
                    _state = disconnected;
                }
                else
                {
                    Write(_state);
                }
                throw;
            }
            _state = disconnected;
            return true;
        }
    }

    /// <summary>Changes the state and writes it.</summary>
    public LinkState Update(Action<LinkState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return TryUpdate(state =>
        {
            change(state);
            return true;
        })!;
    }

    /// <summary>Keep configuration and grant stable together while rechecking an administrator's confirmation.</summary>
    internal LinkState? TryUpdateBinding(ConfigStore? config, Func<LinkState, bool> change)
    {
        if (config is null)
        {
            return TryUpdate(change);
        }
        using var binding = config.EnterBindingChange();
        return TryUpdate(change);
    }

    /// <summary>Validate and change the same snapshot. A rejected change writes nothing.</summary>
    internal LinkState? TryUpdate(Func<LinkState, bool> change)
    {
        lock (_lock)
        {
            if (_key is null)
            {
                throw new InvalidOperationException("The agent identity has not been loaded.");
            }

            var copy = Copy(_state);
            if (!change(copy))
            {
                return null;
            }
            Write(copy);
            _state = copy;
            return Copy(copy);
        }
    }

    /// <summary>The registration code as typed (A.3), or null if there is none or it cannot be read here.</summary>
    public string? GetCode()
    {
        string? stored;
        lock (_lock)
        {
            stored = _state.RegistrationCodeDpapi;
        }

        if (stored is null)
        {
            return null;
        }

        try
        {
            byte[] data = _protector.Unprotect(Convert.FromBase64String(stored));
            try
            {
                return Encoding.UTF8.GetString(data);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The locally protected registration code, for <see cref="LinkState.RegistrationCodeDpapi"/>.</summary>
    public string ProtectCode(string code)
    {
        byte[] data = Encoding.UTF8.GetBytes(code);
        try
        {
            return Convert.ToBase64String(_protector.Protect(data));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    /// <summary>A task changed (A.6): it goes into <c>changed</c> of the next snapshot.</summary>
    public void NoteChanged(TaskChangeNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        Update(state =>
        {
            state.Changed.RemoveAll(c => string.Equals(c.TaskId, note.TaskId, StringComparison.OrdinalIgnoreCase));
            state.Changed.Add(note);
            state.DeletedTaskIds.RemoveAll(id => string.Equals(id, note.TaskId, StringComparison.OrdinalIgnoreCase));
            Trim(state.Changed);
        });
    }

    public void NoteDeleted(string taskId, bool profile = false)
    {
        Update(state =>
        {
            state.Changed.RemoveAll(c => string.Equals(c.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
            // A.6 is a full snapshot. Omission already deletes a profile on a compatible server.
            // Never send its ID as a tombstone to a server which has not negotiated the profile.
            if (profile)
            {
                state.DeletedTaskIds.RemoveAll(id => string.Equals(id, taskId, StringComparison.OrdinalIgnoreCase));
            }
            else if (!state.DeletedTaskIds.Contains(taskId, StringComparer.OrdinalIgnoreCase))
            {
                state.DeletedTaskIds.Add(taskId);
            }

            Trim(state.DeletedTaskIds);
        });
    }

    /// <summary>A server edit replaced a version the server had not seen (A.4).</summary>
    public void NoteOverwritten(JsonElement task)
    {
        Update(state =>
        {
            state.Overwritten.Add(task.Clone());
            Trim(state.Overwritten);
        });
    }

    /// <summary>The server has the snapshot: forgets what it carried, keeps what came in meanwhile.</summary>
    public void SnapshotSent(LinkState sent) => TrySnapshotSent(sent, static () => true);

    internal bool TrySnapshotSent(LinkState sent, Func<bool> current)
    {
        ArgumentNullException.ThrowIfNull(sent);
        return TryUpdate(state =>
        {
            if (!current())
            {
                return false;
            }
            state.SentCarbonio = sent.IncludeCarbonio;
            state.SentProfiles = sent.IncludeProfiles;
            foreach (var note in sent.Changed)
            {
                state.Changed.RemoveAll(c => string.Equals(c.TaskId, note.TaskId, StringComparison.OrdinalIgnoreCase) && c.Revision == note.Revision);
            }

            state.DeletedTaskIds.RemoveAll(id => sent.DeletedTaskIds.Contains(id, StringComparer.OrdinalIgnoreCase));
            state.Overwritten.RemoveRange(0, Math.Min(sent.Overwritten.Count, state.Overwritten.Count));
            return true;
        }) is not null;
    }

    private static void Trim<T>(List<T> list)
    {
        if (list.Count > MaxNotes)
        {
            list.RemoveRange(0, list.Count - MaxNotes);
        }
    }

    private RSA LoadKey(bool allowCreation)
    {
        string path = Path.Combine(_directory, KeyFileName);
        string encoded;
        try
        {
            encoded = File.ReadAllText(path);
        }
        catch (FileNotFoundException) when (allowCreation)
        {
            // Partial restores may include the account file and a different machine's key.
            // Do not make that key authoritative by using it to create a fresh agent identity.
            if (Directory.EnumerateFiles(_directory).Any(file =>
                Path.GetFileName(file).StartsWith(ConfigStore.CredentialsFileName, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(file).StartsWith(KeyFileName + ".damaged-", StringComparison.OrdinalIgnoreCase)))
            {
                throw;
            }
            return CreateKey(path);
        }

        // A missing file inside the protector is never evidence of a first start.
        byte[] der = _protector.Unprotect(Convert.FromBase64String(encoded));
        try
        {
            var key = RSA.Create();
            try
            {
                key.ImportPkcs8PrivateKey(der, out int read);
                if (read != der.Length)
                {
                    throw new CryptographicException();
                }
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
        }
    }

    private RSA CreateKey(string path)
    {
        var key = MonitorCrypto.NewKey();
        try
        {
            byte[] pkcs8 = key.ExportPkcs8PrivateKey();
            try
            {
                WriteFile(path, Encoding.ASCII.GetBytes(Convert.ToBase64String(_protector.Protect(pkcs8))), overwrite: false);
                return key;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private LinkState? ReadState(bool required)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(_directory, FileName));
            return JsonSerializer.Deserialize(stream, MonitorJsonContext.Default.LinkState) ?? throw new JsonException();
        }
        catch (FileNotFoundException) when (!required)
        {
            return null;
        }
    }

    private void Write(LinkState state) =>
        WriteFile(Path.Combine(_directory, FileName), JsonSerializer.SerializeToUtf8Bytes(state, MonitorJsonContext.Default.LinkState));

    private static void WriteFile(string path, byte[] content, bool overwrite = true)
    {
        string temp = path + "." + Path.GetRandomFileName();
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        try
        {
            using (stream)
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static LinkState Copy(LinkState state) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(state, MonitorJsonContext.Default.LinkState), MonitorJsonContext.Default.LinkState)!;
}
