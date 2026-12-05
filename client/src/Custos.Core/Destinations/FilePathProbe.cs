using System.ComponentModel;
using System.Diagnostics;

namespace Custos.Core.Destinations;

/// <summary>Separate length errors from access, quota and connection errors using legal names under the same logon.</summary>
internal static class FilePathProbe
{
    private static readonly int PrefixLength = DestinationStore.ProbePrefix.Length + 8; // ".custos-test-" and eight random ASCII characters
    private static readonly int Shortest = PrefixLength + 6;

    internal sealed record Boundary(int AsciiAccepted, int? Utf16, int? Utf8);

    internal static void CheckWrite(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string trial = Path.Combine(root, DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N"));
        string renamed = trial + ".ok";
        string? owned = null;
        try
        {
            using (var stream = new FileStream(trial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = trial;
                stream.WriteByte(67);
            }
            File.Move(trial, renamed);
            owned = renamed;
            using var input = File.OpenRead(renamed);
            if (input.ReadByte() != 67)
            {
                throw new StoreException(Messages.PathProbeReadFailed);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException and not StoreException)
        {
            throw new StoreException(Messages.Format(Messages.PathProbeControlFailed, Path.GetFileName(owned ?? trial), SystemReason(ex)), ex);
        }
        finally
        {
            if (owned is not null)
            {
                DeleteOwned(owned, false, Path.GetFileName(owned));
            }
        }
    }

    /// <summary>Measures names at the actual destination. An optional short sibling directory distinguishes
    /// a component limit from a full path limit at the root. Never build a trial tree to exhaust a server path.</summary>
    internal static DestinationPathProfile Measure(string root, FilePathLimits declared, Action<string>? createExclusiveDirectory,
        List<string> details, CancellationToken token, bool network = true)
    {
        var clock = Stopwatch.StartNew();
        var names = new Boundary(0, null, null);
        string? ownedDirectory = null;
        string? cleanupWarning = null;
        bool interrupted = false;
        try
        {
            int ceiling = Math.Min(declared.MaxComponentUtf16 ?? 255, 255);
            names = MeasureBoundary(ceiling, (n, width) => Fits(root, n, width));
            if (createExclusiveDirectory is not null && (names.Utf8.HasValue || names.Utf16.HasValue))
            {
                CheckTime();
                string child = Path.Combine(root, DestinationStore.ProbePrefix + Guid.NewGuid().ToString("N"));
                createExclusiveDirectory(child);
                ownedDirectory = child;
                if (names.Utf8 is int bytes && (Fits(child, bytes + 1, 2) || !Fits(child, bytes, 2)))
                {
                    names = names with { Utf8 = null };
                }
                if (names.Utf16 is int units && (Fits(child, units + 1, 1) || !Fits(child, units, 1)))
                {
                    names = names with { Utf16 = null };
                }
            }
        }
        catch (ProbeCleanupException ex)
        {
            // The file is identified in the warning. Do not mask it by trying to remove its nonempty parent.
            cleanupWarning = ex.Message;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Keep the measurements already established at the root if the optional second check fails.
            interrupted = true;
            details.Add(Messages.Format(Messages.PathProbeInconclusive, SystemReason(ex)));
        }
        catch (ProbeBudgetExceededException)
        {
            interrupted = true;
            details.Add(Messages.PathProbeTimedOut);
        }
        finally
        {
            if (ownedDirectory is not null && cleanupWarning is null)
            {
                try
                {
                    DeleteOwned(ownedDirectory, true, Path.GetFileName(ownedDirectory));
                }
                catch (ProbeCleanupException ex) when (!token.IsCancellationRequested)
                {
                    cleanupWarning = ex.Message;
                }
            }
        }

        var limits = declared;
        if (names.Utf8 is int byteLimit)
        {
            limits = limits with { MaxComponentUtf8 = byteLimit };
            details.Add(Messages.Format(Messages.PathProbeMeasuredNameBytes, byteLimit));
        }
        if (names.Utf16 is int unitLimit)
        {
            limits = limits with { MaxComponentUtf16 = Math.Min(unitLimit, limits.MaxComponentUtf16 ?? int.MaxValue) };
            details.Add(Messages.Format(Messages.PathProbeMeasuredNameUnits, unitLimit));
        }
        if (names.Utf8 is null && names.Utf16 is null)
        {
            details.Add(names.AsciiAccepted > 0
                ? Messages.Format(Messages.PathProbeAcceptedName, names.AsciiAccepted) : Messages.PathProbeUnknown);
        }
        if (network)
        {
            details.Add(Messages.PathProbeServerPathUnknown);
        }
        if (cleanupWarning is not null)
        {
            details.Add(cleanupWarning);
        }
        return new DestinationPathProfile(limits, [.. details], true, network || names.Utf16 is null && names.Utf8 is null)
        {
            NameProbeInterrupted = interrupted,
            CleanupWarning = cleanupWarning,
        };

        bool Fits(string parent, int size, int width)
        {
            CheckTime();
            string name = Name(size, width);
            string path = Path.Combine(parent, name);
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
                // All samples start with a unique, short identifier. The rest is generated padding.
                // A short identifier relative to the selected destination locates even the longest sample.
                string sample = name[..PrefixLength] + "…";
                string location = parent == root ? sample : Path.Combine(Path.GetFileName(parent), sample);
                DeleteOwned(path, false, location);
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

    /// <summary>Observe comparison rules with a file created exclusively by this probe. A successful alias
    /// lookup must read our random marker before two spellings are treated as the same name.</summary>
    internal static DestinationPathProfile MeasureComparison(string root, DestinationPathProfile profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string id = Guid.NewGuid().ToString("N");
        string prefix = DestinationStore.ProbePrefix + id;
        string original = Path.Combine(root, prefix + "-é-a");
        byte[] marker = Guid.NewGuid().ToByteArray();
        bool owned = false;
        string? warning = null;
        var limits = profile.Limits;
        var details = new List<string>(profile.Details);
        try
        {
            using (var stream = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                stream.Write(marker);
            }
            limits = limits with
            {
                CaseSensitive = limits.CaseSensitive ?? Distinct("-é-A"),
                NormalizationSensitive = limits.NormalizationSensitive ?? Distinct("-e\u0301-a"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            details.Add(Messages.Format(Messages.PathProbeInconclusive, SystemReason(ex)));
        }
        finally
        {
            if (owned)
            {
                try
                {
                    DeleteOwned(original, false, Path.GetFileName(original));
                }
                catch (ProbeCleanupException ex)
                {
                    warning = ex.Message;
                    details.Add(warning);
                }
            }
        }
        return profile with
        {
            Limits = limits, Details = [.. details], CleanupWarning = warning,
            HasUnconfirmedLimits = profile.HasUnconfirmedLimits || limits.CaseSensitive is null || limits.NormalizationSensitive is null,
        };

        bool? Distinct(string alternative)
        {
            try
            {
                using var input = File.OpenRead(Path.Combine(root, prefix + alternative));
                Span<byte> data = stackalloc byte[16];
                input.ReadExactly(data);
                return data.SequenceEqual(marker) ? false : null;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
        }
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
        || OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x8007007B); // ERROR_INVALID_NAME, only on these controlled legal samples

    private static void DeleteOwned(string path, bool directory, string relativeLabel)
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
            throw new ProbeCleanupException(Messages.Format(Messages.PathProbeCleanupFailed, relativeLabel, SystemReason(ex)), ex);
        }
    }

    // A native IO exception often includes the complete path in its message. Report only the
    // actionable native cause; the surrounding diagnostic already identifies the probe object.
    internal static string SystemReason(Exception error) => ((uint)error.HResult >> 16) == 0x8007
        ? new Win32Exception(error.HResult & 0xffff).Message
        : Messages.Format(Messages.PathProbeIoError, error.HResult);

    private sealed class ProbeCleanupException(string message, Exception cause) : StoreException(message, cause);
    private sealed class ProbeBudgetExceededException : Exception;
}
