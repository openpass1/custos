namespace Custos.Linux.Profiles;

// A revision of a description and a version of the operation ABI are independent.
// Only agent code defines what an operation can do. Profiles cannot supply implementations.
internal enum ProfileStep
{
    WordPressConfig,
    DovecotConfig,
    NextcloudConfig,
    JsonDatabase,
    NestedJsonDatabase,
    IniDatabase,
    EnvDatabase,
    YamlDatabase,
    CarbonioLayout,
    MatchDirectory,
    LocalStorage,
    IncludeDirectory,
    IncludeFile,
    LogicalCapture,
    LvmCapture,
}

internal sealed record ProfileOperation(string Id, int Version, ProfileStep Step);

internal static class ProfileOperations
{
    internal static IReadOnlyList<ProfileOperation> All { get; } = Array.AsReadOnly<ProfileOperation>(
    [
        new("wordpress.config", 1, ProfileStep.WordPressConfig),
        new("dovecot.config", 1, ProfileStep.DovecotConfig),
        new("nextcloud.config", 1, ProfileStep.NextcloudConfig),
        new("database.json", 1, ProfileStep.JsonDatabase),
        new("database.json", 2, ProfileStep.NestedJsonDatabase),
        new("database.ini", 1, ProfileStep.IniDatabase),
        new("database.env", 1, ProfileStep.EnvDatabase),
        new("database.yaml", 1, ProfileStep.YamlDatabase),
        new("carbonio.layout", 1, ProfileStep.CarbonioLayout),
        new("match.directory", 1, ProfileStep.MatchDirectory),
        new("guard.local_storage", 1, ProfileStep.LocalStorage),
        new("include.directory", 1, ProfileStep.IncludeDirectory),
        new("include.file", 1, ProfileStep.IncludeFile),
        new("capture.logical", 1, ProfileStep.LogicalCapture),
        new("capture.lvm", 1, ProfileStep.LvmCapture),
    ]);

    internal static bool IsDatabase(this ProfileStep step) => step is ProfileStep.JsonDatabase
        or ProfileStep.NestedJsonDatabase or ProfileStep.IniDatabase or ProfileStep.EnvDatabase or ProfileStep.YamlDatabase;

    internal static ProfileStep Resolve(string id, int version) =>
        All.FirstOrDefault(o => o.Id == id && o.Version == version)?.Step
            ?? throw new ProfileException("incompatible_operation");
}

internal sealed record ProfilePin(int Revision, string Sha256)
{
    // Omit for built-ins so the original approval bytes remain identical.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Publisher { get; init; }
}
internal sealed record DatabaseKeys(string Engine, string Host, string? Port, string Name);
internal sealed record ProfilePath(string Path, bool IsFile);
internal sealed record ProfileConfig(string Path, DatabaseKeys Keys, string? MarkerDirectory = null,
    LocalStorageRules? Storage = null);

// Compiled, immutable recipe. All mandatory inputs and the capture mode are known
// before looking at a server. Scope, credentials and execution rights are never profile fields.
internal sealed record ApplicationProfile(string Id, string Name, ProfilePin Pin, ProfileStep Discovery,
    ProfileConfig? Config, IReadOnlyList<ProfilePath> Includes, ProfileStep Capture, string RestoreEn, string RestoreRu)
{
    internal int Revision => Pin.Revision;
    internal string Digest => Pin.Sha256;
    internal bool IsStrict => Capture == ProfileStep.LvmCapture;

    internal bool FileRole(string role) => role == "profile_file"
        || role == "config" && (Discovery == ProfileStep.WordPressConfig || Discovery.IsDatabase())
        || Discovery == ProfileStep.NextcloudConfig && role is "version" or "settings" or "data_marker";
}

internal sealed class ProfileException(string code) : Exception(code)
{
    internal string Code { get; } = code;
}
