namespace Custos.Service.Platform;

/// <summary>GNU tar preserves links. Check that the archive can also supply what a mail volume reads through them.</summary>
internal static class CarbonioMailLinks
{
    internal static void Validate(string snapshotRoot, IReadOnlyList<string> mailRoots, IReadOnlyList<string> archiveRoots,
        CancellationToken token)
    {
        var pending = new Stack<(string Directory, bool Leaving)>();
        var active = new HashSet<string>(StringComparer.Ordinal);
        var finished = new HashSet<string>(StringComparer.Ordinal);
        foreach (string volume in mailRoots)
        {
            if (!Path.IsPathFullyQualified(volume))
            {
                throw new IOException($"Expected an absolute mail volume path: {volume}");
            }

            pending.Push((Resolve("/", volume), false));
        }

        while (pending.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            string directory = frame.Directory;
            if (frame.Leaving)
            {
                active.Remove(directory);
                finished.Add(directory);
                continue;
            }

            if (finished.Contains(directory))
            {
                continue;
            }

            if (active.Any(parent => SnapshotPlan.Inside(parent, directory)))
            {
                throw new IOException($"A mail volume directory link leads back into its own tree: {directory}");
            }

            active.Add(directory);
            pending.Push((directory, true));
            foreach (var item in new DirectoryInfo(InSnapshot(directory)).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    string target = Resolve(directory, item.Name);
                    if (Directory.Exists(InSnapshot(target)))
                    {
                        pending.Push((target, false));
                    }
                }
                else if ((item.Attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push((Path.Combine(directory, item.Name), false));
                }
            }
        }

        string InSnapshot(string logicalPath) => Path.Combine(snapshotRoot, logicalPath[1..]);

        void CheckCoverage(string path)
        {
            if (path == "/" || !archiveRoots.Any(root => SnapshotPlan.Inside(path, root)))
            {
                throw new IOException($"A mail volume needs a path outside the selected archive: {path}");
            }
        }

        // Resolve links in the filesystem being backed up. realpath on an absolute link would consult the live host.
        string Resolve(string parent, string path)
        {
            int followed = 0;
            string result = Follow(parent, path);
            CheckCoverage(result);
            if (!Path.Exists(InSnapshot(result)))
            {
                throw new IOException($"A mail volume symbolic link has no target in the snapshot: {result}");
            }

            return result;

            string Follow(string start, string value)
            {
                string current = Path.IsPathRooted(value) ? "/" : start;
                foreach (string part in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Directory.Exists(InSnapshot(current)))
                    {
                        throw new IOException($"A mail volume needs a missing directory in the snapshot: {current}");
                    }

                    // In a link such as /other/../mail/message, even 'other' must exist after extraction.
                    if (!archiveRoots.Any(root => SnapshotPlan.Inside(current, root) || SnapshotPlan.Inside(root, current)))
                    {
                        throw new IOException($"A mail volume link needs an unarchived directory: {current}");
                    }

                    if (part == ".")
                    {
                        continue;
                    }

                    if (part == "..")
                    {
                        current = Path.GetDirectoryName(current) ?? "/";
                        continue;
                    }

                    string next = Path.Combine(current, part);
                    if (new FileInfo(InSnapshot(next)).LinkTarget is { } target)
                    {
                        if (++followed > 40)
                        {
                            throw new IOException($"Too many symbolic links in a mail volume path: {next}");
                        }

                        CheckCoverage(next);
                        current = Follow(current, target);
                    }
                    else
                    {
                        current = next;
                    }
                }

                if (value.EndsWith('/') && !Directory.Exists(InSnapshot(current)))
                {
                    throw new IOException($"A mail volume link requires a directory in the snapshot: {current}");
                }

                return current;
            }
        }
    }
}
