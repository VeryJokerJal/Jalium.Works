using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

internal sealed record RecentFile(string Path, DocumentKind Kind, DateTimeOffset LastOpened, bool Pinned, bool Example);
internal sealed record WorkspacePreferences(bool RecoveryEnabled = true, bool Initialized = false,
    List<RecentFile>? Recents = null, List<string>? OpenPaths = null,
    WorksAppearanceMode DisplayMode = WorksAppearanceMode.Light, bool ReduceMotion = false)
{
    public ImmutableArray<TextProofingTerm> ProofingDictionary { get; init; } = [];
    public List<StoredEditorView>? EditorViews { get; init; }
    public WorkspaceDocumentKey? ActiveDocument { get; init; }
}

internal sealed class WorkspaceStorage
{
    private readonly SemaphoreSlim _writes = new(1, 1);

    public string Folder { get; } = Path.GetFullPath(Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jalium", "Works"));
    public string ExamplesFolder => Path.Combine(Folder, "Examples");
    private string SettingsPath => Path.Combine(Folder, "workspace.json");
    private string RecoveryFolder => Path.Combine(Folder, "Recovery");
    public string RecoveryPath(Guid id) => Path.Combine(RecoveryFolder, id.ToString("N") + ".json");
    public IEnumerable<string> RecoveryPaths() => Directory.Exists(RecoveryFolder)
        ? Directory.EnumerateFiles(RecoveryFolder, "*.json").OrderBy(File.GetLastWriteTimeUtc) : [];

    public async Task<WorkspacePreferences> LoadAsync()
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(ExamplesFolder);
        Directory.CreateDirectory(RecoveryFolder);
        if (!File.Exists(SettingsPath))
            return new WorkspacePreferences();
        using var stream = File.OpenRead(SettingsPath);
        var settings = await JsonSerializer.DeserializeAsync(stream, WorkspaceJson.Default.WorkspacePreferences) ?? new WorkspacePreferences();
        return settings.ProofingDictionary.IsDefault ? settings with { ProofingDictionary = [] } : settings;
    }

    public async Task SaveAsync(WorkspacePreferences settings)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(settings, WorkspaceJson.Default.WorkspacePreferences);
        await _writes.WaitAsync();
        try { await AtomicFile.WriteAsync(SettingsPath, content, true); }
        finally { _writes.Release(); }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorkspacePreferences))]
internal sealed partial class WorkspaceJson : JsonSerializerContext;
