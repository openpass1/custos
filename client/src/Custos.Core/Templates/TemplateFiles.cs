using System.Security.Cryptography;

namespace Custos.Core.Templates;

/// <summary>Local author operations. The signing key and password never go to the service or the recipient.</summary>
public static class TemplateFiles
{
    public const string KeyExtension = ".custos-key";
    public const string PackageExtension = ".custos-template";

    // Key generation and the password derivation are deliberately expensive. Keep them off the UI thread.
    public static Task<string> CreateKeyAsync(string path, string password, CancellationToken token = default) =>
        Task.Run(() =>
        {
            byte[] encrypted = TemplateSigningKey.Create(password);
            try
            {
                using var signer = TemplateSigningKey.Open(encrypted, password);
                string publisher = TemplatePackage.Publisher(signer);
                SaveNew(path, KeyExtension, encrypted, "key_write_failed", token);
                return publisher;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encrypted);
            }
        }, token);

    public static Task<string> FingerprintAsync(string path, string password, CancellationToken token = default) =>
        Task.Run(() =>
        {
            using var signer = OpenKey(path, password);
            return TemplatePackage.Publisher(signer);
        }, token);

    /// <summary>Publish the first revision under the key confirmed in the author dialog.</summary>
    public static Task<string> PublishAsync(string path, byte[] reviewedPayload, string keyPath, string password,
        string expectedFingerprint, CancellationToken token = default) =>
        SignAndSaveAsync(path, reviewedPayload, keyPath, password, expectedFingerprint, null, token);

    /// <summary>Publish a separate file using only the publisher of the inspected original.</summary>
    public static Task<string> PublishRevisionAsync(string path, byte[] reviewedPayload, string keyPath, string password,
        TemplateInspection original, CancellationToken token = default)
    {
        if (original is null)
        {
            throw new TemplateException("invalid_revision");
        }
        return SignAndSaveAsync(path, reviewedPayload, keyPath, password, original.Publisher, original.Definition, token);
    }

    private static Task<string> SignAndSaveAsync(string path, byte[] reviewedPayload, string keyPath, string password,
        string expectedFingerprint, TemplateDefinition? original, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (reviewedPayload is not { Length: > 0 and <= TemplateDocument.MaxBytes })
        {
            throw new TemplateException("invalid_template");
        }
        // Snapshot synchronously, before returning control to the author dialog.
        byte[] reviewed = [.. reviewedPayload];
        return Task.Run(() =>
        {
            var definition = TemplateDocument.Read(reviewed);
            int revision = original is null ? 1 : TemplateAuthor.NextRevision(original);
            if (definition.Revision != revision || original is not null
                && (definition.Id != original.Id || definition.MinimumClient != original.MinimumClient))
            {
                throw new TemplateException("invalid_revision");
            }
            using var signer = OpenKey(keyPath, password);
            string publisher = TemplatePackage.Publisher(signer);
            if (!string.Equals(publisher, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new TemplateException("signing_key_changed");
            }
            token.ThrowIfCancellationRequested();
            byte[] package = TemplatePackage.Sign(reviewed, signer);
            SaveNew(path, PackageExtension, package, "package_write_failed", token);
            return publisher;
        }, token);
    }

    private static ECDsa OpenKey(string path, string password)
    {
        const string error = "invalid_signing_key";
        try
        {
            RequirePath(path, KeyExtension, error);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is <= 0 or > TemplateSigningKey.MaxBytes
                || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new TemplateException(error);
            }
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!input.CanSeek || input.Length != file.Length)
            {
                throw new TemplateException(error);
            }
            byte[] encrypted = new byte[file.Length];
            try
            {
                input.ReadExactly(encrypted);
                if (input.ReadByte() != -1)
                {
                    throw new TemplateException(error);
                }
                return TemplateSigningKey.Open(encrypted, password);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encrypted);
            }
        }
        catch (Exception ex) when (FileError(ex))
        {
            throw new TemplateException(error);
        }
    }

    private static void RequirePath(string path, string extension, string error)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)
            || (OperatingSystem.IsWindows() && (path[0] is '/' or '\\' || path.AsSpan(2).Contains(':'))))
        {
            throw new TemplateException(error);
        }
    }

    private static void SaveNew(string path, string extension, byte[] data, string error, CancellationToken token)
    {
        string? cleanup = null;
        try
        {
            token.ThrowIfCancellationRequested();
            RequirePath(path, extension, error);
            string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
#if !CUSTOS_LEGACY
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
#endif
            using (var output = new FileStream(temp, options))
            {
                cleanup = temp;
                output.Write(data);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            // Same directory, no overwrite even if another writer won a race after the file picker closed.
            File.Move(temp, path, overwrite: false);
            cleanup = null;
        }
        catch (Exception ex) when (FileError(ex))
        {
            throw new TemplateException(File.Exists(path) || Directory.Exists(path) ? "file_exists" : error);
        }
        finally
        {
            if (cleanup is not null)
            {
                try { File.Delete(cleanup); }
                catch (Exception ex) when (FileError(ex)) { /* Preserve the original failure. */ }
            }
        }
    }

    private static bool FileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
