using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record FileSpaceTeam(Guid Id, Guid Owner, string Name, ImmutableArray<Guid> Members)
{
    internal bool Contains(Guid subject) => subject == Owner || Members.Contains(subject);
}

internal sealed record FileSpaceFolder(Guid Id, Guid Owner, Guid? TeamId, Guid? ParentId, string Name)
{
    private readonly ImmutableDictionary<Guid, DocumentArchive.ArchiveLink> _links =
        ImmutableDictionary<Guid, DocumentArchive.ArchiveLink>.Empty;
    private readonly ImmutableDictionary<Guid, RemoteLinkDelegation> _linkDelegations = ImmutableDictionary<Guid, RemoteLinkDelegation>.Empty;

    public ImmutableDictionary<Guid, DocumentArchive.ArchiveLink> Links
    {
        get => _links;
        init => _links = value ?? ImmutableDictionary<Guid, DocumentArchive.ArchiveLink>.Empty;
    }

    public ImmutableDictionary<Guid, RemoteLinkDelegation> LinkDelegations
    {
        get => _linkDelegations;
        init => _linkDelegations = value ?? ImmutableDictionary<Guid, RemoteLinkDelegation>.Empty;
    }
}
internal sealed record FileSpacePlacement(Guid DocumentId, Guid? TeamId, Guid? FolderId, string? Name, DateTimeOffset? TrashedAt);
internal sealed record PrivateFileActivity(Guid Subject, Guid DocumentId, bool Favorite, DateTimeOffset? LastOpenedAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FileSpaceState(int Schema, long Revision, ImmutableArray<FileSpaceTeam> Teams, ImmutableArray<FileSpaceFolder> Folders,
    ImmutableArray<FileSpacePlacement> Placements, ImmutableArray<PrivateFileActivity> Activity)
{
    internal static readonly FileSpaceState Empty = new(1, 0, [], [], [], []);
    internal bool IsTrashed(Guid documentId) => Placements.Any(file => file.DocumentId == documentId && file.TrashedAt.HasValue);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FileSpaceState))]
internal sealed partial class FileSpaceStorageJson : JsonSerializerContext;

internal static class FileSpaceStore
{
    internal const int MaximumBytes = 8 * 1024 * 1024;
    internal const string Name = "workspace.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<FileSpaceState> ReadAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return FileSpaceState.Empty;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16_384, true);
        if (file.Length is <= 0 or > MaximumBytes) throw Invalid();
        try
        {
            var state = await JsonSerializer.DeserializeAsync(file, FileSpaceStorageJson.Default.FileSpaceState, token).ConfigureAwait(false) ?? throw Invalid();
            Validate(state);
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("文件空间索引无法读取。", error); }
    }

    internal static void Validate(FileSpaceState state)
    {
        if (state.Schema != 1 || state.Revision < 0 || !Items(state.Teams, 64) || !Items(state.Folders, 1500) ||
            !Items(state.Placements, 256) || !Items(state.Activity, 12_000)) throw Invalid();
        var teams = new Dictionary<Guid, FileSpaceTeam>();
        foreach (var team in state.Teams)
        {
            if (team.Id == Guid.Empty || team.Owner == Guid.Empty || !ValidName(team.Name, 120) || !Items(team.Members, 200) ||
                !teams.TryAdd(team.Id, team) || team.Members.Any(id => id == Guid.Empty || id == team.Owner) ||
                team.Members.Distinct().Count() != team.Members.Length) throw Invalid();
        }

        var folders = new Dictionary<Guid, FileSpaceFolder>();
        var names = new HashSet<(Guid? Team, Guid? Parent, Guid Owner, string Name)>();
        foreach (var folder in state.Folders)
        {
            if (folder.Id == Guid.Empty || folder.Owner == Guid.Empty || !ValidName(folder.Name, 120) ||
                !DocumentArchive.ValidLinkStore(folder.Owner, folder.Links, folder.LinkDelegations) ||
                folder.TeamId is { } team && (!teams.TryGetValue(team, out var space) || space.Owner != folder.Owner) ||
                !folders.TryAdd(folder.Id, folder) || !names.Add((folder.TeamId, folder.ParentId, folder.Owner, NameKey(folder.Name)))) throw Invalid();
        }
        foreach (var folder in state.Folders)
        {
            Guid? parent = folder.ParentId;
            int depth = 1;
            while (parent is { } id)
            {
                if (++depth > 32 || !folders.TryGetValue(id, out var ancestor) || ancestor.TeamId != folder.TeamId || ancestor.Owner != folder.Owner)
                    throw Invalid();
                parent = ancestor.ParentId;
            }
        }

        var documents = new HashSet<Guid>();
        foreach (var file in state.Placements)
        {
            if (file.DocumentId == Guid.Empty || !documents.Add(file.DocumentId) || file.Name is { } name && !ValidName(name, 160) ||
                file.TeamId is { } team && !teams.ContainsKey(team) || file.TrashedAt is { } stamp && !Utc(stamp) ||
                file.FolderId is { } id && (!folders.TryGetValue(id, out var folder) || folder.TeamId != file.TeamId)) throw Invalid();
        }
        var preferences = new HashSet<(Guid Subject, Guid File)>();
        foreach (var activity in state.Activity)
        {
            if (activity.Subject == Guid.Empty || activity.DocumentId == Guid.Empty || !preferences.Add((activity.Subject, activity.DocumentId)) ||
                !activity.Favorite && activity.LastOpenedAt is null || activity.LastOpenedAt is { } stamp && !Utc(stamp)) throw Invalid();
        }
    }

    internal static string NameKey(string value) => value.Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    internal static bool ValidName(string? value, int limit)
    {
        if (value is not { Length: > 0 } || value.Length > limit || value != value.Trim() || value is "." or ".." ||
            value.EndsWith('.') || value.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 || value.Any(char.IsControl)) return false;
        try { _ = Utf8.GetByteCount(value); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool Items<T>(ImmutableArray<T> items, int limit) => !items.IsDefault && items.Length <= limit && items.All(item => item is not null);
    private static InvalidDataException Invalid() => new("文件空间数据的结构无效。");
}
