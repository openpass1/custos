using Custos.Core.Backup;

namespace Custos.Core.Destinations;

internal static class TemporaryCopyFile
{
    /// <summary>Open a sibling so the final rename stays on the same volume. The stream owns its actual name.</summary>
    public static FileStream Open(string destination, string suffix, FileAccess access, int bufferSize, bool mappedRestore = false)
    {
        // A mapped set may have been carried to another OS. Its reader also needs to restore legal long names
        // and must never use a real sibling named "<original>.custos-partial" as scratch space.
        if ((!mappedRestore && CustosEdition.Wire is not null) || suffix != BackupEngine.TempSuffix)
        {
            return new FileStream(destination + suffix, FileMode.Create, access, FileShare.None, bufferSize);
        }

        string folder = Path.GetDirectoryName(destination) ?? string.Empty;
        for (int attempt = 0; ; attempt++)
        {
            string path = Path.Combine(folder, "c-" + Guid.NewGuid().ToString("N")[..12] + suffix);
            if (string.Equals(destination, path, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                return new FileStream(path, FileMode.CreateNew, access, FileShare.None, bufferSize);
            }
            catch (IOException ex) when (attempt < 8 && (ex.HResult & 0xFFFF) is 17 or 80 or 183)
            {
                // EEXIST, ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS: leave that file with its owner.
            }
        }
    }
}
