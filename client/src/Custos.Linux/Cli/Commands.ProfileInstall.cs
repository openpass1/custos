using System.Globalization;
using System.Text;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<ProfileResponse> RequestProfileAsync(ProfileRequest request)
    {
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        return await WithProgramPasswordAsync(session, () => session.RequestAsync(ProfileRequest.Method,
            request, ProfileJson.Default.ProfileRequest, ProfileJson.Default.ProfileResponse)).ConfigureAwait(false);
    }

    internal static async Task<int> ProfileAsync(string[] args, Stream input, Stream output, TextWriter errors,
        Func<ProfileRequest, Task<ProfileResponse>> send)
    {
        if (args is not ["install" or "installed", ..] || args is [_, "--help" or "-h"])
        {
            return Profile(args, input, output, errors);
        }

        try
        {
            if (ParseProfileRequest(args, input, out var signed) is not { } request || !request.IsValid())
            {
                return ProfileError(errors, ProfileHelp);
            }

            var response = await send(request).ConfigureAwait(false);
            if (response.State == "error")
            {
                return InvalidProfile(errors, response.Error);
            }
            if (ProfileResult(request, signed, response) is not { } bytes)
            {
                return ProfileError(errors, LinuxStrings.ProfileBadResponse);
            }
            await output.WriteAsync(bytes).ConfigureAwait(false);
            return 0;
        }
        catch (ProfileException ex)
        {
            return InvalidProfile(errors, ex.Code);
        }
        catch (TypeInitializationException ex) when (ex.InnerException is ProfileException or IOException)
        {
            return ProfileError(errors, LinuxStrings.ProfileCatalogError);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ProfileError(errors, LinuxStrings.ProfileIoError);
        }
    }

    private static ProfileRequest? ParseProfileRequest(string[] args, Stream input, out SignedProfile? signed)
    {
        signed = null;
        switch (args)
        {
            case ["installed"]:
                return new("list");
            case ["installed", var id]:
                return new("show", id);
            case ["installed", var name, "--revision", var text] when int.TryParse(text, NumberStyles.None,
                CultureInfo.InvariantCulture, out int revision) && revision > 0:
                return new("show", name, revision);
            case ["install", ..] when args.Length is 3 or 5 or 7:
                break;
            default:
                return null;
        }

        string? trust = null, accept = null, path = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--trust" when trust is null:
                    trust = value.ToUpperInvariant();
                    break;
                case "--accept" when accept is null:
                    accept = value.ToUpperInvariant();
                    break;
                case "--file" when path is null && !string.IsNullOrWhiteSpace(value)
                    && !value.StartsWith("--", StringComparison.Ordinal) && !value.Any(char.IsControl):
                    path = value;
                    break;
                default:
                    return null;
            }
        }

        // Do not open a file, consume a pipe or contact the service for malformed arguments.
        if (!ApplicationRequest.ValidDigest(trust) || accept is not null && !ApplicationRequest.ValidDigest(accept))
        {
            return null;
        }
        byte[] package = path is null ? ReadProfileBytes(input, SignedProfile.MaxBytes) : ReadProfileFile(path);
        signed = SignedProfile.Verify(package);
        if (signed.Publisher != trust)
        {
            throw new ProfileException("untrusted_publisher");
        }
        return new("install", Package: package, Trust: trust, Accept: accept);
    }

    private static byte[] ReadProfileFile(string path)
    {
        // Pin the inode, reject the final symlink and never pass a client-side path to the agent.
        using var pinned = Native.open(Path.GetFullPath(path), Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        using var stream = Native.OpenRegularFile(pinned, 4096);
        return ReadProfileBytes(stream, SignedProfile.MaxBytes);
    }

    private static byte[]? ProfileResult(ProfileRequest request, SignedProfile? signed, ProfileResponse response)
    {
        if (response.Error is not null || response.Items is not { } items || items.Any(entry => entry is null
            || !ProfileCatalog.IsExternalId(entry.Id) || entry.Revision <= 0
            || entry.Name is not { Length: > 0 and <= 80 } || !ApplicationRequest.ValidDigest(entry.Publisher)
            || !ApplicationRequest.ValidDigest(entry.Sha256)))
        {
            return null;
        }

        if (request.Action == "list" && response is { State: "listed", Approval: null, Source: null, Previous: null })
        {
            var text = new StringBuilder(LinuxStrings.ProfileInstalledList);
            foreach (var entry in items)
            {
                text.AppendLine().Append(CultureInfo.InvariantCulture,
                    $"{entry.Id}\t{entry.Revision}\t{QuoteProfileText(entry.Name)}\t{entry.Sha256}\t{entry.Publisher}");
            }
            return Line(text.ToString());
        }

        if (items is not [var item] || response.Source is not { } source)
        {
            return null;
        }
        if (request.Action == "show" && response is { State: "shown", Approval: null, Previous: null }
            && request.Id == item.Id && (request.Revision is null || request.Revision == item.Revision))
        {
            // The signature covers the original bytes, including any final whitespace.
            var profile = ProfileReader.Parse(source);
            return (profile.Id, profile.Revision, profile.Name, profile.Digest)
                == (item.Id, item.Revision, item.Name, item.Sha256) ? source : null;
        }

        // Validate every field against the locally verified package before showing an approval token.
        if (request.Action != "install" || signed is null || !source.AsSpan().SequenceEqual(signed.Source)
            || item != ProfileEdition.Describe(signed))
        {
            return null;
        }
        if (response is { State: "preview", Approval: { } approval } && request.Accept is null
            && ApplicationRequest.ValidDigest(approval))
        {
            var previous = response.Previous is { } bytes ? ProfileReader.Parse(bytes) : null;
            if (previous is not null && (previous.Id != item.Id || previous.Revision >= item.Revision))
            {
                return null;
            }
            return Line(string.Join(Environment.NewLine, LinuxStrings.ProfilePreview,
                previous is null ? LinuxStrings.ProfileFirst : LinuxStrings.ProfileComparison,
                ProfileDetails(signed, previous), LinuxStrings.ProfileTasks, LinuxStrings.ProfileAccept, "--accept " + approval));
        }
        if (response is { Approval: null, Previous: null } &&
            (response.State == "unchanged" || response.State == "installed" && request.Accept is not null))
        {
            string result = response.State == "unchanged" ? LinuxStrings.ProfileUnchanged : LinuxStrings.ProfileInstalled;
            return Line(string.Join(Environment.NewLine, result, LinuxStrings.Format(LinuxStrings.ProfileApproval,
                item.Id, item.Revision, item.Sha256), LinuxStrings.ProfileTasks));
        }
        return null;

        static byte[] Line(string text) => Encoding.UTF8.GetBytes(text + Environment.NewLine);
    }

    // The signing key is fixed for an ID. Only the agent can establish continuity with a stored revision.
    private static string ProfileDetails(SignedProfile signed, ApplicationProfile? previous = null)
    {
        var current = signed.Profile;
        var text = new StringBuilder();
        text.Append("ID · ").AppendLine(current.Id);
        text.Append(LinuxStrings.ProfilePublisher).Append(" · ").AppendLine(signed.Publisher);
        Field(LinuxStrings.ProfileName, profile => QuoteProfileText(profile.Name));
        Field(LinuxStrings.ProfileRevision, profile => profile.Revision.ToString(CultureInfo.InvariantCulture));
        Field("SHA-256", profile => profile.Digest);
        Field(LinuxStrings.ProfileConfigPath, profile => profile.Discovery switch
        {
            ProfileStep.WordPressConfig => "wp-config.php",
            ProfileStep.DovecotConfig => "dovecot.conf",
            _ => profile.Config?.Path,
        });
        Field(LinuxStrings.ProfileConfigKeys, profile => profile.Config?.Keys is { } keys
            ? $"engine={keys.Engine}, host={keys.Host}, port={keys.Port ?? "host:port"}, name={keys.Name}" : null);
        text.AppendLine(LinuxStrings.ProfileSteps);
        Field(null, profile => Operation(profile.Discovery));
        Field(null, profile => profile.Config?.MarkerDirectory is { } marker
            ? Operation(ProfileStep.MatchDirectory) + " · " + marker : null);
        Field(null, profile => profile.Config?.Storage is { } storage
            ? Operation(ProfileStep.LocalStorage) + " · " + storage.Describe() : null);
        for (int i = 0; i < Math.Max(current.Includes.Count, previous?.Includes.Count ?? 0); i++)
        {
            Field(null, profile => i < profile.Includes.Count ? Include(profile.Includes[i]) : null);
        }
        Field(null, profile => Operation(profile.Capture));
        Field(LinuxStrings.ProfileRestore + " (EN)", profile => QuoteProfileText(profile.RestoreEn));
        Field(LinuxStrings.ProfileRestore + " (RU)", profile => QuoteProfileText(profile.RestoreRu));
        return text.ToString().TrimEnd();

        void Field(string? label, Func<ApplicationProfile, string?> select)
        {
            string? before = previous is null ? null : select(previous);
            string? after = select(current);
            if (before is null && after is null)
            {
                return;
            }
            string prefix = label is null ? "  " : label + " · ";
            if (previous is not null && before != after)
            {
                if (before is not null)
                {
                    text.Append("- ").Append(prefix).AppendLine(before);
                }
                if (after is not null)
                {
                    text.Append("+ ").Append(prefix).AppendLine(after);
                }
            }
            else
            {
                text.Append("  ").Append(prefix).AppendLine(after);
            }
        }

        static string Include(ProfilePath path) =>
            Operation(path.IsFile ? ProfileStep.IncludeFile : ProfileStep.IncludeDirectory) + " · " + path.Path;

        static string Operation(ProfileStep step)
        {
            var supported = ProfileOperations.All.Single(op => op.Step == step);
            return supported.Id + " v" + supported.Version.ToString(CultureInfo.InvariantCulture);
        }
    }

    // Keep author-supplied prose distinct from the command's own instructions and flags.
    private static string QuoteProfileText(string text) => "\"" + Terminal(text)
        .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("--", "\\u002D\\u002D", StringComparison.Ordinal) + "\"";
}
