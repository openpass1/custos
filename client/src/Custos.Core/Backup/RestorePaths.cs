using Custos.Core.Destinations;

namespace Custos.Core.Backup;

/// <summary>Checks an entire mapped restore before writing. File and directory names may alias on the restore
/// volume even when both were distinct in the source and were safely stored under short names.</summary>
internal sealed class RestorePaths(Func<string, FilePathLimits> readLimits)
{
    private sealed record Entry(string Name, bool IsDirectory, Entry? Next);

    private readonly Dictionary<string, FilePathLimits> _limits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, Entry>> _children = new(StringComparer.Ordinal);
    // Look up volume semantics only for sibling names that might actually alias.
    private static readonly IEqualityComparer<string> PossibleAliases = FilePathMap.DestinationNames(new FilePathLimits
    {
        CaseSensitive = false,
        NormalizationSensitive = false,
    });

    public RestorePaths(INetworkSession session, CancellationToken cancellationToken) : this(root =>
    {
        using var target = new LocalStore(root, session: session);
        return target.GetPathLimits(cancellationToken: cancellationToken).Limits;
    })
    {
    }

    private FilePathLimits Limits(string root)
    {
        if (!_limits.TryGetValue(root, out var limits))
        {
            _limits[root] = limits = readLimits(root);
        }
        return limits;
    }

    public string? Add(string root, string destination, bool directory)
    {
        string absolute = Path.GetFullPath(destination);
        string relative = Path.GetRelativePath(root, absolute);
        if (Limits(root).Problem(root, relative == "." ? string.Empty : relative) is { } problem)
        {
            return problem;
        }

        string path = absolute;
        if (OperatingSystem.IsWindows() && Path.GetPathRoot(path) is { } drive)
        {
            // Different spellings of a drive letter/UNC share still name the same root.
            path = drive.ToUpperInvariant() + path[drive.Length..];
        }
        while (Path.GetDirectoryName(path) is { } parent)
        {
            if (!_children.TryGetValue(parent, out var siblings))
            {
                _children[parent] = siblings = new(PossibleAliases);
            }
            string name = Path.GetFileName(path);
            siblings.TryGetValue(name, out var first);
            for (var entry = first; entry is not null; entry = entry.Next)
            {
                if (string.Equals(entry.Name, name, StringComparison.Ordinal))
                {
                    if (entry.IsDirectory && directory)
                    {
                        return null; // Ancestors were already checked with this spelling.
                    }

                    throw Conflict(path);
                }

                // An existing mount below the restore root can differ from its parent.
                var limits = Limits(parent);
                if (limits.CaseSensitive is null && limits.NormalizationSensitive is null ||
                    FilePathMap.DestinationNames(limits).Equals(entry.Name, name))
                {
                    throw Conflict(path);
                }
            }

            siblings[name] = new Entry(name, directory, first);
            path = parent;
            directory = true;
        }

        return null;
    }

    private static InvalidDataException Conflict(string path) => new(Messages.Format(Messages.RestorePathConflict, path));
}
