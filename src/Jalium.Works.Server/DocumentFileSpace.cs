using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal Task<RemoteFileSpaceSnapshot> ReadFileSpaceAsync(ServicePrincipal caller, CancellationToken token) => Locked(async () =>
    {
        var state = await ReadFileSpaceAsync(caller.TenantId, token);
        var teams = state.Teams.Where(team => team.Contains(caller.SubjectId)).ToDictionary(team => team.Id);
        var folders = state.Folders.Where(folder => folder.TeamId is { } team ? teams.ContainsKey(team) : folder.Owner == caller.SubjectId);
        var activity = state.Activity.Where(item => item.Subject == caller.SubjectId).ToDictionary(item => item.DocumentId);
        var locations = state.Placements.ToDictionary(item => item.DocumentId);
        var files = ImmutableArray.CreateBuilder<RemoteSpaceFile>();
        var delegated = ImmutableArray.CreateBuilder<RemoteDelegatedLinkTarget>();
        foreach (var folder in state.Folders)
            if (ActiveDelegation(caller.TenantId, caller.SubjectId, folder.LinkDelegations) is { } scope)
                delegated.Add(new(folder.Id, folder.Name, null, scope));
        foreach (var record in await ReadFileCatalogAsync(caller.TenantId, token))
        {
            var file = locations.GetValueOrDefault(record.Id);
            string name = EffectiveName(record, file ?? DefaultPlacement(record.Id));
            if (file?.TrashedAt is null && ActiveDelegation(caller.TenantId, caller.SubjectId, record.LinkDelegations) is { } scope)
                delegated.Add(new(record.Id, name, record.Kind, scope));
            if (RoleFor(record, caller) is not { } role) continue;
            if (file?.TrashedAt is not null && role != RemoteDocumentRole.Owner) continue;
            bool knownPlace = file?.TeamId is { } team ? teams.ContainsKey(team) : role == RemoteDocumentRole.Owner;
            var personal = activity.GetValueOrDefault(record.Id);
            var version = record.Current;
            files.Add(new(record.Id, name, record.Kind, role, version.Revision, version.Bytes, version.CreatedAt,
                knownPlace ? file?.TeamId : null, knownPlace ? file?.FolderId : null,
                personal?.Favorite == true, personal?.LastOpenedAt, file?.TrashedAt));
        }
        return new RemoteFileSpaceSnapshot(state.Revision, caller.SubjectId,
            [.. teams.Values.OrderBy(team => team.Name, StringComparer.OrdinalIgnoreCase).ThenBy(team => team.Id)
                .Select(team => new RemoteFileTeam(team.Id, team.Name, team.Owner == caller.SubjectId, team.Owner == caller.SubjectId ? team.Members : []))],
            [.. folders.OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase).ThenBy(folder => folder.Id)
                .Select(folder => new RemoteFileFolder(folder.Id, folder.TeamId, folder.ParentId, folder.Name, folder.Owner == caller.SubjectId))],
            [.. files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ThenBy(file => file.DocumentId)])
        {
            TenantId = caller.TenantId,
            CanAdministerService = _configuration.CanAdminister(caller),
            ReceivedLinkDelegations = [.. delegated.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.TargetId)]
        };
    }, token);

    internal Task<RemoteFileSpaceResult> ChangeFileSpaceAsync(ServicePrincipal caller, RemoteFileSpaceRequest request, CancellationToken token) => Locked(async () =>
    {
        if (request.BaseRevision < 0) throw Invalid("文件空间修订无效。");
        var state = await ReadFileSpaceAsync(caller.TenantId, token);
        if (request.BaseRevision != state.Revision)
            throw Error(409, "FILE_SPACE_REVISION_CONFLICT", "文件空间已有更新。", "刷新文件空间后重试。", true);
        var edit = request.Change switch
        {
            CreateFileTeam create => AddTeam(state, caller.SubjectId, create),
            SetFileTeamMember member => ChangeMember(state, caller, member),
            CreateRemoteFileFolder create => AddFolder(state, caller.SubjectId, create),
            RenameRemoteFileFolder rename => RenameFolder(state, caller.SubjectId, rename),
            DeleteRemoteFileFolder remove => DeleteFolder(state, caller.SubjectId, remove),
            MoveRemoteFile move => await MoveFileAsync(state, caller, move, token),
            SetRemoteFileTrash trash => await TrashFileAsync(state, caller, trash, token),
            SetRemoteFileFavorite favorite => await UpdateActivityAsync(state, caller, favorite.DocumentId, favorite.IsFavorite, false, token),
            MarkRemoteFileOpened opened => await UpdateActivityAsync(state, caller, opened.DocumentId, null, true, token),
            _ => throw Invalid("文件空间操作无效。")
        };
        if (ReferenceEquals(edit.State, state)) return new RemoteFileSpaceResult(state.Revision, edit.Id, edit.Name);
        var updated = await CommitFileSpaceAsync(caller.TenantId, edit.State, token);
        return new RemoteFileSpaceResult(updated.Revision, edit.Id, edit.Name);
    }, token);

    private async Task<FileSpaceState> CommitFileSpaceAsync(Guid tenant, FileSpaceState state, CancellationToken token)
    {
        var updated = state with { Revision = checked(state.Revision + 1) };
        FileSpaceStore.Validate(updated);
        var content = JsonSerializer.SerializeToUtf8Bytes(updated, FileSpaceStorageJson.Default.FileSpaceState);
        if (content.Length > FileSpaceStore.MaximumBytes) throw Limit("租户的文件空间索引已达到容量上限。");
        string directory = Tenant(tenant);
        Directory.CreateDirectory(directory);
        await AtomicFile.WriteAsync(Path.Combine(directory, FileSpaceStore.Name), content, true, token);
        return updated;
    }

    private static FileSpaceEdit AddTeam(FileSpaceState state, Guid owner, CreateFileTeam request)
    {
        if (state.Teams.Length >= 64) throw Limit("团队文件空间已达到数量上限。");
        var name = ValidateFileSpaceName(request.Name, 120);
        if (state.Teams.Any(team => team.Owner == owner && SameName(team.Name, name))) throw NameConflict();
        var team = new FileSpaceTeam(Guid.NewGuid(), owner, name, []);
        return new(state with { Teams = state.Teams.Add(team) }, team.Id, name);
    }

    private FileSpaceEdit ChangeMember(FileSpaceState state, ServicePrincipal caller, SetFileTeamMember request)
    {
        var team = RequireTeam(state, request.TeamId, caller.SubjectId, ownerOnly: true);
        if (request.SubjectId == Guid.Empty || request.SubjectId == team.Owner || !_configuration.ContainsSubject(caller.TenantId, request.SubjectId))
            throw Invalid("团队成员必须是当前租户的其他已登记主体。");
        if (team.Members.Contains(request.SubjectId) == request.IsMember) return new(state, team.Id, team.Name);
        if (request.IsMember && team.Members.Length >= 200) throw Limit("团队成员已达到数量上限。");
        var next = team with { Members = request.IsMember ? team.Members.Add(request.SubjectId) : team.Members.Remove(request.SubjectId) };
        return new(state with { Teams = state.Teams.Replace(team, next) }, team.Id, team.Name);
    }

    private static FileSpaceEdit AddFolder(FileSpaceState state, Guid subject, CreateRemoteFileFolder request)
    {
        if (state.Folders.Length >= 1500) throw Limit("文件夹已达到数量上限。");
        RequirePlace(state, subject, request.TeamId, request.ParentId, ownerOnly: true);
        if (request.ParentId is { } current)
        {
            var ancestor = state.Folders.First(folder => folder.Id == current);
            if (FolderDepth(state, ancestor) >= 32) throw Invalid("文件夹层级最多为 32 层。");
        }
        var name = ValidateFileSpaceName(request.Name, 120);
        RequireUnusedFolderName(state, subject, request.TeamId, request.ParentId, name);
        var next = new FileSpaceFolder(Guid.NewGuid(), subject, request.TeamId, request.ParentId, name);
        return new(state with { Folders = state.Folders.Add(next) }, next.Id, next.Name);
    }

    private static int FolderDepth(FileSpaceState state, FileSpaceFolder folder)
    {
        int depth = 1;
        for (Guid? parent = folder.ParentId; parent is { } id; parent = state.Folders.First(value => value.Id == id).ParentId) depth++;
        return depth;
    }

    private static FileSpaceEdit RenameFolder(FileSpaceState state, Guid subject, RenameRemoteFileFolder request)
    {
        var folder = RequireManagedFolder(state, subject, request.FolderId);
        var name = ValidateFileSpaceName(request.Name, 120);
        if (folder.Name == name) return new(state, folder.Id, folder.Name);
        RequireUnusedFolderName(state, subject, folder.TeamId, folder.ParentId, name, folder.Id);
        return new(state with { Folders = state.Folders.Replace(folder, folder with { Name = name }) }, folder.Id, name);
    }

    private static FileSpaceEdit DeleteFolder(FileSpaceState state, Guid subject, DeleteRemoteFileFolder request)
    {
        var folder = RequireManagedFolder(state, subject, request.FolderId);
        if (state.Folders.Any(value => value.ParentId == folder.Id) || state.Placements.Any(value => value.FolderId == folder.Id))
            throw Error(409, "FILE_FOLDER_NOT_EMPTY", "文件夹仍包含文件、回收站项目或子文件夹。", "先移走内部项目。");
        return new(state with { Folders = state.Folders.Remove(folder) }, folder.Id, folder.Name);
    }

    private async Task<FileSpaceEdit> MoveFileAsync(FileSpaceState state, ServicePrincipal caller, MoveRemoteFile request, CancellationToken token)
    {
        var record = await RequireFileAsync(state, caller, request.DocumentId, ownerOnly: true, allowTrashed: false, token);
        RequirePlace(state, caller.SubjectId, request.TeamId, request.FolderId);
        var previous = Placement(state, record.Id);
        string name = request.Name is { } value ? ValidateFileSpaceName(value, 160) : EffectiveName(record, previous);
        if (previous.TeamId == request.TeamId && previous.FolderId == request.FolderId && name == EffectiveName(record, previous))
            return new(state, record.Id, name);
        var names = await OtherNamesAsync(state, record, request.TeamId, request.FolderId, token);
        if (names.Contains(FileSpaceStore.NameKey(name))) throw NameConflict();
        return Place(state, previous, previous with { TeamId = request.TeamId, FolderId = request.FolderId, Name = name }, name);
    }

    private async Task<FileSpaceEdit> TrashFileAsync(FileSpaceState state, ServicePrincipal caller, SetRemoteFileTrash request, CancellationToken token)
    {
        var record = await RequireFileAsync(state, caller, request.DocumentId, ownerOnly: true, allowTrashed: true, token);
        var previous = Placement(state, record.Id);
        var name = EffectiveName(record, previous);
        if (previous.TrashedAt.HasValue == request.InTrash) return new(state, record.Id, name);
        if (request.InTrash) return Place(state, previous, previous with { TrashedAt = DateTimeOffset.UtcNow }, name);
        bool teamAvailable = previous.TeamId is not { } team || state.Teams.Any(value => value.Id == team && value.Contains(caller.SubjectId));
        var teamId = teamAvailable ? previous.TeamId : null;
        var folderId = teamAvailable ? previous.FolderId : null;
        var names = await OtherNamesAsync(state, record, teamId, folderId, token);
        string restored = AvailableName(names, name);
        return Place(state, previous, previous with { TeamId = teamId, FolderId = folderId, Name = restored, TrashedAt = null }, restored);
    }

    private async Task<FileSpaceEdit> UpdateActivityAsync(FileSpaceState state, ServicePrincipal caller, Guid id, bool? favorite, bool opened,
        CancellationToken token)
    {
        var record = await RequireFileAsync(state, caller, id, ownerOnly: false, allowTrashed: false, token);
        var old = state.Activity.FirstOrDefault(value => value.Subject == caller.SubjectId && value.DocumentId == id);
        var next = new PrivateFileActivity(caller.SubjectId, id, favorite ?? old?.Favorite ?? false, opened ? DateTimeOffset.UtcNow : old?.LastOpenedAt);
        if (next == old || old is null && !next.Favorite && next.LastOpenedAt is null) return new(state, id);
        var without = old is null ? state.Activity : state.Activity.Remove(old);
        if (next is { Favorite: false, LastOpenedAt: null }) return new(state with { Activity = without }, id);
        if (without.Length >= 12_000) throw Limit("文件收藏及近期记录已达到数量上限。");
        return new(state with { Activity = without.Add(next) }, record.Id);
    }

    private async Task<ArchiveDocument> RequireFileAsync(FileSpaceState state, ServicePrincipal caller, Guid id, bool ownerOnly,
        bool allowTrashed, CancellationToken token)
    {
        var record = await ReadAsync(caller.TenantId, id, token);
        if (record is null || RoleFor(record, caller) is not { } role ||
            state.IsTrashed(id) && (!allowTrashed || role != RemoteDocumentRole.Owner)) throw Missing();
        if (ownerOnly && role != RemoteDocumentRole.Owner) throw FileSpaceDenied();
        return record;
    }

    private async Task<HashSet<string>> OtherNamesAsync(FileSpaceState state, ArchiveDocument current, Guid? teamId, Guid? folderId, CancellationToken token)
    {
        var locations = state.Placements.ToDictionary(value => value.DocumentId);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in await ReadFileCatalogAsync(current.Tenant, token))
        {
            if (record.Id == current.Id || teamId is null && record.Owner != current.Owner) continue;
            var place = locations.GetValueOrDefault(record.Id) ?? DefaultPlacement(record.Id);
            if (place.TrashedAt is null && place.TeamId == teamId && place.FolderId == folderId)
                names.Add(FileSpaceStore.NameKey(EffectiveName(record, place)));
        }
        return names;
    }

    private async Task<ImmutableArray<ArchiveDocument>> ReadFileCatalogAsync(Guid tenant, CancellationToken token)
    {
        string path = Tenant(tenant);
        if (!Directory.Exists(path)) return [];
        var records = ImmutableArray.CreateBuilder<ArchiveDocument>();
        foreach (var folder in Directory.EnumerateDirectories(path))
        {
            token.ThrowIfCancellationRequested();
            if (ServiceBackupInventory.CanonicalId(Path.GetFileName(folder), out var id) && await ReadAsync(tenant, id, token) is { } record)
            {
                if (records.Count >= MaximumDocuments) throw new InvalidDataException("文档目录超过租户预算。");
                records.Add(record);
            }
        }
        return records.ToImmutable();
    }

    private Task<FileSpaceState> ReadFileSpaceAsync(Guid tenant, CancellationToken token) =>
        FileSpaceStore.ReadAsync(Path.Combine(Tenant(tenant), FileSpaceStore.Name), token);

    private async Task<bool> IsFileTrashedAsync(Guid tenant, Guid id, CancellationToken token) => (await ReadFileSpaceAsync(tenant, token)).IsTrashed(id);

    private static FileSpaceEdit Place(FileSpaceState state, FileSpacePlacement old, FileSpacePlacement next, string name)
    {
        var earlier = state.Placements.FirstOrDefault(value => value.DocumentId == old.DocumentId);
        return new(state with { Placements = earlier is null ? state.Placements.Add(next) : state.Placements.Replace(earlier, next) }, next.DocumentId, name);
    }

    private static FileSpacePlacement Placement(FileSpaceState state, Guid document) =>
        state.Placements.FirstOrDefault(value => value.DocumentId == document) ?? DefaultPlacement(document);
    private static FileSpacePlacement DefaultPlacement(Guid document) => new(document, null, null, null, null);
    private static string EffectiveName(ArchiveDocument record, FileSpacePlacement place) => place.Name ??
        (FileSpaceStore.ValidName(record.Name, 160) ? record.Name : "文档" + DocumentStore.Extension(record.Versions[0].Public.Format));

    private static void RequirePlace(FileSpaceState state, Guid subject, Guid? team, Guid? folder, bool ownerOnly = false)
    {
        if (team is { } teamId) _ = RequireTeam(state, teamId, subject, ownerOnly);
        if (folder is not { } id) return;
        var place = state.Folders.FirstOrDefault(value => value.Id == id);
        if (place is null || place.TeamId != team || team is null && place.Owner != subject) throw FileSpaceMissing();
    }

    private static FileSpaceTeam RequireTeam(FileSpaceState state, Guid id, Guid subject, bool ownerOnly)
    {
        var team = state.Teams.FirstOrDefault(value => value.Id == id);
        if (team is null || !team.Contains(subject)) throw FileSpaceMissing();
        if (ownerOnly && team.Owner != subject) throw FileSpaceDenied();
        return team;
    }

    private static FileSpaceFolder RequireManagedFolder(FileSpaceState state, Guid subject, Guid id)
    {
        var folder = state.Folders.FirstOrDefault(value => value.Id == id) ?? throw FileSpaceMissing();
        RequirePlace(state, subject, folder.TeamId, id, ownerOnly: true);
        return folder;
    }

    private static void RequireUnusedFolderName(FileSpaceState state, Guid subject, Guid? teamId, Guid? parentId, string name, Guid? except = null)
    {
        if (state.Folders.Any(value => value.Id != except && value.Owner == subject && value.TeamId == teamId &&
            value.ParentId == parentId && SameName(value.Name, name))) throw NameConflict();
    }

    private static string AvailableName(HashSet<string> used, string original)
    {
        if (!used.Contains(FileSpaceStore.NameKey(original))) return original;
        string extension = Path.GetExtension(original);
        if (extension.Length > 18) extension = "";
        string stem = original[..(original.Length - extension.Length)];
        if (stem.Length == 0) stem = "恢复文件";
        for (int number = 2; number <= MaximumDocuments + 2; number++)
        {
            string suffix = $" ({number}){extension}";
            int limit = Math.Min(stem.Length, 160 - suffix.Length);
            if (char.IsHighSurrogate(stem[limit - 1])) limit--;
            string name = stem[..limit].TrimEnd() + suffix;
            if (!used.Contains(FileSpaceStore.NameKey(name))) return name;
        }
        throw NameConflict();
    }

    private static string ValidateFileSpaceName(string? input, int max)
    {
        string name = input?.Trim() ?? "";
        return FileSpaceStore.ValidName(name, max) ? name : throw Invalid("名称为空、过长或包含文件系统保留字符。");
    }

    private static bool SameName(string first, string second) => FileSpaceStore.NameKey(first) == FileSpaceStore.NameKey(second);
    private static JobFailure FileSpaceMissing() => Error(404, "FILE_SPACE_NOT_FOUND", "找不到文件夹或团队空间。", "检查当前访问权限。");
    private static JobFailure FileSpaceDenied() => Error(403, "PERMISSION_DENIED", "当前账户无权整理此文件或文件空间。", "由所有者执行此操作。");
    private static JobFailure NameConflict() => Error(409, "FILE_NAME_CONFLICT", "目标位置已占用此名称。", "指定新名称后重试。");
    private sealed record FileSpaceEdit(FileSpaceState State, Guid Id, string? Name = null);
}
