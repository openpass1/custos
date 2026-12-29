using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>Shared by publication and recovery. Each regular file must bind to specific bytes, even when
/// inherited. Consume the counters rather than summing untrusted sizes that could overflow.</summary>
internal sealed class RecoveryCoverage
{
    private readonly bool _full;
    private readonly bool _mapped;
    private long _files;
    private long _stored;
    private long _bytes;
    private bool _valid;

    internal RecoveryCoverage(SetManifestHeader header)
    {
        _full = header.BackupType == BackupTypes.Full;
        _mapped = header.IsMappedPaths;
        _files = header.FileCount;
        _stored = header.SetFileCount;
        _bytes = header.SetBytes;
        _valid = header.BackupType is BackupTypes.Full or BackupTypes.Incremental or BackupTypes.Differential
            && header.Application is null && header.Remote is null && header.SourceKind is null && !header.InPlace
            && RunStatuses.IsSuccessful(header.Status) && !SetCatalog.IsIncomplete(header);
        // Dumps contribute to the total file count and stored bytes, but not to SetFileCount.
        foreach (var dump in header.Databases)
        {
            if (dump.Ok != true || dump.Bytes is not long size || size <= 0 || !HasDigest(dump.Sha256)
                || _files <= 0 || size > _bytes)
            {
                _valid = false;
                break;
            }
            _files--;
            _bytes -= size;
        }
    }

    internal void Add(ManifestFile file)
    {
        if (!_valid)
        {
            return;
        }
        if (file.Posix is not null || file.PathBase64 is not null)
        {
            _valid = false;
            return;
        }
        if (file.IsDirectory)
        {
            _valid = _mapped && file.InSet && file.Size == 0;
            return;
        }
        if (file.Size < 0 || !HasDigest(file.Sha256) || _files <= 0 || (_full && !file.InSet)
            || (file.InSet && (_stored <= 0 || file.Size > _bytes)))
        {
            _valid = false;
            return;
        }
        _files--;
        if (file.InSet)
        {
            _stored--;
            _bytes -= file.Size;
        }
    }

    internal bool Complete => _valid && _files == 0 && _stored == 0 && _bytes == 0;

    private static bool HasDigest(string? text)
    {
        if (text is not { Length: 64 })
        {
            return false;
        }
        foreach (char c in text)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }
        return true;
    }
}
