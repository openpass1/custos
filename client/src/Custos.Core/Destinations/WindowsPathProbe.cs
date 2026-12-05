using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace Custos.Core.Destinations;

/// <summary>Separate length errors from access, quota and connection errors using legal names under the same logon.</summary>
internal static class WindowsPathProbe
{
    private static readonly int PrefixLength = DestinationStore.ProbePrefix.Length + 8; // ".custos-test-" and eight random ASCII characters
    private static readonly int Shortest = PrefixLength + 6;

    internal sealed record Boundary(int AsciiAccepted, int? Utf16, int? Utf8);

    internal static void CheckWrite(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string trial = Path.Combine(root, DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N"));
        string renamed = trial + ".ok";
        string owned = trial;
        using var stream = new FileStream(trial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            stream.WriteByte(67);
            stream.Dispose();
            File.Move(trial, renamed);
            owned = renamed;
            using var input = File.OpenRead(renamed);
            if (input.ReadByte() != 67)
            {
                throw new IOException(Messages.PathProbeReadFailed);
            }
        }
        finally
        {
            stream.Dispose();
            DeleteOwned(owned, false);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static FilePathLimits Measure(string root, FilePathLimits declared, bool deep, List<string> details, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var limits = declared;
        var folders = new Stack<string>();
        var report = new List<string>();
        bool cleanupFailed = false;
        try
        {
            int ceiling = Math.Min(declared.MaxComponentUtf16 ?? 255, 255);
            if (ceiling < Shortest)
            {
                details.Add(Messages.PathProbeUnknown);
                return limits;
            }

            var names = MeasureBoundary(ceiling, (n, width) => Fits(root, n, width));
            // A deep root might allow only short files because the full path, not the component, is at its limit.
            // Check the same boundary one directory further down before declaring a component limit.
            string child = Path.Combine(root, DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N"));
            if (deep && CanMakeDirectory(child))
            {
                folders.Push(child);
                if (names.Utf8 is int b && (Fits(child, b + 1, 2) || !Fits(child, b, 2)))
                {
                    names = names with { Utf8 = null };
                }
                if (names.Utf16 is int u && (Fits(child, u + 1, 1) || !Fits(child, u, 1)))
                {
                    names = names with { Utf16 = null };
                }
            }

            if (names.Utf8 is int bytes)
            {
                limits = limits with { MaxComponentUtf8 = bytes };
                report.Add(Messages.Format(Messages.PathProbeMeasuredNameBytes, bytes));
            }
            if (names.Utf16 is int units)
            {
                limits = limits with { MaxComponentUtf16 = Math.Min(units, limits.MaxComponentUtf16 ?? int.MaxValue) };
                report.Add(Messages.Format(Messages.PathProbeMeasuredNameUnits, units));
            }
            if (names.AsciiAccepted > 0 && names.Utf8 is null && names.Utf16 is null)
            {
                report.Add(Messages.Format(Messages.PathProbeAcceptedName, names.AsciiAccepted));
            }

            if (deep && folders.Count != 0)
            {
                var depth = MeasureDepth(folders.Peek(), names, Fits, path =>
                {
                    if (!CanMakeDirectory(path))
                    {
                        return false;
                    }
                    folders.Push(path);
                    return true;
                });
                if (depth.Bytes is int pathBytes)
                {
                    limits = limits with { MaxPathUtf8 = pathBytes };
                    report.Add(Messages.Format(Messages.PathProbeMeasuredPathBytes, pathBytes));
                }
                if (depth.Units is int pathUnits)
                {
                    limits = limits with { MaxPathUtf16 = pathUnits };
                    report.Add(Messages.Format(Messages.PathProbeMeasuredPathUnits, pathUnits));
                }
            }
            if (limits.MaxPathUtf8 is null && limits.MaxPathUtf16 == declared.MaxPathUtf16)
            {
                report.Add(Messages.PathProbeServerPathUnknown);
            }

            bool CanMakeDirectory(string path)
            {
                CheckTime();
                try
                {
                    WindowsFileVolume.CreateExclusiveDirectory(path);
                    return true;
                }
                catch (IOException ex) when (IsLengthError(ex))
                {
                    return false;
                }
            }
        }
        catch (StoreException)
        {
            // The exact file which could not be removed matters. Trying to remove its enclosing
            // directory would replace that diagnostic with a less useful directory-not-empty error.
            cleanupFailed = true;
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // The short write already succeeded. An inconclusive length test must not turn a quota, connection,
            // directory-create permission or protocol error into a limit on the user's actual backup.
            report.Add(Messages.Format(Messages.PathProbeInconclusive, ex.Message));
        }
        catch (ProbeBudgetExceededException)
        {
            report.Add(Messages.PathProbeTimedOut);
        }
        finally
        {
            // Non-recursive removal: never remove somebody else's file, even inside a new probe directory.
            while (!cleanupFailed && folders.Count != 0)
            {
                DeleteOwned(folders.Pop(), true);
            }
        }
        details.AddRange(report);
        return limits;

        bool Fits(string parent, int size, int width)
        {
            CheckTime();
            string path = Path.Combine(parent, Name(size, width));
            FileStream file;
            try
            {
                file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException ex) when (IsLengthError(ex))
            {
                return false;
            }
            try
            {
                file.Dispose();
            }
            finally
            {
                DeleteOwned(path, false);
            }
            return true;
        }

        void CheckTime()
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed >= TimeSpan.FromSeconds(8))
            {
                throw new ProbeBudgetExceededException();
            }
        }
    }

    // First establish the name limit in a shallow directory. Then advance by less than one leaf per step
    // so the last existing parent still has room for short, known-good controls in all three alphabets.
    internal static (int? Bytes, int? Units) MeasureDepth(string parent, Boundary names,
        Func<string, int, int, bool> fits, Func<string, bool> descend)
    {
        int leaf = Math.Min(210, names.AsciiAccepted - 1);
        if (names.Utf8 is int byteBudget)
        {
            // Even the longest two-byte sample used by MeasureBoundary must fit as a component.
            leaf = Math.Min(leaf, (byteBudget + PrefixLength) / 2);
        }
        int step = Math.Min(leaf * 3 / 4, leaf - Shortest - 1);
        if (step < Shortest)
        {
            return (null, null);
        }

        for (int level = 0; level < 64 && parent.Length < 4800; level++)
        {
            if (!fits(parent, leaf, 1))
            {
                var boundary = MeasureBoundary(leaf, (n, width) => fits(parent, n, width));
                if (boundary.Utf8 is int bytes && bytes == boundary.AsciiAccepted)
                {
                    return (Encoding.UTF8.GetByteCount(parent) + 1 + bytes, null);
                }
                if (boundary.Utf16 is int units)
                {
                    return (null, parent.Length + 1 + units);
                }
                break;
            }
            string next = Path.Combine(parent, Name(step, 1));
            if (!descend(next))
            {
                break;
            }
            parent = next;
        }
        // This is a bounded test. Success at the deepest trial never implies a fixed total limit.
        return (null, null);
    }

    // Each alphabet generates legal names with exactly the requested UTF-8 byte length.
    // Agreement across alphabets at adjacent accepted/rejected lengths distinguishes bytes from UTF-16 units.
    internal static Boundary MeasureBoundary(int ceiling, Func<int, int, bool> fits)
    {
        int shortest = Shortest;
        if (ceiling < shortest || !fits(shortest, 1) || !fits(shortest, 2) || !fits(shortest, 3))
        {
            return new(0, null, null);
        }

        int ascii = Largest(shortest, ceiling, n => fits(n, 1));
        int? units = null;
        int? bytes = null;
        int doubled = PrefixLength + (ascii - PrefixLength) * 2;
        if (fits(doubled, 2))
        {
            // A supplementary character counts as two UTF-16 units. Check both sides of the
            // boundary so a server counting Unicode code points is not mistaken for UTF-16.
            static int AstralBytes(int units)
            {
                int extra = units - PrefixLength;
                return PrefixLength + extra / 2 * 4 + extra % 2;
            }
            if (!fits(ascii + 1, 1) && !fits(doubled + 2, 2)
                && fits(AstralBytes(ascii), 4) && !fits(AstralBytes(ascii + 1), 4))
            {
                units = ascii;
            }
        }
        else
        {
            int end = Largest(shortest, doubled - 1, n => fits(n, 2));
            if (fits(end, 3) && !fits(end + 1, 3) && !fits(end + 1, 2)
                && fits(end, 4) && !fits(end + 1, 4))
            {
                bytes = end;
            }
        }
        return new(ascii, units, bytes);
    }

    private static int Largest(int lo, int hi, Func<int, bool> fits)
    {
        if (fits(hi))
        {
            return hi;
        }
        while (lo + 1 < hi)
        {
            int middle = lo + ((hi - lo) / 2);
            if (fits(middle))
            {
                lo = middle;
            }
            else
            {
                hi = middle;
            }
        }
        return lo;
    }

    internal static string Name(int bytes, int width)
    {
        string prefix = DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N")[..8];
        int remaining = bytes - prefix.Length;
        string letters = width switch
        {
            1 => new string('x', remaining),
            2 => new string('ж', remaining / 2),
            3 => new string('界', remaining / 3),
            4 => string.Concat(Enumerable.Repeat("🙂", remaining / 4)),
            _ => throw new ArgumentOutOfRangeException(nameof(width)),
        };
        return prefix + letters + new string('x', remaining % width);
    }

    private static bool IsLengthError(IOException ex) => ex is PathTooLongException
        || ex.HResult == unchecked((int)0x800700CE) // ERROR_FILENAME_EXCED_RANGE
        || ex.HResult == unchecked((int)0x8007007B); // ERROR_INVALID_NAME, only on these controlled legal samples

    private static void DeleteOwned(string path, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.Delete(path);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StoreException(Messages.Format(Messages.PathProbeCleanupFailed, path, ex.Message), ex);
        }
    }

    private sealed class ProbeBudgetExceededException : Exception;
}
