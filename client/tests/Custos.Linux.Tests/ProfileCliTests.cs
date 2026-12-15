using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class ProfileCliTests
{
    [Fact]
    public async Task Profile_help_is_available_without_a_service()
    {
        Assert.Equal(0, await Commands.RunAsync(["profile", "--help"]));
        Assert.Contains("custos profile help", LinuxStrings.CliHelp, StringComparison.Ordinal);
        var result = Run(["validate", "-h"]);
        Assert.Equal(0, result.Exit);
        Assert.Contains("custos profile show wordpress | custos profile validate", Encoding.UTF8.GetString(result.Output), StringComparison.Ordinal);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void List_and_operations_report_the_built_in_revisions_and_supported_versions()
    {
        var profiles = Run(["list"]);
        var operations = Run(["operations"]);
        Assert.Equal(0, profiles.Exit);
        Assert.Equal(0, operations.Exit);
        Assert.Empty(profiles.Errors);
        Assert.Empty(operations.Errors);
        Assert.NotEmpty(ProfileCatalog.All);
        Assert.NotEmpty(ProfileOperations.All);
        var rows = Encoding.UTF8.GetString(profiles.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var versions = Encoding.UTF8.GetString(operations.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(LinuxStrings.ProfileList, rows[0]);
        Assert.Equal(LinuxStrings.ProfileOperations, versions[0]);
        Assert.Equal(ProfileCatalog.All.Select(p => $"{p.Id}\t{p.Revision}\t{p.Name}"), rows.Skip(1));
        Assert.Equal(ProfileOperations.All.Select(op => $"{op.Id}\t{op.Version}"), versions.Skip(1));
    }

    [Fact]
    public void Every_show_result_is_the_original_json_and_pipes_directly_into_validate()
    {
        foreach (var profile in ProfileCatalog.All)
        {
            var shown = Run(["show", profile.Id]);
            Assert.Equal(0, shown.Exit);
            Assert.Empty(shown.Errors);
            Assert.Equal(ProfileCatalog.Source(profile.Id), shown.Output);

            using var input = new ShortReads(shown.Output);
            var result = Run(["validate"], input);
            Assert.Equal(0, result.Exit);
            Assert.Empty(result.Errors);
            Assert.Equal(LinuxStrings.Format(LinuxStrings.ProfileValid, profile.Id, profile.Revision, profile.Digest)
                + Environment.NewLine, Encoding.UTF8.GetString(result.Output));
        }
    }

    [Fact]
    public void Validation_does_not_replace_a_built_in_profile_or_print_an_untrusted_name()
    {
        var original = ProfileCatalog.Source("wordpress");
        var description = JsonNode.Parse(original)!.AsObject();
        description["name"] = "Private Label";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(description.ToJsonString()));
        var result = Run(["validate"], input);
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Errors);
        Assert.DoesNotContain("Private Label", Encoding.UTF8.GetString(result.Output), StringComparison.Ordinal);
        Assert.Equal(original, Run(["show", "wordpress"]).Output);
    }

    [Fact]
    public void A_compatible_description_is_never_added_to_the_catalogue()
    {
        var description = JsonNode.Parse(ProfileCatalog.Source("wordpress"))!.AsObject();
        description["id"] = "example-test-only";
        description["revision"] = 25;
        var bytes = Encoding.UTF8.GetBytes(description.ToJsonString() + "\n\n");
        using var input = new MemoryStream(bytes);
        var result = Run(["validate"], input);
        Assert.Equal(0, result.Exit);
        Assert.Equal(LinuxStrings.Format(LinuxStrings.ProfileValid, "example-test-only", 25, Convert.ToHexString(SHA256.HashData(bytes)))
            + Environment.NewLine, Encoding.UTF8.GetString(result.Output));
        Assert.Equal(1, Run(["show", "example-test-only"]).Exit);
    }

    [Fact]
    public void An_unsupported_operation_yields_a_fixed_code_without_echoing_its_id()
    {
        var description = JsonNode.Parse(ProfileCatalog.Source("wordpress"))!.AsObject();
        description["operations"]![0]!["op"] = "private.operation";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(description.ToJsonString()));
        var result = Run(["validate"], input);
        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("incompatible_operation", result.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("private.operation", result.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("validate /tmp/private.json")]
    [InlineData("validate --file private.json")]
    [InlineData("validate --install")]
    [InlineData("install private.json")]
    [InlineData("show")]
    [InlineData("show ../../private\u001b[0m")]
    [InlineData("show wordpress --output private.json")]
    [InlineData("operations --json")]
    [InlineData("list --all")]
    public void Invalid_commands_and_unknown_ids_do_not_consume_or_echo_input(string args)
    {
        using var input = new MemoryStream("private"u8.ToArray());
        var result = Run(args.Split(' '), input);
        Assert.Equal(1, result.Exit);
        Assert.Equal(0, input.Position);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Errors);
        Assert.DoesNotContain("private", result.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"name\":\"private")]
    [InlineData("{\"id\":\"private\",\"id\":\"other\"}")]
    [InlineData("{\"private\":\"\\u001b[1m\"}")]
    public void Invalid_json_or_descriptions_never_leak_fields_or_values(string text)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var result = Run(["validate"], input);
        Assert.Equal(2, result.Exit);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Errors);
        Assert.DoesNotContain("private", result.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Errors);
    }

    [Fact]
    public void Reading_stops_at_one_byte_past_the_limit_even_if_the_prefix_is_valid()
    {
        var bytes = new byte[ProfileReader.MaxBytes + 100];
        Array.Fill(bytes, (byte)' ');
        ProfileCatalog.Source("wordpress").CopyTo(bytes, 0);
        using var exact = new MemoryStream(bytes, 0, ProfileReader.MaxBytes);
        Assert.Equal(0, Run(["validate"], exact).Exit);

        using var oversized = new MemoryStream(bytes);
        var result = Run(["validate"], oversized);
        Assert.Equal(2, result.Exit);
        Assert.Equal(ProfileReader.MaxBytes + 1L, oversized.Position);
        Assert.Empty(result.Output);
        Assert.Contains("too_large", result.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void Input_failure_is_a_local_io_error_without_exception_details()
    {
        using var input = new FailedInput();
        var result = Run(["validate"], input);
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains(LinuxStrings.ProfileIoError, result.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("private", result.Errors, StringComparison.Ordinal);
    }

    private static (int Exit, byte[] Output, string Errors) Run(string[] args, Stream? input = null)
    {
        using var output = new MemoryStream();
        using var errors = new StringWriter(CultureInfo.InvariantCulture);
        int exit = Commands.Profile(args, input ?? Stream.Null, output, errors);
        return (exit, output.ToArray(), errors.ToString());
    }

    private sealed class ShortReads(byte[] content) : MemoryStream(content)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 7)]);
    }

    private sealed class FailedInput : MemoryStream
    {
        public override int Read(Span<byte> buffer) => throw new IOException("private");
    }
}
