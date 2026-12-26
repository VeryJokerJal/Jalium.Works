using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jalium.Works.Notes;

/// <summary>Opaque IDs and storage usage reserved by an encrypted section while its contents are unavailable.</summary>
public sealed record NotesSectionUsage(ImmutableArray<Guid> OtherIds, int AssetCount, int AssetBytes, int Characters,
    int InkPoints, int HistoricalObjects)
{
    internal static NotesSectionUsage FromContent(NotesSectionContent content)
    {
        int characters = 0, points = 0;
        foreach (var item in content.Objects.Concat(content.History.SelectMany(v => v.Objects)))
        {
            characters += item.SourceText.Sum(s => s.Text.Length);
            characters += item.Content switch
            {
                NotesText text => text.Blocks.Sum(b => b.Text.Length),
                NotesTable table => table.Rows.Sum(r => r.Sum(cell => cell.Length)),
                NotesAttachment attachment => attachment.Caption.Length,
                NotesImage image => image.Caption.Length,
                _ => 0
            };
            if (item.Content is NotesInk ink) points += ink.Strokes.Sum(s => s.Points.Length);
        }
        return new([.. content.Assets.Select(a => a.Id), .. content.History.Select(v => v.Id)],
            content.Assets.Length, content.Assets.Sum(a => a.Bytes.Length), characters, points, content.History.Sum(v => v.Objects.Length));
    }
}

/// <summary>Only section metadata, usage and opaque identifiers remain available while a section is locked.</summary>
public sealed record NotesLockedSection(Guid SectionId, ImmutableArray<Guid> Pages, ImmutableArray<Guid> Objects,
    string Salt, string Nonce, string Tag, string Ciphertext, NotesSectionUsage Usage);

internal sealed record NotesSectionContent(ImmutableArray<NotesNode> Pages, ImmutableArray<NotesObject> Objects,
    ImmutableArray<NotesAsset> Assets, ImmutableArray<NotesPageVersion> History);

internal sealed class NotesSectionKey(byte[] key, byte[] salt) : IDisposable
{
    internal ReadOnlySpan<byte> Bytes => key;
    internal string Salt { get; } = Convert.ToBase64String(salt);
    internal NotesSectionKey Copy() => new((byte[])key.Clone(), Convert.FromBase64String(Salt));
    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}

internal static class NotesProtection
{
    private const int MaximumSections = 128;
    private const int SaltSize = 16, NonceSize = 12, TagSize = 16;
    private const int Iterations = 600_000;

    internal static NotesSectionKey Derive(ReadOnlySpan<char> password, string? existingSalt)
    {
        if (!AesGcm.IsSupported) throw new NotSupportedException("此平台不支持加密分区。");
        if (password.Length is < 8 or > 1024 || password.IsWhiteSpace())
            throw new ArgumentException("分区密码应为 8 至 1024 个字符，且不能全为空白。", nameof(password));
        var salt = existingSalt is null ? RandomNumberGenerator.GetBytes(SaltSize) : Decode(existingSalt, SaltSize);
        return new(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32), salt);
    }

    internal static void RequireClosed(NotesSnapshot snapshot)
    {
        if (!snapshot.UnlockedSections.IsEmpty)
            throw new InvalidOperationException("请先锁定受保护的分区，再复制或创建独立会话。");
    }

    internal static (HashSet<Guid> Pages, HashSet<Guid> Objects, int AssetBytes, int Characters,
        int InkPoints, int HistoricalObjects) ValidateHeaders(NotesSnapshot snapshot,
        Dictionary<Guid, NotesNode> nodes, HashSet<Guid> ids)
    {
        var protectedIds = new HashSet<Guid>();
        var locked = new HashSet<Guid>();
        var pages = new HashSet<Guid>();
        var objects = new HashSet<Guid>();
        if (snapshot.LockedSections.Length + snapshot.UnlockedSections.Length > MaximumSections) NotesValidation.Invalid();
        long size = 0;
        int assets = snapshot.Assets.Length, history = snapshot.History.Length;
        int assetBytes = 0, characters = 0, inkPoints = 0, historicalObjects = 0;
        foreach (var id in snapshot.UnlockedSections) CheckSection(id);
        foreach (var section in snapshot.LockedSections)
        {
            if (section is null || section.Pages.IsDefault || section.Objects.IsDefault || section.Pages.Length > 8192 ||
                section.Objects.Length > 8192 || string.IsNullOrEmpty(section.Ciphertext) || section.Ciphertext.Length % 4 != 0 ||
                (size += section.Ciphertext.Length) > NotesValidation.MaximumStoreBytes) NotesValidation.Invalid();
            var usage = section.Usage;
            if (usage is null || usage.OtherIds.IsDefault || usage.OtherIds.Length > 1152 ||
                usage.AssetCount < 0 || usage.AssetCount > usage.OtherIds.Length ||
                usage.AssetBytes is < 0 or > NotesValidation.MaximumTotalAssets ||
                usage.Characters is < 0 or > NotesValidation.MaximumTotalText ||
                usage.InkPoints is < 0 or > NotesValidation.MaximumPoints ||
                usage.HistoricalObjects is < 0 or > NotesValidation.MaximumHistoricalObjects ||
                (assets += usage.AssetCount) > 1024 || (history += usage.OtherIds.Length - usage.AssetCount) > 128 ||
                (assetBytes += usage.AssetBytes) > NotesValidation.MaximumTotalAssets ||
                (characters += usage.Characters) > NotesValidation.MaximumTotalText ||
                (inkPoints += usage.InkPoints) > NotesValidation.MaximumPoints ||
                (historicalObjects += usage.HistoricalObjects) > NotesValidation.MaximumHistoricalObjects) NotesValidation.Invalid();
            foreach (var id in usage.OtherIds)
                if (id == Guid.Empty || !ids.Add(id)) NotesValidation.Invalid();
            CheckSection(section.SectionId);
            locked.Add(section.SectionId);
            _ = Decode(section.Salt, SaltSize);
            _ = Decode(section.Nonce, NonceSize);
            _ = Decode(section.Tag, TagSize);
            foreach (var id in section.Pages)
                if (id == Guid.Empty || !ids.Add(id) || !pages.Add(id)) NotesValidation.Invalid();
            foreach (var id in section.Objects)
                if (id == Guid.Empty || !ids.Add(id) || !objects.Add(id)) NotesValidation.Invalid();
        }
        if (pages.Count + snapshot.Nodes.Length > 8192 || objects.Count + snapshot.Objects.Length > 8192 ||
            snapshot.Nodes.Any(n => n.ParentId.HasValue && locked.Contains(n.ParentId.Value))) NotesValidation.Invalid();
        return (pages, objects, assetBytes, characters, inkPoints, historicalObjects);

        void CheckSection(Guid id)
        {
            if (!nodes.TryGetValue(id, out var node) || node.Kind != NotesNodeKind.Section || !protectedIds.Add(id))
                NotesValidation.Invalid();
        }
    }

    internal static Dictionary<Guid, Guid> PageSections(NotesSnapshot snapshot)
    {
        var nodes = snapshot.Nodes.ToDictionary(n => n.Id);
        var sections = new Dictionary<Guid, Guid>();
        foreach (var page in nodes.Values.Where(node => node.Kind == NotesNodeKind.Page))
        {
            var owner = nodes[page.ParentId!.Value];
            while (owner.Kind == NotesNodeKind.Page) owner = nodes[owner.ParentId!.Value];
            sections.Add(page.Id, owner.Id);
        }
        return sections;
    }

    internal static void ValidateAssets(NotesSnapshot snapshot)
    {
        if (snapshot.UnlockedSections.IsEmpty) return;
        var opened = snapshot.UnlockedSections.ToHashSet();
        var sections = PageSections(snapshot);
        var owners = new Dictionary<Guid, Guid>();
        foreach (var item in NotesSdk.WithVersions(snapshot))
        {
            var owner = sections[item.PageId];
            if (!opened.Contains(owner)) owner = Guid.Empty;
            foreach (var asset in NotesSdk.AssetIds(item.Content))
                if (!owners.TryAdd(asset, owner) && owners[asset] != owner)
                    throw new InvalidOperationException("同一份附件不能跨受保护分区共用。请先创建独立附件。");
        }
        if (snapshot.Assets.Any(a => !owners.ContainsKey(a.Id)))
            throw new InvalidOperationException("保护分区前，请为没有归属的附件指定页面。");
    }

    internal static void CheckTransition(NotesSnapshot before, NotesSnapshot after)
    {
        if (!before.LockedSections.IsEmpty)
        {
            var originalNodes = before.Nodes.ToDictionary(n => n.Id);
            var afterNodes = after.Nodes.ToDictionary(n => n.Id);
            foreach (var section in before.LockedSections)
            {
                for (var node = originalNodes[section.SectionId]; node is not null;
                    node = node.ParentId is { } parent ? originalNodes[parent] : null)
                {
                    var next = afterNodes[node.Id];
                    if (node.ParentId != next.ParentId || node.Id == section.SectionId && node != next)
                        throw new InvalidOperationException("移动或修改受保护分区前请先解锁。");
                }
            }
            var remaining = after.Objects.Select(item => item.Id).ToHashSet();
            if (before.Objects.Any(item => !remaining.Contains(item.Id)))
                throw new InvalidOperationException("此操作会移除对象。请先解锁其他分区，以便检查是否仍有链接指向它们。");
        }
        if (before.UnlockedSections.IsEmpty) return;
        var opened = before.UnlockedSections.ToHashSet();
        var oldPages = PageSections(before);
        var newPages = PageSections(after);
        foreach (var pair in oldPages)
            if (newPages.TryGetValue(pair.Key, out var owner)) Boundary(pair.Value, owner);
        var oldObjects = before.Objects.ToDictionary(item => item.Id, item => oldPages[item.PageId]);
        foreach (var item in after.Objects)
            if (oldObjects.TryGetValue(item.Id, out var owner)) Boundary(owner, newPages[item.PageId]);

        // Replacing the old card and creating a new one in one commit must not silently
        // reassign protected bytes to a public section.
        var oldAssets = new Dictionary<Guid, Guid>();
        foreach (var item in NotesSdk.WithVersions(before))
            foreach (var id in NotesSdk.AssetIds(item.Content))
                oldAssets.TryAdd(id, oldPages[item.PageId]);
        foreach (var item in NotesSdk.WithVersions(after))
            foreach (var id in NotesSdk.AssetIds(item.Content))
                if (oldAssets.TryGetValue(id, out var previous)) Boundary(previous, newPages[item.PageId]);

        void Boundary(Guid from, Guid to)
        {
            if (from != to && (opened.Contains(from) || opened.Contains(to)))
                throw new InvalidOperationException("受保护分区中的页面或对象不能跨分区移动。");
        }
    }

    internal static NotesSnapshot Seal(NotesSnapshot snapshot, Guid sectionId, NotesSectionKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pages = NotesSdk.Descendants(snapshot, [sectionId]);
        pages.Remove(sectionId);
        var selected = snapshot.Objects.Where(o => pages.Contains(o.PageId)).ToImmutableArray();
        var history = snapshot.History.Where(v => pages.Contains(v.PageId)).ToImmutableArray();
        var assets = selected.Concat(history.SelectMany(v => v.Objects)).SelectMany(o => NotesSdk.AssetIds(o.Content)).ToHashSet();
        var content = new NotesSectionContent([.. snapshot.Nodes.Where(n => pages.Contains(n.Id))], selected,
            [.. snapshot.Assets.Where(a => assets.Contains(a.Id))], history);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var envelope = new NotesLockedSection(sectionId, [.. content.Pages.Select(p => p.Id)], [.. selected.Select(o => o.Id)],
            key.Salt, Convert.ToBase64String(nonce), "", "", NotesSectionUsage.FromContent(content));
        var data = JsonSerializer.SerializeToUtf8Bytes(content, NotesJson.Default.NotesSectionContent);
        try
        {
            if (data.Length > NotesValidation.MaximumStoreBytes * 3 / 4) throw new InvalidDataException("受保护分区超出存储容量。");
            token.ThrowIfCancellationRequested();
            var cipher = new byte[data.Length];
            using var aes = new AesGcm(key.Bytes, TagSize);
            aes.Encrypt(nonce, data, cipher, tag, Context(snapshot.Id, envelope));
            envelope = envelope with { Tag = Convert.ToBase64String(tag), Ciphertext = Convert.ToBase64String(cipher) };
        }
        finally { CryptographicOperations.ZeroMemory(data); }

        return snapshot with
        {
            Nodes = [.. snapshot.Nodes.Where(n => !pages.Contains(n.Id))],
            Objects = [.. snapshot.Objects.Where(o => !pages.Contains(o.PageId))],
            Assets = [.. snapshot.Assets.Where(a => !assets.Contains(a.Id))],
            History = [.. snapshot.History.Where(v => !pages.Contains(v.PageId))],
            LockedSections = snapshot.LockedSections.Add(envelope),
            UnlockedSections = snapshot.UnlockedSections.Remove(sectionId)
        };
    }

    internal static NotesSnapshot Open(NotesSnapshot snapshot, NotesLockedSection envelope, NotesSectionKey key,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] cipher;
        try { cipher = Convert.FromBase64String(envelope.Ciphertext); }
        catch (FormatException error) { throw new InvalidDataException("受保护分区格式无效。", error); }
        var data = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key.Bytes, TagSize);
            aes.Decrypt(Decode(envelope.Nonce, NonceSize), cipher, Decode(envelope.Tag, TagSize), data, Context(snapshot.Id, envelope));
            token.ThrowIfCancellationRequested();
            var contents = JsonSerializer.Deserialize(data, NotesJson.Default.NotesSectionContent);
            if (contents is null || contents.Pages.IsDefault || contents.Objects.IsDefault ||
                contents.History.IsDefault || contents.Assets.IsDefault ||
                !contents.Pages.Select(p => p.Id).SequenceEqual(envelope.Pages) ||
                !contents.Objects.Select(o => o.Id).SequenceEqual(envelope.Objects)) NotesValidation.Invalid();
            var next = snapshot with
            {
                Nodes = snapshot.Nodes.AddRange(contents.Pages),
                Objects = snapshot.Objects.AddRange(contents.Objects),
                Assets = snapshot.Assets.AddRange(contents.Assets),
                History = snapshot.History.AddRange(contents.History),
                LockedSections = snapshot.LockedSections.Remove(envelope),
                UnlockedSections = snapshot.UnlockedSections.Add(envelope.SectionId)
            };
            NotesValidation.Validate(next);
            var used = NotesSectionUsage.FromContent(contents);
            if (!used.OtherIds.SequenceEqual(envelope.Usage.OtherIds) ||
                (used with { OtherIds = envelope.Usage.OtherIds }) != envelope.Usage) NotesValidation.Invalid();
            var members = NotesSdk.Descendants(next, [envelope.SectionId]);
            members.Remove(envelope.SectionId);
            if (!members.SetEquals(envelope.Pages) || contents.Objects.Any(o => !members.Contains(o.PageId)) ||
                contents.History.Any(v => !members.Contains(v.PageId))) NotesValidation.Invalid();
            return next;
        }
        catch (CryptographicException error)
        {
            throw new UnauthorizedAccessException("密码不正确，或受保护的内容已更改。", error);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static byte[] Decode(string? text, int length)
    {
        var bytes = new byte[length];
        if (text is null || text.Length != (length + 2) / 3 * 4 ||
            !Convert.TryFromBase64String(text, bytes, out int written) || written != length) NotesValidation.Invalid();
        return bytes;
    }

    // Bind each envelope to its workspace, section and ordered opaque link index.
    private static byte[] Context(Guid workspace, NotesLockedSection envelope)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("Jalium.Works.Notes.Section.v1");
        writer.Write(workspace.ToByteArray());
        writer.Write(envelope.SectionId.ToByteArray());
        writer.Write(envelope.Pages.Length);
        foreach (var id in envelope.Pages) writer.Write(id.ToByteArray());
        writer.Write(envelope.Objects.Length);
        foreach (var id in envelope.Objects) writer.Write(id.ToByteArray());
        var usage = envelope.Usage;
        writer.Write(usage.OtherIds.Length);
        foreach (var id in usage.OtherIds) writer.Write(id.ToByteArray());
        writer.Write(usage.AssetCount);
        writer.Write(usage.AssetBytes);
        writer.Write(usage.Characters);
        writer.Write(usage.InkPoints);
        writer.Write(usage.HistoricalObjects);
        return stream.ToArray();
    }
}
