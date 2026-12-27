using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationPackageLayout(string MainPart, ImmutableDictionary<Guid, PresentationSourceSlide> Slides,
    PresentationSlideOrderSource SlideOrder, PresentationSlideInsertionSource Insertion, PresentationReviewSource Review);

internal sealed record PresentationSourceSlide(string Part, string? NotesPart, PresentationTextSource? Notes,
    ImmutableDictionary<Guid, PresentationSourceShape> Shapes)
{
    internal int? ShapeAppendIndex { get; init; }
    internal string? LayoutPart { get; init; }
    internal string? CopyDependency { get; init; }
    internal bool NativeNotesReadable { get; init; }
    internal bool CopyableComments { get; init; }
}

internal sealed record PresentationSourceShape(uint NativeId, bool LocalTransform, PresentationTextSource? Text,
    ImmutableArray<PresentationTextSource?> Cells, bool CustomShowActionEditable)
{
    internal bool ConnectorEditable { get; init; }
    internal bool EffectsEditable { get; init; }
    internal bool NativeConnectionSites { get; init; }
    internal OfficeChartPackageSource? ChartSource { get; init; }
    internal bool NativeDiagram { get; init; }
    internal PresentationDiagramSource? DiagramSource { get; init; }
}

internal sealed record PresentationTextSource(ImmutableArray<int> BlockedParagraphs, bool CanResize)
{
    internal bool TryEdit(ImmutableArray<string> before, ImmutableArray<string> after, out PresentationTextEdit? edit)
    {
        edit = null;
        if (before.SequenceEqual(after)) return true;
        if (before.Length != after.Length && !CanResize) return false;
        for (int index = 0; index < after.Length; index++)
        {
            if (index < before.Length && before[index] == after[index]) continue;
            if (after[index].Contains('\n') || after[index].Contains('\r') || BlockedParagraphs.Contains(index))
                return false;
        }
        edit = new(before, after);
        return true;
    }
}

internal sealed record PresentationTextEdit(ImmutableArray<string> Before, ImmutableArray<string> After)
{
    internal static ImmutableArray<string> Paragraphs(string text) => [.. text.ReplaceLineEndings("\n").Split('\n')];

    internal static ImmutableArray<string> Paragraphs(SlideObject shape) => Paragraphs(shape.Text, shape.RichText);

    internal static ImmutableArray<string> Paragraphs(string text, SlideRichText? rich) => rich is not null
        ? [.. rich.Paragraphs.Select(paragraph => paragraph.PlainText)] : Paragraphs(text);
}

internal sealed record PresentationCellEdit(int Row, int Column, PresentationTextEdit Text);

internal sealed record PresentationShapeTransform(SlideObject Before, SlideObject After);

internal sealed record PresentationCustomShowActionEdit(SlideAction? Action);

internal sealed record PresentationConnectorReference(uint NativeId, int Site);

internal sealed record PresentationConnectorEdit(SlideConnector Before, SlideConnector After,
    PresentationConnectorReference? Start, PresentationConnectorReference? End);

internal sealed record PresentationEffectsEdit(SlideShapeEffects? Value);

internal sealed record PresentationShapeEdit(uint NativeId, PresentationTextEdit? Text,
    ImmutableArray<PresentationCellEdit> Cells, PresentationShapeTransform? Position, string? AlternativeText,
    PresentationCustomShowActionEdit? CustomShowAction, SlideObject? Name, bool? Hidden, PresentationConnectorEdit? Connector)
{
    internal OfficeChartPackageEdit? Chart { get; init; }
    internal PresentationEffectsEdit? Effects { get; init; }
    internal PresentationDiagramEdit? Diagram { get; init; }
    internal bool ChangesSlide => Text is not null || !Cells.IsEmpty || Position is not null || AlternativeText is not null ||
        CustomShowAction is not null || Name is not null || Hidden.HasValue || Connector is not null || Effects is not null;
}

internal sealed record PresentationSlideEdit(Guid SlideId, int SlideIndex, string Part, string? NotesPart, PresentationTextEdit? Notes,
    bool? Hidden, ImmutableArray<PresentationShapeEdit> Shapes, ImmutableArray<SlideObject> ShapeAppends);

internal sealed record PresentationHandoutEdit(string MainPart, PresentationPrintMaster Before, PresentationPrintMaster After);

internal sealed record PresentationShowEdit(string MainPart, ImmutableArray<Guid> Slides, ImmutableArray<PresentationCustomShow> Before,
    ImmutableArray<PresentationCustomShow> After, Guid? DefaultShowId, bool DefaultChanged);

internal sealed record PresentationPackageEdit(ImmutableArray<PresentationSlideEdit> Slides, PresentationHandoutEdit? Handout,
    PresentationShowEdit? Shows, PresentationSlideOrderEdit? SlideOrder, PresentationSlideRemoval? Removal, PresentationSlideInsertion? Insertion,
    PresentationReviewEdit? Review)
{
    internal static PresentationPackageEdit? ForChanges(PresentationDocument before, PresentationDocument after,
        PresentationPackageLayout layout, out CompatibilityNotice? blocked)
    {
        blocked = null;
        PresentationHandoutEdit? handout = null;
        if (before.HandoutMaster != after.HandoutMaster)
        {
            var original = before.HandoutMaster ?? new();
            if (after.HandoutMaster is not { } proposed || proposed with
                {
                    Background = original.Background, Header = original.Header, Footer = original.Footer,
                    Date = original.Date, PageNumber = original.PageNumber
                } != original)
            {
                blocked = Unsupported(layout.MainPart, "讲义母版装饰或其结构发生了变化。");
                return null;
            }
            handout = new(layout.MainPart, original, proposed);
        }

        bool defaultChanged = before.DefaultCustomShowId != after.DefaultCustomShowId;
        bool showsChanged = defaultChanged || !PresentationCustomShows.Equal(before.CustomShows, after.CustomShows);
        var previousSlides = before.Slides.ToDictionary(slide => slide.Id);
        var remaining = after.Slides.Select(slide => slide.Id).ToHashSet();
        var removed = before.Slides.Where(slide => !remaining.Contains(slide.Id)).Select(slide => slide.Id).ToImmutableHashSet();
        var removal = PresentationSlideRemoval.Create(removed, layout, showsChanged, out blocked);
        if (blocked is not null) return null;
        var insertion = PresentationSlideInsertion.Create(before, after, layout, removed, removal, out blocked);
        if (blocked is not null) return null;
        var review = PresentationReviewEdit.Create(before, after, layout, insertion, out blocked);
        if (blocked is not null) return null;
        if (after with { HandoutMaster = before.HandoutMaster, Slides = before.Slides,
                Sections = before.Sections, Assets = before.Assets, MediaAssets = before.MediaAssets, VisualAssets = before.VisualAssets,
                CommentThreads = before.CommentThreads,
                CustomShows = before.CustomShows, DefaultCustomShowId = before.DefaultCustomShowId } != before ||
            !KeepsAssets(before.Assets, after.Assets) || !KeepsAssets(before.MediaAssets, after.MediaAssets) ||
            !KeepsAssets(before.VisualAssets, after.VisualAssets))
        {
            blocked = Unsupported(layout.MainPart, "演示文稿结构或资源发生了变化。");
            return null;
        }

        var slideOrder = PresentationSlideOrderEdit.Create(before, after, layout, defaultChanged, removal, out blocked);
        if (blocked is not null) return null;

        var edits = ImmutableArray.CreateBuilder<PresentationSlideEdit>();
        for (int index = 0; index < after.Slides.Length; index++)
        {
            var current = after.Slides[index];
            if (!previousSlides.TryGetValue(current.Id, out var previous)) continue;
            if (ReferenceEquals(previous, current)) continue;
            if (!layout.Slides.TryGetValue(previous.Id, out var source)) return null;
            if (current with { Objects = previous.Objects, Notes = previous.Notes, Hidden = previous.Hidden } != previous)
            {
                blocked = Unsupported(source.Part, "幻灯片结构、母版引用或动画发生了变化。");
                return null;
            }

            PresentationTextEdit? notes = null;
            if (previous.Notes != current.Notes && (source.Notes is null ||
                !source.Notes.TryEdit(PresentationTextEdit.Paragraphs(previous.Notes), PresentationTextEdit.Paragraphs(current.Notes), out notes)))
            {
                blocked = Unsupported(source.NotesPart ?? source.Part, "讲者备注包含无法在原部件中定位的段落或字段。");
                return null;
            }

            var shapes = ImmutableArray.CreateBuilder<PresentationShapeEdit>();
            var revised = current.Objects;
            var appends = ImmutableArray<SlideObject>.Empty;
            if (revised.Length > previous.Objects.Length)
            {
                appends = revised.Slice(previous.Objects.Length, revised.Length - previous.Objects.Length);
                var added = SlideObjectTree.All(appends).ToArray();
                if (source.ShapeAppendIndex is not { } start || start + added.Length > SlideObjectTree.MaximumObjects ||
                    added.Any(shape => !CanAppendShape(shape)))
                {
                    blocked = Unsupported(source.Part, "新增对象、扩展或资源关系超出原幻灯片可追加的范围。");
                    return null;
                }
                revised = revised.Slice(0, previous.Objects.Length);
            }
            if (!PlanShapes(previous.Id, previous.Objects, revised, source, removed, shapes, out blocked)) return null;
            bool? hidden = previous.Hidden == current.Hidden ? null : current.Hidden;
            if (notes is not null || hidden.HasValue || shapes.Count != 0 || !appends.IsEmpty)
                edits.Add(new(previous.Id, index, source.Part, source.NotesPart, notes, hidden, shapes.ToImmutable(), appends));
        }
        var shows = insertion is not null || showsChanged || edits.Any(slide => slide.Shapes.Any(shape => shape.CustomShowAction is not null))
            ? new PresentationShowEdit(layout.MainPart, [.. before.Slides.Select(slide => slide.Id)], before.CustomShows, after.CustomShows,
                after.DefaultCustomShowId, defaultChanged) : null;
        return edits.Count == 0 && handout is null && shows is null && slideOrder is null && review is null
            ? null : new(edits.ToImmutable(), handout, shows, slideOrder, removal, insertion, review);

        bool KeepsAssets<T>(ImmutableDictionary<Guid, T> original, ImmutableDictionary<Guid, T> revised) =>
            ReferenceEquals(original, revised) || (!removed.IsEmpty || insertion is not null) &&
            (!removed.IsEmpty || original.Keys.All(revised.ContainsKey)) && revised.All(item =>
                original.TryGetValue(item.Key, out var prior) ? EqualityComparer<T>.Default.Equals(item.Value, prior) : insertion is not null);
    }

    private static bool CanAppendShape(SlideObject shape) =>
        shape.Design is null && shape.ClickAction is null && !shape.IsZoomSummary && shape.RichText?.EquationCount is not > 0 &&
        (shape.Connector is null or { Start: null, End: null }) && !SlidePictureAssets.Bullets(shape).Any() &&
        (shape.Kind switch
        {
            SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Text or SlideObjectKind.Line or
                SlideObjectKind.Group or SlideObjectKind.Table => true,
            SlideObjectKind.Chart => shape.Chart is { WorkbookLink: null },
            _ => false
        });

    internal static bool PlanShapes(Guid slideId, ImmutableArray<SlideObject> before, ImmutableArray<SlideObject> after, PresentationSourceSlide source,
        ImmutableHashSet<Guid> removed, ImmutableArray<PresentationShapeEdit>.Builder edits, out CompatibilityNotice? blocked)
    {
        blocked = null;
        if (before.Length != after.Length)
        {
            blocked = Unsupported(source.Part, "对象的增删可能影响源文件的关系或扩展。");
            return false;
        }
        for (int index = 0; index < before.Length; index++)
        {
            var previous = before[index];
            var current = after[index];
            if (ReferenceEquals(previous, current)) continue;
            if (!source.Shapes.TryGetValue(previous.Id, out var shape) ||
                !PlanShape(previous, current, shape, source.Shapes, removed, out var edit))
            {
                var location = shape is null ? source.Part : $"{source.Part}#shape-{shape.NativeId}";
                blocked = previous.Chart is { WorkbookLink: null } && current.Chart is { WorkbookLink: null } && previous.Chart != current.Chart
                    ? new CompatibilityNotice("PPT-PACKAGE-CHART", shape?.ChartSource?.Part ?? location,
                        CompatibilityImpact.PotentialLoss, "图表的源样式、数据区域或关系超出可原位保存的范围。可将编辑后的图表另存为兼容副本。")
                        { Targets = [new(slideId, previous.Id)] }
                    : shape is { NativeDiagram: true }
                        ? new CompatibilityNotice("PPT-PACKAGE-DIAGRAM", shape.DiagramSource?.Part ?? location,
                            CompatibilityImpact.PotentialLoss, "此修改无法同步保留原始 SmartArt 的布局或绘图缓存。可另存为带节点关系的可编辑组合。")
                            { Targets = [new(slideId, previous.Id)] }
                        : Unsupported(location, "此对象的修改超出原部件可保留的编辑范围。");
                return false;
            }
            if (edit is not null) edits.Add(edit);
            if (!shape.NativeDiagram && previous.Group is { } oldGroup && current.Group is { } newGroup &&
                !PlanShapes(slideId, oldGroup.Children, newGroup.Children, source, removed, edits, out blocked))
                return false;
        }
        return true;
    }

    private static bool PlanShape(SlideObject before, SlideObject after, PresentationSourceShape source,
        ImmutableDictionary<Guid, PresentationSourceShape> nativeShapes, ImmutableHashSet<Guid> removed, out PresentationShapeEdit? edit)
    {
        edit = null;
        var group = after.Group is { } updatedGroup && before.Group is { } originalGroup
            ? updatedGroup with { Children = originalGroup.Children, Name = originalGroup.Name } : after.Group;
        PresentationDiagramEdit? diagramEdit = null;
        if (source.NativeDiagram && before.Group is { } originalDiagram)
        {
            if (after.Group is not { } updatedDiagram) return false;
            if (updatedDiagram with { Name = originalDiagram.Name } != originalDiagram &&
                (source.DiagramSource is null || !source.DiagramSource.Plan(before, after, out diagramEdit))) return false;
            group = originalDiagram;
        }
        OfficeChartPackageEdit? chartEdit = null;
        if (before.Chart != after.Chart)
        {
            if (before.Chart is not { } original || after.Chart is not { } updated ||
                (chartEdit = source.ChartSource?.Plan(before.Id, original, updated)) is null) return false;
        }
        PresentationEffectsEdit? effects = null;
        if (after.Effects != before.Effects)
        {
            if (!source.EffectsEditable || after.Effects?.RequiresSourcePackage == true) return false;
            effects = new(after.Effects);
        }
        if (after with { Text = before.Text, RichText = before.RichText, Table = before.Table, Group = group, Chart = before.Chart,
                Effects = before.Effects,
                Bounds = before.Bounds, Rotation = before.Rotation, FlipHorizontal = before.FlipHorizontal,
                FlipVertical = before.FlipVertical, AlternateText = before.AlternateText, ClickAction = before.ClickAction,
                Name = before.Name, MorphKey = before.MorphKey, Hidden = before.Hidden, Connector = before.Connector } != before)
            return false;

        PresentationTextEdit? text = null;
        if (before.Text != after.Text || before.RichText != after.RichText)
        {
            if (source.Text is null || !SameTextFormatting(before, after) ||
                !source.Text.TryEdit(PresentationTextEdit.Paragraphs(before), PresentationTextEdit.Paragraphs(after), out text))
                return false;
        }

        var cells = ImmutableArray<PresentationCellEdit>.Empty;
        if (before.Table != after.Table && !PlanCells(before.Table, after.Table, source.Cells, out cells))
            return false;
        bool moved = before.Bounds != after.Bounds || before.Rotation != after.Rotation ||
            before.FlipHorizontal != after.FlipHorizontal || before.FlipVertical != after.FlipVertical;
        if (moved && (!source.LocalTransform || before.Table is not null &&
            (before.Bounds.Width != after.Bounds.Width || before.Bounds.Height != after.Bounds.Height)))
            return false;
        string? description = before.AlternateText == after.AlternateText ? null : after.AlternateText;
        PresentationCustomShowActionEdit? action = null;
        // A removed slide's native links are cleaned up alongside its relationships.
        if (before.ClickAction != after.ClickAction && !(after.ClickAction is null &&
            before.ClickAction is { Kind: SlideActionKind.Slide, TargetSlideId: { } target } && removed.Contains(target)))
        {
            if (!source.CustomShowActionEditable || before.ClickAction is { Kind: not SlideActionKind.CustomShow } ||
                after.ClickAction is { Kind: not SlideActionKind.CustomShow }) return false;
            action = new(after.ClickAction);
        }
        PresentationConnectorEdit? connector = null;
        if (before.Connector != after.Connector)
        {
            if (!source.ConnectorEditable || before.Connector is not { } oldConnector || after.Connector is not { } newConnector ||
                !TryReference(oldConnector.Start, newConnector.Start, out var start) ||
                !TryReference(oldConnector.End, newConnector.End, out var end)) return false;
            connector = new(oldConnector, newConnector, start, end);
        }
        var name = SlideObjectSelection.ExplicitName(before) != SlideObjectSelection.ExplicitName(after) ||
            before.MorphKey != after.MorphKey ? after : null;
        bool? hidden = before.Hidden != after.Hidden ? after.Hidden : null;
        if (text is not null || !cells.IsEmpty || moved || description is not null || action is not null || effects is not null ||
            name is not null || hidden is not null || connector is not null || chartEdit is not null || diagramEdit is not null)
            edit = new(source.NativeId, text, cells, moved ? new(before, after) : null, description, action, name, hidden, connector)
            { Chart = chartEdit, Diagram = diagramEdit, Effects = effects };
        return true;

        bool TryReference(SlideConnectorAnchor? previous, SlideConnectorAnchor? current, out PresentationConnectorReference? reference)
        {
            reference = null;
            if (previous == current || current is null) return true;
            if (!nativeShapes.TryGetValue(current.ShapeId, out var target) || !target.NativeConnectionSites) return false;
            reference = new(target.NativeId, current.Site);
            return true;
        }
    }

    private static bool SameTextFormatting(SlideObject before, SlideObject after) =>
        SameTextFormatting(before.Text, before.RichText, after.Text, after.RichText);

    private static bool SameTextFormatting(string before, SlideRichText? previous, string after, SlideRichText? current)
    {
        if (previous is null && current is null) return true;
        previous ??= SlideRichText.FromPlainText(before);
        current ??= SlideRichText.FromPlainText(after);
        if (previous.Paragraphs.Length != current.Paragraphs.Length) return false;
        for (int index = 0; index < previous.Paragraphs.Length; index++)
        {
            var old = previous.Paragraphs[index];
            var updated = current.Paragraphs[index];
            if (updated with { Runs = old.Runs } != old) return false;
            if (!old.Runs.SequenceEqual(updated.Runs) && !old.EditText(updated.PlainText).Runs.SequenceEqual(updated.Runs))
                return false;
        }
        return true;
    }

    private static bool PlanCells(SlideTable? before, SlideTable? after, ImmutableArray<PresentationTextSource?> sources,
        out ImmutableArray<PresentationCellEdit> edits)
    {
        edits = [];
        if (before is null || after is null || after with { Rows = before.Rows } != before ||
            after.RowCount != before.RowCount || sources.Length != before.RowCount * before.ColumnCount)
            return false;
        var changes = ImmutableArray.CreateBuilder<PresentationCellEdit>();
        for (int row = 0; row < before.RowCount; row++)
        {
            var original = before.Rows[row];
            var current = after.Rows[row];
            if (current.Cells.Length != original.Cells.Length || current.Height != original.Height) return false;
            for (int column = 0; column < before.ColumnCount; column++)
            {
                var old = original.Cells[column];
                var cell = current.Cells[column];
                if (old == cell) continue;
                var source = sources[row * before.ColumnCount + column];
                if (cell with { Text = old.Text, RichText = old.RichText } != old || source is null ||
                    !SameTextFormatting(old.Text, old.RichText, cell.Text, cell.RichText) ||
                    !source.TryEdit(PresentationTextEdit.Paragraphs(old.Text, old.RichText),
                        PresentationTextEdit.Paragraphs(cell.Text, cell.RichText), out var edit))
                    return false;
                if (edit is not null) changes.Add(new(row, column, edit));
            }
        }
        edits = changes.ToImmutable();
        return true;
    }

    private static CompatibilityNotice Unsupported(string part, string reason) =>
        new("PPT-PACKAGE-DEPENDENCY", part, CompatibilityImpact.PotentialLoss,
            reason + "请保留原件并将编辑结果另存为副本。");
}
