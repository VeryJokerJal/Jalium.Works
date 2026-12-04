using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<DocumentChangeKind>))]
public enum DocumentChangeKind { Added, Removed, Modified, Moved }

[JsonConverter(typeof(JsonStringEnumConverter<DocumentChangeTarget>))]
public enum DocumentChangeTarget { Document, Paragraph, Sheet, Cell, Slide, SlideObject, EmbeddedAsset, Artifact }

public sealed record DocumentChange(DocumentChangeKind Kind, DocumentChangeTarget Target, string Location,
    string? Before, string? After, string? Detail = null, Guid? ItemId = null, Guid? ContainerId = null, CellAddress? Address = null);

public sealed record DocumentComparison(int Added, int Removed, int Modified, int Moved, ImmutableArray<DocumentChange> Changes)
{
    public int TotalChanges => Added + Removed + Modified + Moved;
    public bool DetailsTruncated => Changes.Length < TotalChanges;
    internal static DocumentComparison Empty { get; } = new(0, 0, 0, 0, []);
}

/// <summary>Compares native document structure using stable item identities. Detailed rows are bounded independently of the counts.</summary>
public static class WorksDocumentComparison
{
    public const int MaximumDetails = 160;

    internal static DocumentComparison DifferentArtifact { get; } = new(0, 0, 1, 0,
        [new(DocumentChangeKind.Modified, DocumentChangeTarget.Artifact, "版本文件", null, null, "文件字节有变化")]);

    /// <summary>Compare paragraphs, worksheet cells, slide objects and document structure without rendering either document.</summary>
    public static DocumentComparison Compare(OfficeDocument before, OfficeDocument after, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        cancellationToken.ThrowIfCancellationRequested();
        if (before.Kind != after.Kind) throw new ArgumentException("请选择相同类型的文档版本。", nameof(after));
        if (ReferenceEquals(before, after)) return DocumentComparison.Empty;
        var changes = new ChangeList(cancellationToken);
        switch (before, after)
        {
            case (TextDocument left, TextDocument right):
                CompareText(left, right, changes);
                break;
            case (WorkbookDocument left, WorkbookDocument right):
                CompareWorkbook(left, right, changes);
                break;
            case (PresentationDocument left, PresentationDocument right):
                ComparePresentation(left, right, changes);
                break;
            case (PdfDocument left, PdfDocument right):
                return left.Bytes.AsSpan().SequenceEqual(right.Bytes.AsSpan()) ? DocumentComparison.Empty : DifferentArtifact;
            default:
                throw new ArgumentException("此文档类型不支持版本比较。", nameof(after));
        }
        return changes.Result();
    }

    private static void CompareText(TextDocument before, TextDocument after, ChangeList changes)
    {
        changes.Items(before.Paragraphs, after.Paragraphs, DocumentChangeTarget.Paragraph, item => item.Id,
            (_, index) => $"第 {index + 1} 段", item => Excerpt(item.Text),
            (left, right, location) =>
            {
                if (Equal(left, right)) return;
                string oldText = left.Text, newText = right.Text;
                int focus = DifferenceOffset(oldText, newText);
                changes.Add(DocumentChangeKind.Modified, DocumentChangeTarget.Paragraph, location,
                    Excerpt(oldText, focus), Excerpt(newText, focus), oldText == newText ? "段落格式或属性有变化" : null, left.Id);
            });
        if (!Equal(before with { Id = Guid.Empty, Paragraphs = [], Assets = ImmutableDictionary<Guid, RasterAsset>.Empty },
                after with { Id = Guid.Empty, Paragraphs = [], Assets = ImmutableDictionary<Guid, RasterAsset>.Empty }))
            changes.Structure("文档设置", "页面、样式、表格结构或审阅信息有变化");
        if (!SameAssets(before.Assets, after.Assets, asset => asset.Bytes, changes.Token))
            changes.Assets("文档中的嵌入图片有变化");
    }

    private static void CompareWorkbook(WorkbookDocument before, WorkbookDocument after, ChangeList changes)
    {
        changes.Items(before.Sheets, after.Sheets, DocumentChangeTarget.Sheet, item => item.Id,
            (item, _) => Excerpt(item.Name), item => Excerpt(item.Name), CompareSheet);
        if (!Equal(WorkbookSettings(before), WorkbookSettings(after)))
            changes.Structure("工作簿设置", "工作簿样式、定义名称或其他全局设置有变化");

        void CompareSheet(Worksheet left, Worksheet right, string location)
        {
            if (!Equal(left with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty, Viewport = null, AutomaticRowHeights = null },
                    right with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty, Viewport = null, AutomaticRowHeights = null }))
                changes.Add(DocumentChangeKind.Modified, DocumentChangeTarget.Sheet, location,
                    Excerpt(left.Name), Excerpt(right.Name), left.Name == right.Name ? "工作表结构、格式或设置有变化" : "工作表名称有变化", right.Id);

            var addresses = left.Cells.Keys.Concat(right.Cells.Keys.Where(address => !left.Cells.ContainsKey(address))).Order();
            foreach (var address in addresses)
            {
                changes.Token.ThrowIfCancellationRequested();
                var oldCell = left.Cells.GetValueOrDefault(address);
                var newCell = right.Cells.GetValueOrDefault(address);
                if (oldCell == newCell || oldCell is not null && newCell is not null &&
                    Equal(oldCell with { ImportedCache = null, ImportedCacheKind = null },
                        newCell with { ImportedCache = null, ImportedCacheKind = null }))
                    continue;

                var kind = oldCell is null ? DocumentChangeKind.Added : newCell is null ? DocumentChangeKind.Removed : DocumentChangeKind.Modified;
                int focus = DifferenceOffset(oldCell?.Input, newCell?.Input);
                string? detail = kind == DocumentChangeKind.Modified && oldCell?.Input == newCell?.Input
                    ? "单元格格式或数据类型有变化" : null;
                changes.Add(kind, DocumentChangeTarget.Cell, $"{location}!{address}", CellText(oldCell, focus), CellText(newCell, focus),
                    detail, containerId: right.Id, address: address);
            }
        }
    }

    private static WorkbookDocument WorkbookSettings(WorkbookDocument document) => document with
    {
        Id = Guid.Empty, Sheets = [], Coordinates = null, TabSelection = null, PrimaryWindowId = Guid.Empty,
        PrimaryWindowBounds = null, PrimaryWindowVisibility = default, AdditionalWindows = []
    };

    private static string? CellText(Cell? cell, int focus) => cell is null ? null : Excerpt(cell.Input, focus);

    private static void ComparePresentation(PresentationDocument before, PresentationDocument after, ChangeList changes)
    {
        changes.Items(before.Slides, after.Slides, DocumentChangeTarget.Slide, item => item.Id,
            (_, index) => $"第 {index + 1} 张幻灯片", item => Excerpt(item.Label), CompareSlide);
        if (!Equal(PresentationSettings(before), PresentationSettings(after)))
            changes.Structure("演示文稿设置", "页面尺寸、母版、分节或审阅信息有变化");
        if (!SameAssets(before.Assets, after.Assets, asset => asset.Bytes, changes.Token) ||
            !SameAssets(before.MediaAssets, after.MediaAssets, asset => asset.Bytes, changes.Token) ||
            !SameAssets(before.VisualAssets, after.VisualAssets, asset => asset.Bytes, changes.Token))
            changes.Assets("演示文稿中的嵌入图片、影音或图形有变化");

        void CompareSlide(Slide left, Slide right, string location)
        {
            if (!Equal(left with { Objects = [] }, right with { Objects = [] }))
                changes.Add(DocumentChangeKind.Modified, DocumentChangeTarget.Slide, location, Notes(left), Notes(right),
                    "幻灯片背景、备注或放映设置有变化", right.Id);

            var original = SlideObjects(left.Objects).ToImmutableArray();
            var revised = SlideObjects(right.Objects).ToImmutableArray();
            changes.Items(original, revised, DocumentChangeTarget.SlideObject, item => item.Object.Id,
                (_, index) => $"{location} · 对象 {index + 1}", item => ObjectText(item.Object),
                (oldItem, newItem, objectLocation) => CompareObject(oldItem.Object, newItem.Object, objectLocation),
                right.Id, item => item.Parent);

            void CompareObject(SlideObject oldObject, SlideObject newObject, string objectLocation)
            {
                if (Equal(WithoutChildren(oldObject), WithoutChildren(newObject))) return;
                bool content = oldObject.Text != newObject.Text;
                bool geometry = oldObject.Bounds != newObject.Bounds || oldObject.Rotation != newObject.Rotation;
                int focus = DifferenceOffset(oldObject.Text, newObject.Text);
                string detail = content && geometry ? "对象文字和位置有变化" : content ? "对象文字有变化" :
                    geometry ? "对象位置、尺寸或旋转有变化" : "对象格式、内容或属性有变化";
                changes.Add(DocumentChangeKind.Modified, DocumentChangeTarget.SlideObject, objectLocation,
                    geometry && !content ? Geometry(oldObject) : ObjectText(oldObject, focus),
                    geometry && !content ? Geometry(newObject) : ObjectText(newObject, focus),
                    detail, newObject.Id, right.Id);
            }
        }
    }

    private static PresentationDocument PresentationSettings(PresentationDocument document) => document with
    {
        Id = Guid.Empty, Slides = [], ViewSettings = null, Assets = ImmutableDictionary<Guid, RasterAsset>.Empty,
        MediaAssets = ImmutableDictionary<Guid, SlideMediaAsset>.Empty, VisualAssets = ImmutableDictionary<Guid, SlideVisualAsset>.Empty
    };

    private static IEnumerable<(SlideObject Object, Guid? Parent)> SlideObjects(ImmutableArray<SlideObject> objects, Guid? parent = null, int depth = 0)
    {
        if (depth > SlideObjectTree.MaximumDepth) throw new InvalidDataException("幻灯片对象的组合嵌套超出支持范围。");
        foreach (var item in objects)
        {
            yield return (item, parent);
            if (item.Group is { } group)
                foreach (var child in SlideObjects(group.Children, item.Id, depth + 1))
                    yield return child;
        }
    }

    // Group children are already compared at their own stable object IDs.
    private static SlideObject WithoutChildren(SlideObject item) => item.Group is { Children.Length: > 0 } group
        ? item with { Group = group with { Children = [] } } : item;

    private static string Notes(Slide slide) => Excerpt(string.IsNullOrWhiteSpace(slide.Notes) ? slide.Label : slide.Notes);

    private static string ObjectText(SlideObject item) => ObjectText(item, 0);
    private static string ObjectText(SlideObject item, int focus) => string.IsNullOrWhiteSpace(item.Text)
        ? Excerpt(item.Chart?.Title ?? item.Media?.Name ?? item.Group?.Name ?? Geometry(item))
        : Excerpt(item.Text, focus);

    private static string Geometry(SlideObject item) => FormattableString.Invariant(
        $"位置 {item.Bounds.X:0.##}, {item.Bounds.Y:0.##} · {item.Bounds.Width:0.##} × {item.Bounds.Height:0.##} · {item.Rotation:0.##}°");

    private static bool SameAssets<T>(ImmutableDictionary<Guid, T> before, ImmutableDictionary<Guid, T> after,
        Func<T, ImmutableArray<byte>> bytes, CancellationToken token)
    {
        if (ReferenceEquals(before, after)) return true;
        if (before.Count != after.Count) return false;
        foreach (var (id, asset) in before)
        {
            token.ThrowIfCancellationRequested();
            if (!after.TryGetValue(id, out var replacement) ||
                !bytes(asset).AsSpan().SequenceEqual(bytes(replacement).AsSpan()))
                return false;
        }
        return true;
    }

    private static bool Equal<T>(T before, T after) where T : class
    {
        if (EqualityComparer<T>.Default.Equals(before, after)) return true;
        // Store metadata already captures the engine's immutable collections and format-specific converters.
        var shape = (JsonTypeInfo<T>)DocumentJson.Default.GetTypeInfo(typeof(T))!;
        return JsonElement.DeepEquals(JsonSerializer.SerializeToElement(before, shape), JsonSerializer.SerializeToElement(after, shape));
    }

    private static int DifferenceOffset(string? before, string? after)
    {
        if (before is null || after is null || before == after) return 0;
        int index = 0;
        while (index < before.Length && index < after.Length && before[index] == after[index]) index++;
        return index;
    }

    private static string Excerpt(string value, int focus = 0)
    {
        int start = Math.Max(0, Math.Min(focus, value.Length) - 32);
        if (start > 0 && char.IsLowSurrogate(value[start])) start--;
        int end = Math.Min(value.Length, start + 112);
        if (end < value.Length && char.IsHighSurrogate(value[end - 1])) end--;
        string excerpt = new(value[start..end].Select(character => char.IsControl(character) ? ' ' : character).ToArray());
        if (string.IsNullOrWhiteSpace(excerpt)) excerpt = "空白";
        return (start > 0 ? "…" : "") + excerpt + (end < value.Length ? "…" : "");
    }

    private sealed class ChangeList(CancellationToken token)
    {
        private readonly int[] _counts = new int[4];
        private readonly ImmutableArray<DocumentChange>.Builder _details = ImmutableArray.CreateBuilder<DocumentChange>();
        internal CancellationToken Token { get; } = token;

        internal void Add(DocumentChangeKind kind, DocumentChangeTarget target, string location, string? before, string? after,
            string? detail = null, Guid? id = null, Guid? containerId = null, CellAddress? address = null)
        {
            _counts[(int)kind]++;
            if (_details.Count < MaximumDetails)
                _details.Add(new(kind, target, location, before, after, detail, id, containerId, address));
        }

        internal void Structure(string location, string detail)
            => Add(DocumentChangeKind.Modified, DocumentChangeTarget.Document, location, null, null, detail);

        internal void Assets(string detail)
            => Add(DocumentChangeKind.Modified, DocumentChangeTarget.EmbeddedAsset, "嵌入资源", null, null, detail);

        internal DocumentComparison Result() => new(_counts[0], _counts[1], _counts[2], _counts[3], _details.ToImmutable());

        internal void Items<T>(ImmutableArray<T> before, ImmutableArray<T> after, DocumentChangeTarget target, Func<T, Guid> id,
            Func<T, int, string> location, Func<T, string> preview, Action<T, T, string> compare,
            Guid? containerId = null, Func<T, Guid?>? parent = null)
        {
            var afterIds = after.Select(id).ToHashSet();
            var matching = new Dictionary<Guid, (T Item, int Index, int Rank)>(Math.Min(before.Length, after.Length));
            for (int index = 0; index < before.Length; index++)
            {
                Token.ThrowIfCancellationRequested();
                var item = before[index];
                Guid key = id(item);
                if (afterIds.Contains(key)) matching.Add(key, (item, index, matching.Count));
                else Add(DocumentChangeKind.Removed, target, location(item, index), preview(item), null, id: key, containerId: containerId);
            }
            int rank = 0;
            for (int index = 0; index < after.Length; index++)
            {
                Token.ThrowIfCancellationRequested();
                var item = after[index];
                Guid key = id(item);
                string destination = location(item, index);
                if (!matching.TryGetValue(key, out var prior))
                {
                    Add(DocumentChangeKind.Added, target, destination, null, preview(item), id: key, containerId: containerId);
                    continue;
                }

                bool changedGroup = parent is not null && parent(prior.Item) != parent(item);
                if (prior.Rank != rank || changedGroup)
                    Add(DocumentChangeKind.Moved, target, destination, $"原顺序 {prior.Index + 1}", $"新顺序 {index + 1}",
                        changedGroup ? "对象所属组合有变化" : null, key, containerId);
                rank++;
                compare(prior.Item, item, destination);
            }
        }
    }
}
