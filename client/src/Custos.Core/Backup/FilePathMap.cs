using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Destinations;

namespace Custos.Core.Backup;

/// <summary>Assigns each logical name a unique physical file or folder in one plain backup set.</summary>
public sealed class FilePathMap
{
    public static bool IsUnix => CustosEdition.IsLinux || CustosEdition.IsMac;

    /// <summary>SetCatalog looks up the archive manifest without regard to case on every platform.</summary>
    private static bool IsReservedArchivePath(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return member.StartsWith(SetManifest.FileName, StringComparison.OrdinalIgnoreCase)
            && (member.Length == SetManifest.FileName.Length || member[SetManifest.FileName.Length] == Path.DirectorySeparatorChar);
    }

    /// <summary>A mirror has no path mapping to move the user's data out of its own working paths.</summary>
    private static bool IsReservedMirrorPath(string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        return Reserved(relative) || relative.EndsWith(BackupEngine.TempSuffix, StringComparison.OrdinalIgnoreCase)
            || (relative.StartsWith(BackupEngine.MirrorBinName, StringComparison.OrdinalIgnoreCase)
                && (relative.Length == BackupEngine.MirrorBinName.Length || relative[BackupEngine.MirrorBinName.Length] == Path.DirectorySeparatorChar));
    }

    /// <summary>Check a logical name before any store can reinterpret it or replace it with a service file.</summary>
    public static string? StorageNameProblem(string member, bool archive, bool mirror, bool remote, bool ftp)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (archive)
        {
            if (IsUnix && !PortableMember(member))
            {
                return Messages.Format(Messages.CopyPathArchiveCannotRepresent, member);
            }
            return IsReservedArchivePath(member) ? Messages.Format(Messages.CopyPathCollision, member) : null;
        }

        // RemoteStore treats both separators as path syntax. A backslash is data on POSIX.
        if (remote && ((Path.DirectorySeparatorChar == '/' && member.Contains('\\', StringComparison.Ordinal))
            || (ftp && (member.Contains('\r', StringComparison.Ordinal) || member.Contains('\n', StringComparison.Ordinal)))))
        {
            return Messages.Format(Messages.CopyPathCannotRepresent, member);
        }
        return (mirror && IsReservedMirrorPath(member)) || (remote && Reserved(member))
            ? Messages.Format(Messages.CopyPathCollision, member) : null;
    }

    /// <summary>Archive members are interpreted using both POSIX and Windows separators by ZIP/7z and restore.</summary>
    public static bool PortableMember(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        return !relativePath.Contains('\\', StringComparison.Ordinal) && Archives.ArchivePaths.IsSafeRelative(relativePath);
    }

    internal sealed class DestinationSpellingConflict(string path) : IOException(Messages.Format(Messages.CopyPathCollision, path));

    // Identity of source entries is independent of the destination's rules.
    private static StringComparer Names => PathNames.Comparer;

    /// <summary>Unknown equivalences are treated as collisions until a destination can distinguish the names.</summary>
    public static IEqualityComparer<string> DestinationNames(FilePathLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (!IsUnix && limits.CaseSensitive is null && limits.NormalizationSensitive is null)
        {
            return StringComparer.OrdinalIgnoreCase;
        }
        var comparison = limits.CaseSensitive == true ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        return limits.NormalizationSensitive == true ? comparison : new CanonicalNames(comparison);
    }

    private sealed class CanonicalNames(StringComparer spelling) : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && spelling.Equals(left.Normalize(), right.Normalize());

        public int GetHashCode(string value) => spelling.GetHashCode(value.Normalize());
    }
    private readonly FilePathLimits _limits;
    private readonly string _root;
    private readonly bool _adapt;
    private readonly Func<string, bool>? _exists;
    private readonly Dictionary<string, bool> _entries = new(Names);
    private readonly Dictionary<string, string> _mapped = new(Names);
    private readonly Dictionary<string, string> _owners;
    private readonly HashSet<string> _reservedSpellings;
    private readonly Dictionary<string, string> _previous = new(Names);
    private string? _overflow;

    internal FilePathMap(FilePathLimits limits, string root, bool adapt, IEnumerable<(string Path, bool IsDirectory)> entries,
        Func<string, bool>? exists = null, IEnumerable<ManifestFile>? previous = null, CancellationToken cancellation = default)
    {
        _limits = limits;
        _root = root;
        _adapt = adapt;
        _exists = exists;
        var physicalNames = DestinationNames(limits);
        _owners = new(physicalNames);
        _reservedSpellings = new(physicalNames);
        // A shared (in-place) destination may already contain our aliases, as well as unrelated user files.
        foreach (var file in previous ?? [])
        {
            if (file.PhysicalPath is { } physical)
            {
                _previous.Add(file.Path, physical);
            }
            string location = file.PhysicalPath ?? file.Path;
            if (!_owners.TryAdd(location, file.Path))
            {
                throw new DestinationSpellingConflict(location);
            }
        }

        foreach (var (path, folder) in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((adapt || IsUnix) && !SetManifest.IsSafeMappedPath(path, IsUnix))
            {
                throw new IOException(Messages.Format(Messages.CopyPathCannotRepresent, path));
            }
            RegisterEntry(_entries, path, folder);
        }

        _reservedSpellings.UnionWith(_entries.Keys);

        // All original sibling names are reserved before picking the first alias. Parents sort before descendants.
        foreach (string logical in _entries.Keys.OrderBy(p => p, Names))
        {
            cancellation.ThrowIfCancellationRequested();
            string assigned = Assign(logical, _entries[logical]);
            if (!Names.Equals(assigned, logical))
            {
                _mapped.Add(logical, assigned);
            }
            _owners[assigned] = logical;
        }
    }

    /// <summary>A possible spelling before other names in the same set have been reserved.</summary>
    public static string Preview(FilePathLimits limits, string absoluteRoot, string logical, bool isDirectory) =>
        new FilePathMap(limits, absoluteRoot, true, [(logical, isDirectory)]).Resolve(logical);

    /// <summary>Fits the set folder itself, before the destination resolves clashes with other set names.</summary>
    public static string SetName(FilePathLimits limits, string absoluteRoot, string expanded, bool adapt)
    {
        if (Problem(limits, absoluteRoot, expanded, true) is not { } problem)
        {
            return expanded;
        }
        if (!adapt)
        {
            throw new IOException(Messages.Format(Messages.CopyPathProblem, expanded, problem));
        }
        var map = new FilePathMap(limits, absoluteRoot, true, []);
        return map.Alias(string.Empty, string.Empty, expanded, expanded, true, preserveStem: true)
            ?? throw new IOException(Messages.Format(Messages.CopyPathNoRoom, expanded, absoluteRoot));
    }

    /// <summary>A tight total path budget applies to descendants too. The in-place marker keeps the final
    /// directory name short during the entire transfer on such destinations.</summary>
    public static bool StageUnderPartialName(FilePathLimits limits, string root, string setName)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return limits.MaxPathUtf8 is null && limits.MaxPathUtf16 is not < 32767 &&
            limits.Problem(root, setName + SetCatalog.PartialSuffix) is null;
    }

    public static string UniqueSetName(FilePathLimits limits, string root, string requested, bool adapt, IReadOnlySet<string> taken)
    {
        for (int i = 1; ; i++)
        {
            string numbered = i == 1 ? requested : SetNaming.Numbered(requested, i);
            string candidate = SetName(limits, root, numbered, adapt);
            if (!SetNaming.IsTaken(taken, candidate))
            {
                return candidate;
            }
        }
    }

    public string Resolve(string logical) => _mapped.GetValueOrDefault(logical, logical);

    internal bool CanAdapt => _adapt;

    internal bool IsMapped(string logical) => _mapped.ContainsKey(logical);

    internal bool AlreadyOwned(string logical) =>
        _previous.TryGetValue(logical, out string? previous) && Names.Equals(Resolve(logical), previous);

    // Used only after a filesystem rejects an actual operation with a confirmed length error.
    internal string Overflow(string logical, bool folder)
    {
        _overflow ??= OverflowFolder();
        string flat = Alias(_overflow, null, logical, Path.GetFileName(logical), folder, preserveStem: false)
            ?? throw new IOException(Messages.Format(Messages.CopyPathNoRoom, logical, _root));
        _mapped[logical] = flat;
        _owners[flat] = logical;
        return flat;
    }

    // A folder may be shared by two inputs. A file must have exactly one owner and
    // cannot also be a parent, including when empty directories are omitted.
    internal static void RegisterEntry(Dictionary<string, bool> entries, string path, bool folder)
    {
        string? parent = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(parent))
        {
            if (!entries.TryAdd(parent, true))
            {
                if (!entries[parent])
                {
                    throw new IOException(Messages.Format(Messages.CopyPathCollision, parent));
                }
                break;
            }
            parent = Path.GetDirectoryName(parent);
        }
        if (!entries.TryAdd(path, folder) && !(folder && entries[path]))
        {
            throw new IOException(Messages.Format(Messages.CopyPathCollision, path));
        }
    }

    private string Assign(string logical, bool folder)
    {
        string logicalParent = Path.GetDirectoryName(logical) ?? string.Empty;
        string parent = Resolve(logicalParent);
        string name = Path.GetFileName(logical);
        string natural = Path.Combine(parent, name);

        if (_adapt && _previous.TryGetValue(logical, out string? previous) && Problem(previous, folder) is null)
        {
            return previous;
        }

        string? reason = Problem(natural, folder);
        if (reason is null && Available(natural, logical, checkDisk: !Names.Equals(natural, logical)))
        {
            return natural;
        }

        if (!_adapt)
        {
            if (reason is null)
            {
                throw new DestinationSpellingConflict(logical);
            }
            throw new IOException(reason);
        }

        // A long component gets a readable alias in its own folder; keep the extension whenever it fits.
        if (ComponentTooLong(name) || reason is null || Reserved(natural) ||
            (_limits.UsesWindowsNames == true && !FilePathLimits.IsWindowsCompatibleName(name)))
        {
            string? shortened = Alias(parent, logicalParent, logical, name, folder, preserveStem: true);
            if (shortened is not null)
            {
                return shortened;
            }
        }

        // The parent path itself (or the temporary name inside it) may already exceed the path budget.
        // Flatten each overflow item independently, so even many levels below the first overflow stay writable.
        _overflow ??= OverflowFolder();
        string? flat = Alias(_overflow, null, logical, name, folder, preserveStem: false);
        return flat ?? throw new IOException(Messages.Format(Messages.CopyPathNoRoom, logical, _root));
    }

    private string? Problem(string relative, bool folder) => Problem(_limits, _root, relative, folder);

    /// <summary>Checks an output and the temporary sibling required to write a file there.</summary>
    public static string? Problem(FilePathLimits limits, string root, string relative, bool folder)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (Reserved(relative))
        {
            return Messages.Format(Messages.CopyPathCollision, relative);
        }
        string? problem = limits.Problem(root, relative);
        if (problem is null && !folder)
        {
            string parent = Path.GetDirectoryName(relative) ?? string.Empty;
            problem = limits.Problem(root, Path.Combine(parent, BackupEngine.TemporaryNameExample));
        }
        return problem;
    }

    private bool ComponentTooLong(string name) =>
        (_limits.MaxComponentUtf16 is { } chars && name.Length > chars) ||
        (_limits.MaxComponentUtf8 is { } bytes && Encoding.UTF8.GetByteCount(name) > bytes);

    private bool Available(string physical, string logical, bool checkDisk)
    {
        if (Reserved(physical))
        {
            return false;
        }
        return _owners.TryGetValue(physical, out string? owner) ? Names.Equals(owner, logical)
            : !checkDisk || _exists?.Invoke(physical) != true;
    }

    internal static bool Reserved(string relative)
    {
        int slash = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        string first = slash == -1 ? relative : relative[..slash];
        return first.Equals(SetManifest.FileName, StringComparison.OrdinalIgnoreCase) || first.Equals(UnfinishedMarker.FileName, StringComparison.OrdinalIgnoreCase) ||
            first.StartsWith(DestinationStore.ProbePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private string OverflowFolder()
    {
        for (int i = 0; i < 256; i++)
        {
            string name = i == 0 ? "_custos-long" : "_custos-long-" + i.ToString(CultureInfo.InvariantCulture);
            if (!_reservedSpellings.Contains(name) && !_owners.ContainsKey(name) && _exists?.Invoke(name) != true && _limits.Problem(_root, name) is null)
            {
                _owners.Add(name, string.Empty);
                return name;
            }
        }
        throw new IOException(Messages.Format(Messages.CopyPathNoRoom, "_custos-long", _root));
    }

    private string? Alias(string parent, string? logicalParent, string logical, string name, bool folder, bool preserveStem)
    {
        // POSIX sources can contain Win32 punctuation and DOS device names. Keep the readable portion where possible.
        if (_limits.UsesWindowsNames == true && !FilePathLimits.IsWindowsCompatibleName(name))
        {
            name = SetNaming.CleanName(name).TrimEnd(' ', '.');
        }
        string extension = folder ? string.Empty : Path.GetExtension(name);
        string stem = name[..(name.Length - extension.Length)];
        // Including the full logical path distinguishes files and folders whose physical ancestors coincide.
        for (int attempt = 0; attempt < 256; attempt++)
        {
            byte[] data = Encoding.UTF8.GetBytes(logical + "\0" + attempt.ToString(CultureInfo.InvariantCulture));
            string suffix = "~" + Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant();
            if (Problem(Path.Combine(parent, suffix + extension), folder) is not null)
            {
                extension = string.Empty;
                if (Problem(Path.Combine(parent, suffix), folder) is not null)
                {
                    return null;
                }
            }

            // Binary-search UTF-8/UTF-16 budgets on text-element boundaries. The expanded form never splits a rune.
            int keep = 0;
            if (preserveStem)
            {
                int[] boundaries = StringInfo.ParseCombiningCharacters(stem);
                int low = 0;
                int high = boundaries.Length;
                while (low < high)
                {
                    int mid = low + (high - low + 1) / 2;
                    int end = mid == boundaries.Length ? stem.Length : boundaries[mid];
                    if (Problem(Path.Combine(parent, stem[..end] + suffix + extension), folder) is null)
                    {
                        low = mid;
                    }
                    else
                    {
                        high = mid - 1;
                    }
                }
                keep = low == boundaries.Length ? stem.Length : boundaries[low];
            }
            string candidate = stem[..keep] + suffix + extension;
            string relative = Path.Combine(parent, candidate);
            if ((logicalParent is null || !_reservedSpellings.Contains(Path.Combine(logicalParent, candidate))) && Available(relative, logical, checkDisk: true))
            {
                return relative;
            }
            // A source named like a reserved internal file can still be saved using the hash alone.
            if (Reserved(relative))
            {
                preserveStem = false;
            }
        }
        return null;
    }
}
