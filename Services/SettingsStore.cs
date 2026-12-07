using System.Text.Json;
using System.Text.Json.Serialization;

namespace BugManager.Services;

/// <summary>What the app remembers between runs.</summary>
public sealed record UserSettings
{
    /// <summary>Spelling of <see cref="UserSettings.AppFilter"/> for the "no app tag" button, which has no tag of its own.</summary>
    public const string UncategorizedFilter = "*uncategorized*";

    /// <summary>The board's axis: a tag category such as <c>App</c>, or <c>Status</c>. Null for the default.</summary>
    [JsonPropertyName("groupBy")]
    public string? GroupBy { get; init; }

    /// <summary>The pressed quick filter: a full tag (<c>App / FFB</c>), <see cref="UncategorizedFilter"/>, or null for none.</summary>
    [JsonPropertyName("appFilter")]
    public string? AppFilter { get; init; }

    /// <summary>Focused columns, each as <c>FocusFilter.Serialize</c> spells it. Null for none.</summary>
    [JsonPropertyName("focus")]
    public IReadOnlyList<string>? Focus { get; init; }

    /// <summary>
    /// Tag categories left out of the Group by picker. Null — nothing remembered yet — means
    /// <see cref="DefaultHiddenCategories"/>; an empty list means every category is offered.
    /// </summary>
    [JsonPropertyName("hiddenCategories")]
    public IReadOnlyList<string>? HiddenCategories { get; init; }

    /// <summary>Categories hidden until the settings panel says otherwise: the fine-grained ones.</summary>
    public static IReadOnlyList<string> DefaultHiddenCategories { get; } =
        new[] { "Action", "Fixed In", "Kickoff", "Other", "Skill", "Version" };

    /// <summary>
    /// Column order chosen for each grouping, keyed by the grouping (<c>Status</c>, <c>App</c>, …), each
    /// a list of column keys left to right: a full tag label, a status word, or
    /// <see cref="UngroupedColumnKey"/>. Columns missing from a list keep their usual place after the
    /// listed ones. Null when nothing has been reordered.
    /// </summary>
    [JsonPropertyName("columnOrder")]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ColumnOrder { get; init; }

    /// <summary>How <see cref="ColumnOrder"/> spells the Ungrouped column, which has no tag of its own.</summary>
    public const string UngroupedColumnKey = "*ungrouped*";

    /// <summary>
    /// Where OAuth tokens come from. Null or blank for FUMBBL's own endpoint
    /// (<see cref="OAuthTokenProvider.DefaultTokenEndpoint"/>). Not a secret, so it lives here; the client
    /// id and secret live in Windows Credential Manager instead.
    /// </summary>
    [JsonPropertyName("tokenEndpoint")]
    public string? TokenEndpoint { get; init; }

    /// <summary>
    /// The OpenAI-compatible server translations come from. Null for OpenAI's own. The API key isn't
    /// here: it lives in Windows Credential Manager.
    /// </summary>
    [JsonPropertyName("translationBaseUrl")]
    public string? TranslationBaseUrl { get; init; }

    /// <summary>The model that translates; null when translation is off.</summary>
    [JsonPropertyName("translationModel")]
    public string? TranslationModel { get; init; }

    /// <summary>Computed tags (<see cref="VirtualTagDefinition"/>), in the order they were made. Null for none.</summary>
    [JsonPropertyName("virtualTags")]
    public IReadOnlyList<VirtualTagDefinition>? VirtualTags { get; init; }

    /// <summary>True to show reports folded under their originals on the board too. Null for the default, folded.</summary>
    [JsonPropertyName("showDuplicates")]
    public bool? ShowDuplicates { get; init; }

    /// <summary>Saved views, in the order they were first saved. Null for none.</summary>
    [JsonPropertyName("views")]
    public IReadOnlyList<SavedView>? Views { get; init; }

    /// <summary>Base text size on the board's cards and column headings, in view pixels. Null for the default.</summary>
    [JsonPropertyName("boardTextSize")]
    public double? BoardTextSize { get; init; }

    /// <summary>Base text size of the report pane's reading text, in view pixels. Null for the default.</summary>
    [JsonPropertyName("readingTextSize")]
    public double? ReadingTextSize { get; init; }
}

/// <summary>
/// A named set of board filters, recalled in one click: the grouping, the app button, the column
/// filters, the search and whether duplicates show. Each field is spelled as in <see cref="UserSettings"/>.
/// </summary>
public sealed record SavedView
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("groupBy")]
    public string? GroupBy { get; init; }

    [JsonPropertyName("appFilter")]
    public string? AppFilter { get; init; }

    [JsonPropertyName("focus")]
    public IReadOnlyList<string>? Focus { get; init; }

    [JsonPropertyName("search")]
    public string? Search { get; init; }

    [JsonPropertyName("showDuplicates")]
    public bool? ShowDuplicates { get; init; }
}

/// <summary>
/// Reads and writes <see cref="UserSettings"/> as JSON. The app runs unpackaged, so the packaged-app
/// <c>ApplicationData.LocalSettings</c> isn't available; a file under the user's local app data
/// folder is the plain equivalent.
/// </summary>
/// <remarks>
/// Settings are a convenience, never a reason to fail: a missing, unreadable or corrupt file reads as
/// defaults, and a write that fails is dropped. The write goes to a temporary file first and is then
/// moved over the old one, so a crash mid-write can't leave half a file behind.
/// </remarks>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="path">Where the file lives; defaults to <see cref="DefaultPath"/>. Overridable for tests.</param>
    public SettingsStore(string? path = null)
    {
        Path = path ?? DefaultPath;
    }

    /// <summary><c>%LOCALAPPDATA%\BugManager\settings.json</c>.</summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BugManager",
        "settings.json");

    public string Path { get; }

    public UserSettings Load()
    {
        try
        {
            return File.Exists(Path)
                ? JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Path), JsonOptions) ?? new UserSettings()
                : new UserSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new UserSettings();
        }
    }

    /// <returns>False when the file couldn't be written; the app carries on either way.</returns>
    public bool Save(UserSettings settings)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporary, Path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
