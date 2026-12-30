using Custos.Core.Backup;

namespace Custos.Core.Templates;

/// <summary>Offline opening. Only the local package selected by the user is read, once and with a size limit.</summary>
public static class TemplateReader
{
    public static Task<byte[]> ReadAsync(string path, CancellationToken token = default) =>
        Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                    || !string.Equals(Path.GetExtension(path), TemplateFiles.PackageExtension, StringComparison.OrdinalIgnoreCase))
                {
                    throw Unreadable();
                }
                var file = new FileInfo(path);
                if (!file.Exists || file.Length is <= 0 or > TemplatePackage.MaxBytes
                    || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw Unreadable();
                }
                token.ThrowIfCancellationRequested();
                using var input = OperatingSystem.IsLinux() ? ApplicationFiles.Open(path) : file.OpenRead();
                if (!input.CanSeek || input.Length != file.Length)
                {
                    throw Unreadable();
                }
                byte[] bytes = new byte[file.Length];
                input.ReadExactly(bytes);
                token.ThrowIfCancellationRequested();
                return input.ReadByte() == -1 ? bytes : throw Unreadable();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException or BackupException)
            {
                throw Unreadable();
            }
        }, token);

    public static TemplateInspection Inspect(byte[] package) => Inspect(package, CustosInfo.Version);

    public static TemplateInspection Inspect(byte[] package, string installedVersion)
    {
        if (!Version.TryParse(installedVersion, out var version))
        {
            throw new TemplateException("incompatible_client");
        }
        return TemplatePackage.Inspect(package, version);
    }

    private static TemplateException Unreadable() => new("invalid_package");
}
