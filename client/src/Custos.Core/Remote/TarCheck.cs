using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Remote;

/// <summary>Local requirements for one replay of a v2 full set. Old pilot sets have file hashes
/// but no hash of the tar itself. They still require the isolated reader and the exact inventory.</summary>
internal sealed class SnapshotReplay
{
    private readonly Dictionary<string, ManifestFile>? _remaining;

    internal SnapshotReceiver.Selection Selection { get; }
    internal string? Digest { get; }
    internal bool Missing => _remaining is { Count: > 0 };

    private SnapshotReplay(string mount, string[] roots, string[] excludes, bool extended, string? digest, List<ManifestFile>? listing,
        long remaining = long.MaxValue, string[]? relativeSqliteFiles = null)
    {
        Selection = new SnapshotReceiver.Selection(roots, excludes, extended, relativeSqliteFiles, mount);
        Digest = digest;
        if (listing is null)
        {
            return;
        }

        if (listing.Count > SnapshotReceiver.Inventory.MaxMembers)
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }

        var absolute = roots.Select(r => "/" + r).ToArray();
        _remaining = new Dictionary<string, ManifestFile>(listing.Count, StringComparer.Ordinal);
        foreach (var file in listing)
        {
            if (!file.InSet || file.Path is not { Length: >= 2 and <= 4097 } || !absolute.Any(root => RemotePath.IsUnder(file.Path, root))
                || file.Posix is not { Type: "d" or "l" or "f" } posix
                || file.Size < 0 || file.Size > remaining
                || (posix.Type == "f" ? !DigestValid(file.Sha256) : file.Size != 0 || file.Sha256 is not null)
                || file.PathBase64 is { Length: > 5464 })
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }

            remaining -= file.Size;
            var key = RemotePath.Key(file);
            byte[] path;
            try
            {
                path = RemotePath.FromKey(key);
            }
            catch (FormatException)
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
            if (path.Length is < 2 or > 4097 || path[0] != '/' || path.AsSpan().Contains((byte)0)
                || file.PathBase64 is not null && (RemotePath.Key(path) != key || RemotePath.Display(path) != file.Path)
                || Selection.Excluded(path.AsSpan(1)) || !_remaining.TryAdd(key, file))
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
        }
        if (absolute.Concat(Selection.SqliteParents.Select(p => "/" + p))
            .Any(root => !_remaining.TryGetValue(root, out var item) || item.Posix?.Type != "d"))
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }
    }

    internal static SnapshotReplay? ForNew(SnapshotGrant? grant, string? digest)
    {
        if (grant is null)
        {
            return null;
        }
        if (!DigestValid(digest))
        {
            throw new BackupException(Messages.SnapshotReplayFailed);
        }
        return new SnapshotReplay(grant.Mount, grant.RelativeRoots, grant.RelativeExcludes, grant.Scope is not null, digest, null,
            relativeSqliteFiles: grant.Scope?.RelativeSqliteFiles(grant.Mount));
    }

    internal static SnapshotReplay? ForStored(SetManifestHeader catalog, SetManifestHeader actual, List<ManifestFile> listing)
    {
        var before = catalog.Remote;
        var now = actual.Remote;
        if (!IsSnapshot(before) && !IsSnapshot(now))
        {
            if ((catalog.SourceKind == SourceKinds.Ssh || actual.SourceKind == SourceKinds.Ssh)
                && (catalog.Databases.Any(d => SnapshotScope.Sqlite(d.Engine)) || actual.Databases.Any(d => SnapshotScope.Sqlite(d.Engine))))
            {
                // Bash never produced SQLite files. Do not lose their validation by
                // dropping all snapshot fields from a remote manifest.
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
            return null;
        }

        // Catalogs may outlive a manifest replacement. Never turn a snapshot into a v1 tar
        // or silently lose its digest when opening it a second time.
        if (before?.SnapshotMount is null || now?.SnapshotMount is null || before.SnapshotMount != now.SnapshotMount
            || before.SnapshotMethod != now.SnapshotMethod || now.SnapshotMethod is not null && now.SnapshotTarSha256 is null
            || before.SnapshotTarSha256 != now.SnapshotTarSha256 || now.SnapshotTarSha256 is not null && !DigestValid(now.SnapshotTarSha256)
            || catalog.SourceKind != SourceKinds.Ssh || catalog.BackupType != BackupTypes.Full || catalog.InPlace
            || actual.SourceKind != SourceKinds.Ssh || actual.BackupType != BackupTypes.Full || actual.InPlace
            || now.Roots is not { Count: >= 1 and <= 16 } || !before.Roots.SequenceEqual(now.Roots, StringComparer.Ordinal)
            || !now.Roots.All(Absolute) || now.SnapshotMount != "/" && !Absolute(now.SnapshotMount)
            || !MatchingSelection(catalog, before, actual, now, out long remaining))
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }

        string[]? sqliteFiles = null;
        if (now.HelperVersion == "2.3")
        {
            // Database names are absolute Unix paths. The tar is relative to the approved
            // mount. Rebuild the same selection before using any path from a stored set.
            string prefix = now.SnapshotMount == "/" ? "" : now.SnapshotMount;
            var scope = new SnapshotScope([.. now.Roots.Select(r => prefix + r)],
                [.. now.SnapshotExcludes!.Select(e => prefix + "/" + e)], DbEngines.Sqlite, 0,
                [.. actual.Databases.Select(db => db.Name!)]);
            scope.Validate(scope.Roots[0]);
            sqliteFiles = scope.RelativeSqliteFiles(now.SnapshotMount);
        }

        return new SnapshotReplay(now.SnapshotMount, [.. now.Roots.Select(r => r[1..])], [.. now.SnapshotExcludes ?? []],
            now.SnapshotExcludes is not null, now.SnapshotTarSha256, listing, remaining, sqliteFiles);

        static bool Absolute(string path) => path is { Length: >= 2 and <= 4096 } && path.StartsWith('/')
            && !path.Any(char.IsControl) && path[1..].Split('/').All(s => s is not ("" or "." or ".."));
    }

    internal static bool IsSnapshot(ManifestRemote? remote) => remote is not null
        && (remote.SnapshotMount is not null || remote.SnapshotMethod is not null || remote.SnapshotTarSha256 is not null
            || remote.SnapshotExcludes is not null || remote.SnapshotDatabaseCount is not null || remote.HelperVersion is "2.2" or "2.3"
            || remote.SnapshotWindow is not null || remote.DatabaseWindow is not null);

    private static bool DigestValid(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    // Both endpoints are receiver-side UTC observations. The wall clock may have been reset.
    private static bool ValidWindow(string? value) => value is { Length: 67 } && value[33] == '/'
        && Utc(value[..33]) && Utc(value[34..]);

    private static bool Utc(string text) => text.EndsWith("+00:00", StringComparison.Ordinal)
        && DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool MatchingSelection(SetManifestHeader catalog, ManifestRemote before, SetManifestHeader actual, ManifestRemote now,
        out long remaining)
    {
        remaining = long.MaxValue;
        if (before.HelperVersion != now.HelperVersion || before.SnapshotDatabaseCount != now.SnapshotDatabaseCount
            || before.SnapshotWindow != now.SnapshotWindow || before.DatabaseWindow != now.DatabaseWindow
            || catalog.Databases.Count != actual.Databases.Count
            || (actual.Databases.Count > 0
                ? !ValidWindow(now.SnapshotWindow) || !ValidWindow(now.DatabaseWindow)
                : now.SnapshotWindow is not null || now.DatabaseWindow is not null))
        {
            return false;
        }
        bool sqlite = now.HelperVersion == "2.3";
        if (!sqlite && now.HelperVersion != "2.2")
        {
            return now.Roots.Count == 1 && before.SnapshotExcludes is null && now.SnapshotExcludes is null
                && now.SnapshotDatabaseCount is null && actual.Databases.Count == 0;
        }

        if (now.SnapshotMethod is not ("lvm" or "btrfs" or "zfs")
            || before.SnapshotExcludes is null || now.SnapshotExcludes is not { Count: <= 64 }
            || !before.SnapshotExcludes.SequenceEqual(now.SnapshotExcludes, StringComparer.Ordinal)
            || now.Roots.Count == 1 && now.SnapshotExcludes.Count == 0 && actual.Databases.Count == 0
            || now.SnapshotDatabaseCount is not (>= 0 and <= 64) || actual.Databases.Count != now.SnapshotDatabaseCount
            || sqlite && (actual.Databases.Count == 0 || now.SnapshotWindow != now.DatabaseWindow)
            || before.Host != now.Host || before.ConfigSha256 != now.ConfigSha256)
        {
            return false;
        }

        // The helper cannot supply filenames, a second engine or a dump of users and grants.
        // Recreate receiver-assigned names, including collisions, using the original order.
        var names = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
        for (int i = 0; i < actual.Databases.Count; i++)
        {
            var db = actual.Databases[i];
            var expected = catalog.Databases[i];
            if (db.Engine != actual.Databases[0].Engine || SnapshotScope.Sqlite(db.Engine) != sqlite
                || db.Server != now.Host || db.Name is not { } name
                || !SnapshotScope.ValidDatabase(db.Engine, name) || !names.Add(name)
                || db.File != SnapshotDatabaseClient.SetPath(db.Engine, name, used)
                || db.Ok != true || db.Error is not null || db.Bytes is not > 0 || db.Bytes > remaining || !DigestValid(db.Sha256)
                || sqlite && (db.Bytes > SnapshotDatabaseClient.MaxSqliteBytes || db.Bytes.Value % 512 != 0)
                || expected.Name != name || expected.Engine != db.Engine || expected.Server != db.Server || expected.File != db.File
                || expected.Ok != db.Ok || expected.Error != db.Error || expected.Bytes != db.Bytes || expected.Sha256 != db.Sha256)
            {
                return false;
            }
            remaining -= db.Bytes.Value;
        }
        return true;
    }

    internal void Check(TarMember member)
    {
        if (_remaining is null)
        {
            return;
        }

        string type = member.IsFile ? "f" : member.IsFolder ? "d" : "l";
        string? link = member.Link.Length == 0 ? null
            : Digest is null ? RemotePath.Display(member.Link) : RemotePath.Key(member.Link);
        if (!_remaining.Remove(member.Key, out var file) || file.Posix is not { } metadata || metadata.Type != type
            || file.Size != member.Size || file.ModifiedUtc != RemotePath.FromUnixTicks(member.MTimeTicks)
            || metadata.Mode != member.Mode || metadata.User != member.User || metadata.Group != member.Group
            || metadata.Uid != member.Uid || metadata.Gid != member.Gid || metadata.Link != link)
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }
    }
}

/// <summary>
/// Feeds a tar to the members of the derived class, with an isolated parser for v2 snapshots.
/// A damaged tar does not throw (an archive reader writes here from its own code): parsing stops and
/// <see cref="Broken"/> says why.
/// </summary>
public abstract class TarFeedStream : Stream, ITarSink
{
    private readonly TarParser? _parser;
    private readonly SnapshotReplay? _snapshot;
    private readonly IsolatedTarParser? _isolated;
    private readonly IncrementalHash? _rawHash;
    private bool _completed;

    private protected bool IsSnapshot => _snapshot is not null;

    protected TarFeedStream() : this(null, CancellationToken.None)
    {
    }

    private protected TarFeedStream(SnapshotReplay? snapshot, CancellationToken token)
    {
        if (snapshot is null)
        {
            _parser = new TarParser(this);
            return;
        }

        _snapshot = snapshot;
        try
        {
            _isolated = new IsolatedTarParser(new CheckedSink(snapshot, this), snapshot.Selection, token);
            if (snapshot.Digest is not null)
            {
                _rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Broken = Messages.SnapshotReplayFailed;
        }
    }

    private sealed class CheckedSink(SnapshotReplay snapshot, ITarSink sink) : ITarSink
    {
        public void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            snapshot.Check(member);
            sink.MemberStart(member, header);
        }

        public void MemberData(ReadOnlySpan<byte> data) => sink.MemberData(data);
        public void MemberEnd() => sink.MemberEnd();
    }

    /// <summary>Why the tar could not be followed to its end; null while all is well.</summary>
    public string? Broken { get; private set; }

    /// <summary>The two zero blocks at the end were read.</summary>
    public bool Ended => _isolated?.Ended ?? _parser?.Ended ?? false;

    /// <summary>Bytes of the tar so far.</summary>
    public long Bytes => _isolated?.Position ?? _parser?.Position ?? 0;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => Bytes;

    public override long Position
    {
        get => Bytes;
        set => throw new NotSupportedException();
    }

    /// <summary>Null if the tar was whole, or why not (it broke off, or is damaged).</summary>
    public string? Problem => Broken ?? (_snapshot is not null && !_completed ? Messages.SnapshotReplayFailed
        : Ended ? null : Messages.Format(Messages.RemoteTarCut, Bytes));

    public abstract void MemberStart(TarMember member, ReadOnlySpan<byte> header);

    public abstract void MemberData(ReadOnlySpan<byte> data);

    public abstract void MemberEnd();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (Broken is not null)
        {
            return;
        }

        try
        {
            if (_snapshot is not null)
            {
                _isolated!.Write(buffer);
                _rawHash?.AppendData(buffer);
            }
            else
            {
                _parser!.Write(buffer);
            }
        }
        catch (Exception ex) when (_snapshot is not null && ex is (InvalidDataException or IOException))
        {
            Broken = Messages.SnapshotReplayFailed;
        }
        catch (InvalidDataException ex)
        {
            Broken = ex.Message;
        }
    }

    // Consume every byte including padding. Two zero blocks alone are insufficient to
    // authorize publication, even if all individual file hashes match.
    internal void CompleteSnapshot()
    {
        if (Broken is not null || _snapshot is null || _completed)
        {
            return;
        }

        try
        {
            _isolated!.Complete();
            if (_snapshot.Missing || _rawHash is not null && !string.Equals(
                SetManifest.ToHex(_rawHash.GetHashAndReset()), _snapshot.Digest, StringComparison.OrdinalIgnoreCase))
            {
                Broken = Messages.SnapshotReplayFailed;
            }
            _completed = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Broken = Messages.SnapshotReplayFailed;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isolated?.Dispose();
            _rawHash?.Dispose();
        }
        base.Dispose(disposing);
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// Checks the tar of a set (files.tar) without unpacking it: every file it should hold (by key, with the SHA-256 of
/// the manifest) is hashed and compared. Used by the verification of sets of Linux servers (section 6.5).
/// </summary>
public sealed class TarCheckStream : TarFeedStream
{
    private readonly IReadOnlyDictionary<string, string> _expected;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private TarMember? _member;
    private string? _differs;

    public TarCheckStream(IReadOnlyDictionary<string, string> expected) : this(expected, null, CancellationToken.None)
    {
    }

    internal TarCheckStream(IReadOnlyDictionary<string, string> expected, SnapshotReplay? snapshot, CancellationToken token)
        : base(snapshot, token)
    {
        _expected = expected ?? throw new ArgumentNullException(nameof(expected));
    }

    /// <summary>Null if the tar is whole and holds every expected file with its SHA-256, or the first problem.</summary>
    public string? Finish()
    {
        CompleteSnapshot();
        if (_differs is not null)
        {
            return _differs;
        }

        if (Problem is { } problem)
        {
            return Messages.Format(Messages.VerifyFileProblem, BackupEngine.RemoteTarName, problem);
        }

        string? missing = _expected.Keys.FirstOrDefault(k => !_seen.Contains(k));
        return missing is null ? null : IsSnapshot ? Messages.SnapshotReplayFailed
            : Messages.Format(Messages.VerifyFileProblem, RemotePath.Display(missing), Messages.VerifyFileMissing);
    }

    public override void MemberStart(TarMember member, ReadOnlySpan<byte> header)
    {
        ArgumentNullException.ThrowIfNull(member);
        _member = member.IsFile && _expected.ContainsKey(member.Key) ? member : null;
    }

    public override void MemberData(ReadOnlySpan<byte> data)
    {
        if (_member is not null)
        {
            _hash.AppendData(data);
        }
    }

    public override void MemberEnd()
    {
        if (_member is not { } member)
        {
            return;
        }

        string key = member.Key;
        string hash = SetManifest.ToHex(_hash.GetHashAndReset());
        _member = null;
        if (_seen.Add(key) && !string.Equals(hash, _expected[key], StringComparison.OrdinalIgnoreCase))
        {
            _differs ??= IsSnapshot ? Messages.SnapshotReplayFailed
                : Messages.Format(Messages.VerifyFileProblem, RemotePath.Display(member.AbsolutePath), Messages.VerifyContentDiffers);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
