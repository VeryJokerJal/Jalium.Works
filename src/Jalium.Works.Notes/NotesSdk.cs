using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Notes;

public static partial class NotesSdk
{
    public const string ThemeUri = "/Jalium.Works.Notes;component/Themes/Notes.jalxaml";

#if WORKS_JALIUM_UI
    /// <summary>Loads the default lookless workspace theme for an initialized Jalium application.</summary>
    public static Jalium.UI.ResourceDictionary CreateTheme() =>
        Jalium.Works.Sdk.UI.WorksTheme.Load(typeof(NotesWorkspace), ThemeUri);
#endif

    public static NotesSession Create() => new(CreateSnapshot());
    public static NotesSession FromSnapshot(NotesSnapshot snapshot) => new(snapshot);
    public static Task<NotesSession> OpenAsync(string path, CancellationToken cancellationToken = default)
        => NotesStore.OpenAsync(path, false, cancellationToken);
    public static Task<NotesSession> OpenOrCreateAsync(string path, CancellationToken cancellationToken = default)
        => NotesStore.OpenAsync(path, true, cancellationToken);

    /// <summary>Saves an independent copy to a new path without overwriting an existing workspace.</summary>
    public static async Task SaveCopyAsync(NotesSnapshot snapshot, string path, CancellationToken cancellationToken = default)
    {
        NotesValidation.Validate(snapshot);
        _ = await NotesStore.WriteAsync(Path.GetFullPath(path), snapshot, null, cancellationToken).ConfigureAwait(false);
    }

    internal static NotesSnapshot CreateSnapshot()
    {
        var notebook = new NotesNode(Guid.NewGuid(), NotesNodeKind.Notebook, "我的笔记");
        var section = new NotesNode(Guid.NewGuid(), NotesNodeKind.Section, "随手记", notebook.Id);
        var page = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "未命名页面", section.Id);
        return new(Guid.NewGuid(), 0, [notebook, section, page], [], []);
    }

    public static string CreateLink(NotesSnapshot snapshot, NotesTarget target)
    {
        var resolved = ResolveTarget(snapshot, target) ?? throw new ArgumentException("笔记链接目标不存在。", nameof(target));
        return $"jwork-notes://{snapshot.Id:N}/{resolved.PageId:N}" + (resolved.ObjectId is { } item ? $"/{item:N}" : "");
    }

    public static NotesTarget? ResolveLink(NotesSnapshot snapshot, string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != "jwork-notes" ||
            !Guid.TryParseExact(uri.Host, "N", out Guid workspace) || workspace != snapshot.Id ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is < 1 or > 2 || !Guid.TryParseExact(segments[0], "N", out var page)) return null;
        return segments.Length == 1 ? ResolveTarget(snapshot, new(page)) :
            Guid.TryParseExact(segments[1], "N", out var objectId) ? ResolveTarget(snapshot, new(page, objectId)) : null;
    }

    public static NotesTarget? ResolveTarget(NotesSnapshot snapshot, NotesTarget target)
    {
        var deleted = TrashedPages(snapshot);
        if (target.ObjectId is { } id)
            return snapshot.Objects.FirstOrDefault(item => item.Id == id) is { } item && !deleted.Contains(item.PageId)
                ? new(item.PageId, id) : null;
        return !deleted.Contains(target.PageId) && snapshot.Nodes.Any(node => node.Id == target.PageId && node.Kind == NotesNodeKind.Page)
            ? target : null;
    }

    public static ImmutableArray<NotesHit> Search(NotesSnapshot snapshot, string query, int limit = 128)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (limit is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        query = query.Trim();
        if (query.Length == 0) return [];
        bool tagOnly = query.StartsWith('#');
        if (tagOnly) query = query[1..].Trim();
        if (query.Length == 0) return [];
        var deleted = TrashedPages(snapshot);
        var results = ImmutableArray.CreateBuilder<NotesHit>();
        var assets = snapshot.Assets.ToDictionary(asset => asset.Id);
        if (!tagOnly)
            foreach (var page in snapshot.Nodes)
            {
                if (results.Count == limit) return results.ToImmutable();
                if (page.Kind == NotesNodeKind.Page && !deleted.Contains(page.Id)) Add(new(page.Id), NotesSearchKind.PageTitle, page.Title);
            }
        foreach (var item in snapshot.Objects)
        {
            if (results.Count == limit) break;
            if (deleted.Contains(item.PageId)) continue;
            var target = new NotesTarget(item.PageId, item.Id);
            if (!tagOnly)
            {
                switch (item.Content)
                {
                    case NotesText text:
                        for (int index = 0; index < text.Blocks.Length; index++) Add(target, NotesSearchKind.Text, text.Blocks[index].Text, index);
                        break;
                    case NotesTable table:
                        int cell = 0;
                        foreach (var row in table.Rows)
                            foreach (string value in row) Add(target, NotesSearchKind.TableCell, value, cell++);
                        break;
                    case NotesImage image:
                        Add(target, NotesSearchKind.MediaCaption, image.Caption);
                        Add(target, NotesSearchKind.AttachmentName, assets[image.AssetId].FileName);
                        break;
                    case NotesAttachment attachment:
                        Add(target, NotesSearchKind.MediaCaption, attachment.Caption);
                        Add(target, NotesSearchKind.AttachmentName, assets[attachment.AssetId].FileName);
                        break;
                }
                for (int index = 0; index < item.SourceText.Length; index++)
                {
                    var source = item.SourceText[index];
                    Add(target, source.Kind switch
                    {
                        NotesSourceKind.Ocr => NotesSearchKind.Ocr, NotesSourceKind.Transcript => NotesSearchKind.Transcript,
                        NotesSourceKind.TimeNote => NotesSearchKind.TimeNote, _ => NotesSearchKind.Text
                    }, source.Text, index, source.SourcePage, source.StartsAt);
                }
            }
            for (int index = 0; index < item.Tags.Length; index++) Add(target, NotesSearchKind.Tag, item.Tags[index], index);
        }
        return results.ToImmutable();

        void Add(NotesTarget target, NotesSearchKind kind, string value, int? item = null, int? page = null, TimeSpan? time = null)
        {
            if (results.Count >= limit || value.IndexOf(query, StringComparison.OrdinalIgnoreCase) is not (>= 0 and var offset)) return;
            int start = Math.Max(0, offset - 28);
            int end = Math.Min(value.Length, Math.Max(offset + query.Length + 40, start + 90));
            if (start > 0 && char.IsLowSurrogate(value[start])) start--;
            if (end < value.Length && end > 0 && char.IsHighSurrogate(value[end - 1])) end++;
            string excerpt = (start == 0 ? "" : "…") + value[start..end].ReplaceLineEndings(" ") + (end == value.Length ? "" : "…");
            results.Add(new(target, kind, excerpt, offset, item, page, time));
        }
    }

    /// <summary>Exports editable plain text with list, task and tabular markers suitable for pasting into other editors.</summary>
    public static string ExportPageText(NotesSnapshot snapshot, Guid pageId)
    {
        var page = RequirePage(snapshot, pageId);
        var builder = new StringBuilder(page.Title);
        foreach (var item in snapshot.Objects.Where(item => item.PageId == pageId).OrderBy(item => item.Bounds.Y).ThenBy(item => item.Bounds.X))
        {
            builder.AppendLine().AppendLine();
            switch (item.Content)
            {
                case NotesText text:
                    AppendBlocks(builder, snapshot, text.Blocks);
                    break;
                case NotesTable table:
                    foreach (var row in table.Rows) builder.AppendLine(string.Join('\t', row.Select(value => value.ReplaceLineEndings(" "))));
                    break;
                case NotesImage image: builder.Append(image.Caption); break;
                case NotesAttachment attachment: builder.Append(snapshot.Assets.First(asset => asset.Id == attachment.AssetId).FileName); break;
            }
        }
        return builder.ToString().TrimEnd();
    }

    private static void AppendBlocks(StringBuilder builder, NotesSnapshot snapshot, ImmutableArray<NotesBlock> blocks)
    {
        int ordinal = 0;
        foreach (var block in blocks)
        {
            if (block.Kind != NotesBlockKind.Numbered) ordinal = 0;
            builder.Append(block.Kind switch
            {
                NotesBlockKind.Heading => "# ", NotesBlockKind.Bullet => "- ",
                NotesBlockKind.Numbered => $"{++ordinal}. ", NotesBlockKind.Task => block.Checked ? "- [x] " : "- [ ] ",
                NotesBlockKind.Code => "```" + Environment.NewLine, _ => ""
            });
            builder.Append(block.Text);
            if (block.Target is { } target)
                builder.Append(ResolveTarget(snapshot, target) is null ? "（目标不可用）" : $" ({CreateLink(snapshot, target)})");
            if (block.Url is { } url) builder.Append(" (").Append(url).Append(')');
            if (block.Kind == NotesBlockKind.Code) builder.AppendLine().Append("```");
            builder.AppendLine();
        }
    }
}
