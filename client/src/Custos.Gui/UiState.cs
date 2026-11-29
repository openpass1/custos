using System.Text.Json;
using System.Text.Json.Serialization;

namespace Custos.Gui;

/// <summary>
/// How this Windows user left the main window: size, card, splitters, column widths, the tab at the bottom
/// (docs/client-ui.md, 2.3). Kept in <c>%APPDATA%\CUSTOS\ui.json</c> (the new window: <c>window.json</c>); personal, so no
/// administrator rights needed.
/// Sizes are stored at 100 % scale.
/// </summary>
internal sealed class UiState
{
    public int? Left { get; set; }

    public int? Top { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public bool Maximized { get; set; }

    public bool CardVisible { get; set; } = true;

    /// <summary>Width of the card; it keeps its width when the window is resized, like the preview pane of Explorer.</summary>
    public int? CardWidth { get; set; }

    /// <summary>Height of the tabs at the bottom.</summary>
    public int? TabsHeight { get; set; }

    /// <summary>Widths of the columns of the task list, the same with and without the card.</summary>
    public Dictionary<string, int> TaskColumns { get; set; } = [];

    public int BottomTab { get; set; }

    public Dictionary<string, int> LogColumns { get; set; } = [];

    /// <summary>Which messages the "Log" tab shows: one of <see cref="Core.Agent.LogFilterLevels"/>.</summary>
    public string JournalLevel { get; set; } = Core.Agent.LogFilterLevels.All;

    /// <summary>The "Log" tab shows only the tasks selected in the list.</summary>
    public bool JournalSelectedOnly { get; set; }

    /// <summary>The run history shows only runs with warnings and errors.</summary>
    public bool HistoryProblemsOnly { get; set; }

    public Dictionary<string, int> HistoryColumns { get; set; } = [];

    /// <summary>The colour scheme of the new window (src/Custos.Desktop, Palettes.cs); null = the main one.</summary>
    public string? Color { get; set; }

    /// <summary>Language of the desktop interface. Null follows the desktop session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InterfaceLanguage { get; set; }

#if CUSTOS_MAC
    /// <summary>The installed version whose window was visible when the package replaced the app.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MacOpenWindowVersion { get; set; }
#endif

    /// <summary>Where ui.json is kept; the interface tests use a folder of their own.</summary>
    internal static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CUSTOS");

#if CUSTOS_DESKTOP
    // The new window keeps its own file: its sizes mean other things, and Custos.exe, which may run next to it, rewrites
    // ui.json as a whole without the fields it does not know.
    private const string FileName = "window.json";
#else
    private const string FileName = "ui.json";
#endif

    private static string FilePath => Path.Combine(Folder, FileName);

    public static UiState Load()
    {
        try
        {
            using var stream = File.OpenRead(FilePath);
            return JsonSerializer.Deserialize(stream, UiJsonContext.Default.UiState) ?? new UiState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UiState();
        }
    }

    public void Save() => TrySave();

    public bool TrySave()
    {
        string tempPath = Path.Combine(Folder, $".{FileName}.{Path.GetRandomFileName()}");
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(this, UiJsonContext.Default.UiState));
            File.Move(tempPath, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Leave the previously saved settings in place even if the temporary file cannot be removed.
            }

            return false;
        }
    }
}

/// <summary>
/// What the service last said about the look of the interface for this user: the theme and what of the interface they
/// get (section 4). Kept in <c>%APPDATA%\CUSTOS\last-known.json</c>, apart from ui.json (which the main window rewrites
/// as a whole), so that at the next logon the interface starts right away in the right theme and, for a user who
/// should not see it, without a tray icon that flashes up until the service has answered.
/// </summary>
internal sealed class LastKnown
{
    /// <summary>The theme of the settings (A.9).</summary>
    public string Theme { get; set; } = Core.Model.Themes.Auto;

    /// <summary>What this user gets: <see cref="Core.Model.TrayModes.Full"/> for an administrator, else the setting.</summary>
    public string TrayMode { get; set; } = Core.Model.TrayModes.Full;

    /// <summary>The newest version on GitHub this user was already told about in the tray.</summary>
    public string? AnnouncedUpdate { get; set; }

    private static string FilePath => Path.Combine(UiState.Folder, "last-known.json");

    public static LastKnown Load()
    {
        try
        {
            using var stream = File.OpenRead(FilePath);
            var known = JsonSerializer.Deserialize(stream, UiJsonContext.Default.LastKnown) ?? new LastKnown();
            if (!Core.Model.Themes.IsKnown(known.Theme))
            {
                known.Theme = Core.Model.Themes.Auto;
            }

            if (!Core.Model.TrayModes.IsKnown(known.TrayMode))
            {
                known.TrayMode = Core.Model.TrayModes.Full;
            }

            return known;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new LastKnown();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(UiState.Folder);
            File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(this, UiJsonContext.Default.LastKnown));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The service tells it again at the next start.
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(UiState))]
[JsonSerializable(typeof(LastKnown))]
internal sealed partial class UiJsonContext : JsonSerializerContext;
