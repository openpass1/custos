using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Profiles;

// All revisions are retained. The most recent one is used only when creating a
// new plan. A saved task is bound to the exact publisher, revision and source.
internal sealed record ProfileArchive(string Format, ProfileEdition[] Editions);

internal sealed record ProfileEdition(ProfileEntry Entry, byte[] Package)
{
    private SignedProfile? _verified;

    // Reverify after a restart or file replacement, independent of the local seal.
    // A future operation unknown to this agent must not invalidate earlier editions.
    internal SignedProfile Verify()
    {
        if (_verified is not null)
        {
            return _verified;
        }
        var signed = SignedProfile.Verify(Package);
        var profile = signed.Profile;
        if (Entry != Describe(signed))
        {
            throw new ProfileException("profile_storage");
        }
        return _verified = signed with
        {
            Profile = profile with { Pin = profile.Pin with { Publisher = signed.Publisher } },
        };
    }

    internal static ProfileEntry Describe(SignedProfile signed) =>
        new(signed.Profile.Id, signed.Profile.Name, signed.Profile.Revision, signed.Profile.Digest, signed.Publisher);
}

internal sealed class InstalledProfiles(string directory)
{
    internal static readonly InstalledProfiles Store = new(DataFolders.Config);
    private const string Format = "custos/profiles/local/1";
    internal const int MaxProfiles = 32;
    internal const int MaxEditions = 128;
    private const int MaxBytes = 18 * 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly Lock _gate = new();
    private readonly string _file = Path.Combine(directory, "application-profiles.bin");
    private (ulong Inode, long Seconds, uint Nanoseconds) _stamp;
    private ProfileArchive? _cache;

    internal ProfileResponse Handle(ProfileRequest request, CancellationToken token)
    {
        if (request is null || !request.IsValid())
        {
            return new("error", Error: "invalid_request");
        }
        try
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var history = Read().Editions;
                switch (request.Action)
                {
                    case "list":
                        return new("listed", [.. history.Select(x => x.Entry)
                            .OrderBy(x => x.Id, StringComparer.Ordinal).ThenByDescending(x => x.Revision)]);
                    case "show":
                        var item = Find(history, request.Id!, request.Revision) ?? throw new ProfileException("not_found");
                        return new("shown", [item.Entry], [.. item.Verify().Source]);
                    default:
                        return Install(request, history, token);
                }
            }
        }
        catch (ProfileException ex)
        {
            return new("error", Error: ex.Code);
        }
        catch (Exception ex) when (StorageError(ex))
        {
            return new("error", Error: "profile_storage");
        }
    }

    internal ApplicationProfile? Resolve(string id, ProfilePin? pin)
    {
        try
        {
            lock (_gate)
            {
                var profile = Find(Read().Editions, id, pin?.Revision)?.Verify().Profile;
                return pin is null || profile?.Pin == pin ? profile : null;
            }
        }
        catch (Exception ex) when (ex is ProfileException || StorageError(ex))
        {
            return null;
        }
    }

    internal ApplicationProfile[] Active(out bool incomplete)
    {
        incomplete = false;
        List<ApplicationProfile> result = [];
        try
        {
            lock (_gate)
            {
                foreach (var group in Read().Editions.GroupBy(x => x.Entry.Id, StringComparer.Ordinal))
                {
                    try
                    {
                        result.Add(group.Last().Verify().Profile);
                    }
                    catch (ProfileException)
                    {
                        incomplete = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ProfileException || StorageError(ex))
        {
            incomplete = true;
        }
        return [.. result.OrderBy(p => p.Id, StringComparer.Ordinal)];
    }

    private static ProfileEdition? Find(ProfileEdition[] entries, string id, int? revision = null) =>
        Array.FindLast(entries, edition => edition.Entry.Id == id && (revision is null || edition.Entry.Revision == revision));

    private ProfileResponse Install(ProfileRequest request, ProfileEdition[] history, CancellationToken token)
    {
        byte[] package = [.. request.Package!];
        var signed = SignedProfile.Verify(package);
        var item = ProfileEdition.Describe(signed);
        if (request.Trust != item.Publisher)
        {
            throw new ProfileException("untrusted_publisher");
        }
        var previous = Find(history, item.Id);
        if (previous is not null)
        {
            if (previous.Entry.Publisher != item.Publisher)
            {
                throw new ProfileException("publisher_changed");
            }
            if (previous.Entry == item)
            {
                return new("unchanged", [item], [.. previous.Verify().Source]);
            }
            if (previous.Entry.Revision >= item.Revision)
            {
                throw new ProfileException("revision_conflict");
            }
        }
        if (history.Length >= MaxEditions || previous is null &&
            history.Select(e => e.Entry.Id).Distinct(StringComparer.Ordinal).Count() >= MaxProfiles)
        {
            throw new ProfileException("profile_limit");
        }

        // Separate domain from task approval. Exact content, not the randomized ECDSA
        // signature, identifies a revision. A stale preview cannot displace another update.
        string stamp = KeyFileProtector.SignPlan(Encoding.ASCII.GetBytes(
            $"custos/profile-install/1\0{item.Id}\0{item.Publisher}\0{previous?.Entry.Sha256}\0{item.Sha256}"));
        if (request.Accept is null)
        {
            return new("preview", [item], signed.Source,
                previous is null ? null : [.. previous.Verify().Source], stamp);
        }
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(request.Accept), Convert.FromHexString(stamp)))
        {
            throw new ProfileException("approval_changed");
        }
        token.ThrowIfCancellationRequested();
        Save(new ProfileArchive(Format, [.. history, new ProfileEdition(item, package)]), token);
        return new("installed", [item], signed.Source);
    }

    private ProfileArchive Read()
    {
        using var file = Native.open(_file, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        if (file.IsInvalid)
        {
            if (Marshal.GetLastPInvokeError() != 2) // ENOENT only
            {
                throw new IOException();
            }
            _cache = null;
            return new(Format, []);
        }
        if (Native.Stat(file) is not { } stat || stat.Uid != Native.geteuid()
            || (stat.Mode & 0xf000) != 0x8000 || (stat.Mode & 0x3f) != 0)
        {
            throw new IOException();
        }
        var stamp = Native.ChangeStamp(file);
        if (_cache is not null && stamp == _stamp)
        {
            return _cache;
        }
        using var stream = Native.OpenRegularFile(file, 4096);
        if (stream.Length is <= 0 or > MaxBytes)
        {
            throw new IOException();
        }
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || Native.ChangeStamp(file) != stamp)
        {
            throw new IOException();
        }
        var archive = JsonSerializer.Deserialize(new KeyFileProtector().Unprotect(bytes), ProfileJson.Default.ProfileArchive);
        if (archive is not { Format: Format, Editions.Length: > 0 and <= MaxEditions })
        {
            throw new IOException();
        }
        Dictionary<string, ProfileEntry> active = new(StringComparer.Ordinal);
        foreach (var edition in archive.Editions)
        {
            if (edition is not { Entry: { Revision: > 0 } item, Package.Length: > 0 and <= SignedProfile.MaxBytes }
                || !ApplicationPolicy.IsValidId(item.Id) || !ApplicationRequest.ValidDigest(item.Sha256)
                || !ApplicationRequest.ValidDigest(item.Publisher)
                || active.TryGetValue(item.Id, out var old) && (old.Revision >= item.Revision || old.Publisher != item.Publisher))
            {
                throw new IOException();
            }
            active[item.Id] = item;
        }
        if (active.Count > MaxProfiles)
        {
            throw new IOException();
        }
        _stamp = stamp;
        return _cache = archive;
    }

    private void Save(ProfileArchive archive, CancellationToken token)
    {
        byte[] bytes = new KeyFileProtector().Protect(JsonSerializer.SerializeToUtf8Bytes(archive, ProfileJson.Default.ProfileArchive));
        if (bytes.Length > MaxBytes)
        {
            throw new ProfileException("profile_limit");
        }
        Directory.CreateDirectory(directory, Private | UnixFileMode.UserExecute);
        string temporary = _file + "." + Guid.NewGuid().ToString("N");
        using var parent = Native.open(directory, Native.NoFollow | Native.CloseOnExec);
        if (parent.IsInvalid || Native.Stat(parent) is not { } stat || (stat.Mode & 0xf000) != 0x4000
            || stat.Uid != Native.geteuid() || (stat.Mode & 0x3f) != 0)
        {
            throw new IOException();
        }
        using var staged = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = Private,
        });
        try
        {
            staged.Write(bytes);
            staged.Flush(flushToDisk: true);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _file, overwrite: true);
            _cache = null;
            RandomAccess.FlushToDisk(parent);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool StorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;
}
