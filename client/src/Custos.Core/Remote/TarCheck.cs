using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Remote;

/// <summary>Local requirements for one replay of a v2 full set. Old pilot sets have file hashes
/// but no hash of the tar itself. They still require the isolated reader and the exact inventory.</summary>
internal sealed class SnapshotReplay
{
    private readonly Dictionary<string, ManifestFile>? _remaining;

    internal string Root { get; }
    internal string? Digest { get; }
    internal bool Missing => _remaining is { Count: > 0 };

    private SnapshotReplay(string root, string? digest, List<ManifestFile>? listing)
    {
        Root = root;
        Digest = digest;
        if (listing is null)
        {
            return;
        }

        if (listing.Count > SnapshotReceiver.Inventory.MaxMembers)
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }

        string absolute = "/" + root;
        _remaining = new Dictionary<string, ManifestFile>(listing.Count, StringComparer.Ordinal);
        foreach (var file in listing)
        {
            if (!file.InSet || file.Path.Length > 4097 || !RemotePath.IsUnder(file.Path, absolute)
                || file.Posix is not { Type: "d" or "l" or "f" } posix
                || file.Size < 0 || (posix.Type == "f" ? file.Sha256 is not { Length: 64 } : file.Size != 0 || file.Sha256 is not null)
                || !_remaining.TryAdd(RemotePath.Key(file), file))
            {
                throw new InvalidDataException(Messages.SnapshotReplayFailed);
            }
        }
        if (!_remaining.TryGetValue(absolute, out var first) || first.Posix?.Type != "d")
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
        if (digest is not { Length: 64 })
        {
            throw new BackupException(Messages.SnapshotReplayFailed);
        }
        return new SnapshotReplay(grant.RelativeRoot, digest, null);
    }

    internal static SnapshotReplay? ForStored(SetManifestHeader catalog, SetManifestHeader actual, List<ManifestFile> listing)
    {
        var before = catalog.Remote;
        var now = actual.Remote;
        if (before?.SnapshotMount is null && now?.SnapshotMount is null && before?.SnapshotMethod is null && now?.SnapshotMethod is null
            && before?.SnapshotTarSha256 is null && now?.SnapshotTarSha256 is null)
        {
            return null;
        }

        // Catalogs may outlive a manifest replacement. Never turn a snapshot into a v1 tar
        // or silently lose its digest when opening it a second time.
        if (before?.SnapshotMount is null || now?.SnapshotMount is null || before.SnapshotMount != now.SnapshotMount
            || before.SnapshotMethod != now.SnapshotMethod || now.SnapshotMethod is not null && now.SnapshotTarSha256 is null
            || before.SnapshotTarSha256 != now.SnapshotTarSha256 || now.SnapshotTarSha256 is { Length: not 64 }
            || actual.SourceKind != SourceKinds.Ssh || actual.BackupType != BackupTypes.Full || actual.InPlace
            || actual.Databases.Count != 0 || now.Roots is not [var root] || !before.Roots.SequenceEqual(now.Roots, StringComparer.Ordinal)
            || !Absolute(root) || now.SnapshotMount != "/" && !Absolute(now.SnapshotMount))
        {
            throw new InvalidDataException(Messages.SnapshotReplayFailed);
        }

        return new SnapshotReplay(root[1..], now.SnapshotTarSha256, listing);

        static bool Absolute(string path) => path.Length is >= 2 and <= 4096 && path.StartsWith('/')
            && !path.Any(char.IsControl) && path[1..].Split('/').All(s => s is not ("" or "." or ".."));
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
            _isolated = new IsolatedTarParser(new CheckedSink(snapshot, this), snapshot.Root, token);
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
