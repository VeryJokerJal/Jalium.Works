using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

internal sealed record RecentFile(string Path, DocumentKind Kind, DateTimeOffset LastOpened, bool Pinned, bool Example)
{
    public DocumentFormat? Format { get; init; }
    public bool ReadOnly { get; init; }
    public WorkspaceFileOrigin? Origin { get; init; }
}
internal sealed record WorkspacePreferences(bool RecoveryEnabled = true, bool Initialized = false,
    List<RecentFile>? Recents = null, List<string>? OpenPaths = null,
    WorksAppearanceMode DisplayMode = WorksAppearanceMode.Light, bool ReduceMotion = false)
{
    public ImmutableArray<TextProofingTerm> ProofingDictionary { get; init; } = [];
    public List<StoredEditorView>? EditorViews { get; init; }
    public WorkspaceDocumentKey? ActiveDocument { get; init; }
    public StoredWorkspaceLayout? Layout { get; init; }
    public string? OrganizationTemplateFolder { get; init; }
    public Dictionary<string, string>? CommandShortcuts { get; init; }
}

internal sealed record WorkspaceWindowPlacement(double ScreenLeft, double ScreenTop, double Width, double Height, bool Maximized);

internal sealed record StoredWorkspaceTab(WorkspaceDocumentKey Key, int? WorkbookWindowIndex = null,
    WorkspaceEditorView? WorkbookView = null)
{
    internal bool SameAs(StoredWorkspaceTab other) => WorkspaceGroup.SameKey(Key, other.Key) &&
        WorkbookWindowIndex == other.WorkbookWindowIndex &&
        (WorkbookView is null ? other.WorkbookView is null : WorkbookView.SameAs(other.WorkbookView));
}

internal sealed record StoredWorkspaceWindow(WorkspaceWindowPlacement? Placement, List<StoredWorkspaceTab> Tabs, int ActiveTabIndex);

internal sealed record StoredWorkspaceLayout(List<StoredWorkspaceWindow> Windows, int ActiveWindowIndex)
{
    internal bool SameAs(StoredWorkspaceLayout? prior)
    {
        if (prior?.Windows is not { } windows || ActiveWindowIndex != prior.ActiveWindowIndex || Windows.Count != windows.Count)
            return false;
        for (int index = 0; index < Windows.Count; index++)
        {
            var current = Windows[index];
            if (windows[index] is not { Tabs: not null } other || current.Placement != other.Placement ||
                current.ActiveTabIndex != other.ActiveTabIndex || current.Tabs.Count != other.Tabs.Count)
                return false;
            for (int slot = 0; slot < current.Tabs.Count; slot++)
                if (other.Tabs[slot] is not { } tab || !current.Tabs[slot].SameAs(tab)) return false;
        }
        return true;
    }
}

internal sealed class WorkspaceStorage
{
    private readonly SemaphoreSlim _writes = new(1, 1);
    internal bool SavingShortcuts { get; set; }

    public string Folder { get; } = Path.GetFullPath(Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jalium", "Works"));
    public string ExamplesFolder => Path.Combine(Folder, "Examples");
    private string SettingsPath => Path.Combine(Folder, "workspace.json");
    internal string DisplayPath => Path.Combine(Folder, "display.json");
    private string RecoveryFolder => Path.Combine(Folder, "Recovery");
    public string RecoveryPath(Guid id) => Path.Combine(RecoveryFolder, id.ToString("N") + ".json");
    public string SharedRecoveryPath(Guid id) => Path.Combine(RecoveryFolder, id.ToString("N") + ".shared");
    public string FindRecoveryPath(Guid id) => File.Exists(SharedRecoveryPath(id)) ? SharedRecoveryPath(id) : RecoveryPath(id);
    public IEnumerable<string> RecoveryPaths() => Directory.Exists(RecoveryFolder)
        ? Directory.EnumerateFiles(RecoveryFolder, "*.json").Concat(Directory.EnumerateFiles(RecoveryFolder, "*.shared"))
            .OrderBy(File.GetLastWriteTimeUtc) : [];

    public async Task<WorkspacePreferences> LoadAsync()
    {
        Directory.CreateDirectory(Folder);
        Directory.CreateDirectory(ExamplesFolder);
        Directory.CreateDirectory(RecoveryFolder);
        if (!File.Exists(SettingsPath))
            return new WorkspacePreferences();
        using var stream = File.OpenRead(SettingsPath);
        var settings = await JsonSerializer.DeserializeAsync(stream, WorkspaceJson.Default.WorkspacePreferences) ?? new WorkspacePreferences();
        return settings with
        {
            ProofingDictionary = settings.ProofingDictionary.IsDefault ? [] : settings.ProofingDictionary,
            CommandShortcuts = WorkspaceShortcuts.Load(settings.CommandShortcuts)
        };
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
