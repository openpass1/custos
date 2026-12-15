using System.Globalization;
using System.Text;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    // These commands work offline, even on a machine without an installed agent.
    private static int Profile(string[] args)
    {
        using var input = args is ["validate"] ? Console.OpenStandardInput() : Stream.Null;
        using var output = Console.OpenStandardOutput();
        return Profile(args, input, output, Console.Error);
    }

    internal static int Profile(string[] args, Stream input, Stream output, TextWriter errors)
    {
        try
        {
            switch (args)
            {
                case ["help" or "--help" or "-h"]:
                case ["list" or "show" or "validate" or "operations", "--help" or "-h"]:
                    return Print(LinuxStrings.Format(LinuxStrings.ProfileHelp, ProfileReader.MaxBytes));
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
                        return Error(LinuxStrings.ProfileNotFound);
                    }
                    // The digest covers the embedded bytes, including any original final newline.
                    output.Write(ProfileCatalog.Source(found.Id));
                    return 0;
                case ["validate"]:
                    // One extra byte detects overflow without draining an unbounded pipe.
                    byte[] bytes = new byte[ProfileReader.MaxBytes + 1];
                    int count = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                    if (count > ProfileReader.MaxBytes)
                    {
                        return Invalid("too_large");
                    }
                    try
                    {
                        var description = ProfileReader.Parse(bytes[..count]);
                        return Print(LinuxStrings.Format(LinuxStrings.ProfileValid,
                            description.Id, description.Revision, description.Digest));
                    }
                    catch (ProfileException ex)
                    {
                        return Invalid(ex.Code);
                    }
                default:
                    return Error(LinuxStrings.Format(LinuxStrings.ProfileHelp, ProfileReader.MaxBytes));
            }
        }
        catch (TypeInitializationException ex) when (ex.InnerException is ProfileException or IOException)
        {
            return Error(LinuxStrings.ProfileCatalogError);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error(LinuxStrings.ProfileIoError);
        }

        int Print(string text)
        {
            output.Write(Encoding.UTF8.GetBytes(text + Environment.NewLine));
            return 0;
        }

        int Error(string text, int exitCode = 1)
        {
            errors.WriteLine("custos: " + text);
            return exitCode;
        }

        int Invalid(string code)
        {
            string reason = code switch
            {
                "too_large" => LinuxStrings.Format(LinuxStrings.ProfileTooLarge, ProfileReader.MaxBytes),
                "invalid_json" => LinuxStrings.ProfileJson,
                "duplicate_property" => LinuxStrings.ProfileDuplicate,
                "incompatible_schema" => LinuxStrings.ProfileSchema,
                "invalid_operation" or "incompatible_operation" => LinuxStrings.ProfileOperation,
                "invalid_sequence" => LinuxStrings.ProfileSequence,
                "invalid_path" => LinuxStrings.ProfilePath,
                _ => LinuxStrings.ProfileInvalid,
            };
            return Error($"{reason} ({code})", 2);
        }
    }
}
