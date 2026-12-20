using System.Globalization;
using System.Text;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> ProfileAsync(string[] args)
    {
        using var input = args is ["validate" or "inspect"] or ["install", ..] ? Console.OpenStandardInput() : Stream.Null;
        using var output = Console.OpenStandardOutput();
        return await ProfileAsync(args, input, output, Console.Error, RequestProfileAsync).ConfigureAwait(false);
    }

    private static string ProfileHelp => LinuxStrings.Format(LinuxStrings.ProfileHelp, ProfileReader.MaxBytes, SignedProfile.MaxBytes);

    // These commands work offline, even on a machine without an installed agent.
    internal static int Profile(string[] args, Stream input, Stream output, TextWriter errors)
    {
        try
        {
            switch (args)
            {
                case ["help" or "--help" or "-h"]:
                case ["list" or "show" or "validate" or "operations" or "inspect" or "installed" or "install", "--help" or "-h"]:
                    return Print(ProfileHelp);
                case ["list"]:
                    var profiles = new StringBuilder(LinuxStrings.ProfileList);
                    foreach (var profile in ProfileCatalog.All)
                    {
                        profiles.AppendLine().Append(CultureInfo.InvariantCulture,
                            $"{profile.Id}\t{profile.Revision}\t{Terminal(profile.Name)}");
                    }
                    return Print(profiles.ToString());
                case ["operations"]:
                    var operations = new StringBuilder(LinuxStrings.ProfileOperations);
                    foreach (var operation in ProfileOperations.All)
                    {
                        operations.AppendLine().Append(CultureInfo.InvariantCulture, $"{operation.Id}\t{operation.Version}");
                    }
                    return Print(operations.ToString());
                case ["show", var id]:
                    if (ProfileCatalog.Find(id) is not { } found)
                    {
                        return ProfileError(errors, LinuxStrings.ProfileNotFound);
                    }
                    // The digest covers the embedded bytes, including any original final newline.
                    output.Write(ProfileCatalog.Source(found.Id));
                    return 0;
                case ["validate"]:
                    var description = ProfileReader.Parse(ReadProfileBytes(input, ProfileReader.MaxBytes));
                    return Print(LinuxStrings.Format(LinuxStrings.ProfileValid,
                        description.Id, description.Revision, description.Digest));
                case ["inspect"]:
                    var signed = SignedProfile.Verify(ReadProfileBytes(input, SignedProfile.MaxBytes));
                    return Print(LinuxStrings.ProfileUntrusted + Environment.NewLine + ProfileDetails(signed));
                default:
                    return ProfileError(errors, ProfileHelp);
            }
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

        int Print(string text)
        {
            output.Write(Encoding.UTF8.GetBytes(text + Environment.NewLine));
            return 0;
        }
    }

    private static byte[] ReadProfileBytes(Stream input, int limit)
    {
        // One extra byte detects overflow without draining an unbounded pipe.
        byte[] bytes = new byte[limit + 1];
        int count = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count > limit)
        {
            throw new ProfileException(limit == ProfileReader.MaxBytes ? "too_large" : "package_too_large");
        }
        return bytes[..count];
    }

    private static int ProfileError(TextWriter errors, string text, int exitCode = 1)
    {
        errors.WriteLine("custos: " + text);
        return exitCode;
    }

    private static int InvalidProfile(TextWriter errors, string? code)
    {
        string? reason = code switch
        {
            "too_large" => LinuxStrings.Format(LinuxStrings.ProfileTooLarge, ProfileReader.MaxBytes),
            "package_too_large" => LinuxStrings.Format(LinuxStrings.ProfilePackageTooLarge, SignedProfile.MaxBytes),
            "invalid_json" => LinuxStrings.ProfileJson,
            "duplicate_property" => LinuxStrings.ProfileDuplicate,
            "incompatible_schema" => LinuxStrings.ProfileSchema,
            "invalid_operation" or "incompatible_operation" => LinuxStrings.ProfileOperation,
            "invalid_sequence" => LinuxStrings.ProfileSequence,
            "invalid_path" => LinuxStrings.ProfilePath,
            "invalid_profile" => LinuxStrings.ProfileInvalid,
            "invalid_package" => LinuxStrings.ProfilePackage,
            "invalid_signature" => LinuxStrings.ProfileSignature,
            "reserved_profile" => LinuxStrings.ProfileReserved,
            "restricted_operation" => LinuxStrings.ProfileRestricted,
            "untrusted_publisher" => LinuxStrings.ProfileUntrustedPublisher,
            "publisher_changed" => LinuxStrings.ProfilePublisherChanged,
            "revision_conflict" => LinuxStrings.ProfileRevisionConflict,
            "approval_changed" => LinuxStrings.ProfileApprovalChanged,
            "profile_limit" => LinuxStrings.ProfileLimit,
            "profile_storage" => LinuxStrings.ProfileStorage,
            "not_found" => LinuxStrings.ProfileInstalledNotFound,
            "invalid_request" => LinuxStrings.ProfileBadRequest,
            _ => null,
        };
        // Only fixed codes are safe to echo. A service error can contain arbitrary input.
        return reason is null ? ProfileError(errors, LinuxStrings.ProfileBadResponse)
            : ProfileError(errors, $"{reason} ({code})", 2);
    }
}
