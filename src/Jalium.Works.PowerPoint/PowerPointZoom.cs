using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Inserts a slide or section zoom with a rendered thumbnail or supplied PNG/JPEG cover.</summary>
    public static async Task<EditResult> InsertZoomAsync(WorksSession session, Guid slideId, SlideZoom zoom,
        LogicalBounds? bounds = null, RasterAsset? cover = null, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edit = await PrepareInsertZoomAsync(snapshot, slideId, zoom, bounds, cover, cancellationToken).ConfigureAwait(false);
        return CommitZoom(session, snapshot, edit, cancellationToken);
    }

    internal static async Task<SetSlides> PrepareInsertZoomAsync(DocumentSnapshot snapshot, Guid slideId, SlideZoom zoom,
        LogicalBounds? bounds, RasterAsset? cover, CancellationToken cancellationToken)
    {
        var deck = RequireZoomDeck(snapshot);
        int index = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == slideId);
        var destination = ZoomDestination(deck, zoom);
        if (zoom.TargetKind == SlideZoomTargetKind.Slide && slideId == destination.Slide.Id)
            throw new ArgumentException("请选择另一张幻灯片作为目标。", nameof(zoom));
        var image = cover ?? await RenderZoomCoverAsync(snapshot, deck, destination.Slide, zoom.ShowBackground, cancellationToken).ConfigureAwait(false);
        var card = ZoomCard(bounds ?? VisualBounds(deck, image.PixelWidth, image.PixelHeight), image,
            zoom with { CustomCover = cover is not null }, destination.Label);
        var source = deck.Slides[index];
        return ZoomEdit(deck, index, source.Objects.Add(card), [image]);
    }

    /// <summary>Updates zoom settings and optionally refreshes the preview or substitutes a cover.</summary>
    public static async Task<EditResult> UpdateZoomAsync(WorksSession session, Guid slideId, Guid objectId, SlideZoom zoom,
        bool refreshCover = false, RasterAsset? cover = null, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edit = await PrepareUpdateZoomAsync(snapshot, slideId, objectId, zoom, refreshCover, cover, cancellationToken).ConfigureAwait(false);
        return CommitZoom(session, snapshot, edit, cancellationToken);
    }

    internal static async Task<SetSlides> PrepareUpdateZoomAsync(DocumentSnapshot snapshot, Guid slideId, Guid objectId, SlideZoom zoom,
        bool refreshCover, RasterAsset? cover, CancellationToken cancellationToken)
    {
        var deck = RequireZoomDeck(snapshot);
        int index = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == slideId);
        var source = deck.Slides[index];
        var item = SlideObjectTree.All(source.Objects).FirstOrDefault(shape => shape.Id == objectId);
        if (item?.ClickAction is not { Zoom: { } previous } action)
            throw new ArgumentException("选中的对象没有缩放导航。", nameof(objectId));

        var destination = ZoomDestination(deck, zoom);
        if (zoom.TargetKind == SlideZoomTargetKind.Slide && slideId == destination.Slide.Id)
            throw new ArgumentException("请选择另一张幻灯片作为目标。", nameof(zoom));
        bool automatic = cover is null && (!previous.CustomCover || refreshCover);
        if (automatic && (refreshCover || previous.TargetId != zoom.TargetId || previous.TargetKind != zoom.TargetKind ||
            previous.ShowBackground != zoom.ShowBackground))
            cover = await RenderZoomCoverAsync(snapshot, deck, destination.Slide, zoom.ShowBackground, cancellationToken).ConfigureAwait(false);
        var updated = item with { ClickAction = action with { Zoom = zoom with { CustomCover = !automatic } } };
        if (cover is not null)
            updated = updated with { AssetId = cover.Id, Visual = null, OriginalPictureAssetId = null };
        var objects = SlideObjectTree.Map(source.Objects, shape =>
        {
            if (shape.Id == objectId) return updated;
            if (shape.IsZoomSummary && shape.Group is { } group && zoom.TargetKind != SlideZoomTargetKind.Section &&
                group.Children.Any(child => child.Id == objectId))
                return shape with { IsZoomSummary = false };
            return shape;
        });
        return ZoomEdit(deck, index, objects, cover is null ? [] : [cover]);
    }

    /// <summary>Places a single selectable summary containing an ordered grid of section zooms on the specified slide.</summary>
    public static async Task<EditResult> InsertSummaryZoomAsync(WorksSession session, Guid slideId, ImmutableArray<Guid> sectionIds,
        LogicalBounds? bounds = null, uint? transitionMilliseconds = 600, bool showBackground = true,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edit = await PrepareSummaryZoomAsync(snapshot, slideId, sectionIds, bounds, transitionMilliseconds, showBackground, cancellationToken)
            .ConfigureAwait(false);
        return CommitZoom(session, snapshot, edit, cancellationToken);
    }

    internal static async Task<SetSlides> PrepareSummaryZoomAsync(DocumentSnapshot snapshot, Guid slideId, ImmutableArray<Guid> sectionIds,
        LogicalBounds? bounds, uint? transitionMilliseconds, bool showBackground, CancellationToken cancellationToken)
    {
        if (sectionIds.IsDefaultOrEmpty || sectionIds.Length > PresentationSections.MaximumSections ||
            sectionIds.Distinct().Count() != sectionIds.Length)
            throw new ArgumentException("请选择至少一个不重复的节。", nameof(sectionIds));
        var deck = RequireZoomDeck(snapshot);
        int index = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == slideId);
        var settings = sectionIds.Select(id => new SlideZoom(SlideZoomTargetKind.Section, id, true, transitionMilliseconds, showBackground)).ToArray();
        var targets = settings.Select(zoom => ZoomDestination(deck, zoom)).ToArray();
        var area = bounds ?? new(deck.Width * .09, deck.Height * .14, deck.Width * .82, deck.Height * .72);
        if (!SlideObjectTree.ValidFrame(area))
            throw new ArgumentException("摘要缩放的边界无效。", nameof(bounds));
        int columns = (int)Math.Ceiling(Math.Sqrt(targets.Length));
        int rows = (targets.Length + columns - 1) / columns;
        double spacing = Math.Min(16, Math.Min(area.Width / columns, area.Height / rows) * .1);
        double cellWidth = (area.Width - (columns - 1) * spacing) / columns;
        double cellHeight = (area.Height - (rows - 1) * spacing) / rows;
        double scale = Math.Min(cellWidth / deck.Width, cellHeight / deck.Height);
        double width = deck.Width * scale, height = deck.Height * scale;
        if (width < 1 || height < 1)
            throw new ArgumentException("摘要缩放的边界不足以容纳所有缩略图。", nameof(bounds));

        var children = ImmutableArray.CreateBuilder<SlideObject>(targets.Length);
        var assets = new Dictionary<Guid, RasterAsset>();
        long bytes = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            var (slide, label) = targets[i];
            var cover = await RenderZoomCoverAsync(snapshot, deck, slide, showBackground, cancellationToken).ConfigureAwait(false);
            if (assets.TryAdd(cover.Id, cover) && (bytes += cover.Bytes.Length) > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("摘要缩放缩略图超过演示文稿图片预算。");
            int row = i / columns, column = i % columns;
            int rowCount = Math.Min(columns, targets.Length - row * columns);
            double x = area.X + (columns - rowCount) * (cellWidth + spacing) / 2 + column * (cellWidth + spacing) + (cellWidth - width) / 2;
            double y = area.Y + row * (cellHeight + spacing) + (cellHeight - height) / 2;
            children.Add(ZoomCard(new(x, y, width, height), cover, settings[i], label));
        }

        var cards = children.MoveToImmutable();
        var frame = SlideObjectTree.Frame(cards);
        var summary = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, frame, AlternateText: "节缩放摘要")
        {
            IsZoomSummary = true,
            Group = new SlideObjectGroup("节缩放摘要", frame, cards)
        };
        return ZoomEdit(deck, index, deck.Slides[index].Objects.Add(summary), [.. assets.Values]);
    }

    private static PresentationDocument RequireZoomDeck(DocumentSnapshot snapshot) =>
        snapshot.Document as PresentationDocument ?? throw new ArgumentException("当前文档不是演示文稿。");

    private static (Slide Slide, string Label) ZoomDestination(PresentationDocument deck, SlideZoom zoom)
    {
        ArgumentNullException.ThrowIfNull(zoom);
        if (!zoom.IsValid) throw new ArgumentException("缩放导航目标无效。", nameof(zoom));
        var members = PresentationZooms.VisibleMembers(deck, zoom);
        var target = members.FirstOrDefault();
        var slide = target == Guid.Empty ? null : deck.Slides.FirstOrDefault(item => item.Id == target);
        if (slide is null) throw new ArgumentException("缩放目标没有可展示的幻灯片。", nameof(zoom));
        string label = zoom.TargetKind == SlideZoomTargetKind.Section
            ? deck.Sections.First(section => section.Id == zoom.TargetId).Name : slide.Label;
        return (slide, label);
    }

    private static SlideObject ZoomCard(LogicalBounds bounds, RasterAsset image, SlideZoom zoom, string label)
    {
        var caption = new StringBuilder(Math.Min(255, label.Length));
        foreach (var rune in label.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || rune.Value is 0xfffe or 0xffff) continue;
            if (caption.Length + rune.Utf16SequenceLength > 255) break;
            caption.Append(rune.ToString());
        }
        string tip = caption.ToString();
        return new(Guid.NewGuid(), SlideObjectKind.Image, bounds, AssetId: image.Id, AlternateText: tip)
        {
            ClickAction = new(SlideActionKind.Zoom, ScreenTip: tip.Length == 0 ? null : tip) { Zoom = zoom }
        };
    }

    private static async Task<RasterAsset> RenderZoomCoverAsync(DocumentSnapshot snapshot, PresentationDocument deck, Slide target,
        bool showBackground, CancellationToken cancellationToken)
    {
        var preview = deck with
        {
            Slides = [target with { Hidden = false }], Sections = [], CustomShows = [], DefaultCustomShowId = null, CommentThreads = []
        };
        double dpi = Math.Clamp(512 * 72 / Math.Max(deck.Width, deck.Height), 36, 144);
        using var buffer = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot with { Document = preview }, buffer,
            new(Dpi: dpi, Background: showBackground ? PngBackground.Document : PngBackground.Transparent),
            cancellationToken).ConfigureAwait(false);
        return RasterAsset.Read(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    private static SetSlides ZoomEdit(PresentationDocument deck, int index, ImmutableArray<SlideObject> objects,
        ImmutableArray<RasterAsset> assets) => new(deck.Slides.SetItem(index, deck.Slides[index] with { Objects = objects }), assets);

    private static EditResult CommitZoom(WorksSession session, DocumentSnapshot snapshot, SetSlides edit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "powerpoint.zoom", [edit]));
    }
}
