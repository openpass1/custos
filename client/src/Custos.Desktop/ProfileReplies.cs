using Custos.Linux.Profiles;

namespace Custos.Desktop;

/// <summary>Check responses against the selected edition or the exact bytes verified on this computer.</summary>
internal static class ProfileReplies
{
    internal static ProfileEntry[] List(ProfileResponse response)
    {
        CheckError(response);
        if (response is not { State: "listed", Items: { Length: <= 128 } entries, Source: null, Previous: null, Approval: null }
            || entries.Any(entry => entry is null || !ProfileCatalog.IsExternalId(entry.Id) || entry.Revision <= 0
                || entry.Name is not { Length: > 0 and <= 80 } || !ProfileRequest.ValidDigest(entry.Publisher)
                || !ProfileRequest.ValidDigest(entry.Sha256))
            || entries.DistinctBy(e => (e.Id, e.Revision)).Count() != entries.Length
            || entries.GroupBy(e => e.Id).Any(group => group.Any(e => e.Publisher != group.First().Publisher)))
        {
            throw new ProfileException("invalid_response");
        }
        return entries;
    }

    internal static ApplicationProfile Show(ProfileEntry selected, ProfileResponse response)
    {
        CheckError(response);
        if (response is not { State: "shown", Items: [var entry], Source: { } source, Previous: null, Approval: null }
            || entry != selected || ProfileReader.Parse(source) is not { } parsed
            || (parsed.Id, parsed.Revision, parsed.Name, parsed.Digest) != (selected.Id, selected.Revision, selected.Name, selected.Sha256))
        {
            throw new ProfileException("invalid_response");
        }
        return parsed;
    }

    internal static ApplicationProfile? Install(SignedProfile signed, ProfileResponse response, bool confirmed)
    {
        CheckError(response);
        if (response.Items is not [var item] || item != ProfileEntry.Describe(signed)
            || response.Source is not { } source || !source.AsSpan().SequenceEqual(signed.Source))
        {
            throw new ProfileException("invalid_response");
        }
        if (!confirmed && response.State == "preview" && ProfileRequest.ValidDigest(response.Approval))
        {
            var previous = response.Previous is { } bytes ? ProfileReader.Parse(bytes) : null;
            if (previous is not null && (previous.Id != item.Id || previous.Revision >= item.Revision))
            {
                throw new ProfileException("invalid_response");
            }
            return previous;
        }
        if (response.Previous is not null || response.Approval is not null
            || !(response.State == "unchanged" || confirmed && response.State == "installed"))
        {
            throw new ProfileException("invalid_response");
        }
        return null;
    }

    private static void CheckError(ProfileResponse response)
    {
        if (response is { State: "error", Error: { } code })
        {
            throw new ProfileException(code);
        }
        if (response.Error is not null)
        {
            throw new ProfileException("invalid_response");
        }
    }
}
