using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>A review of an editable table paste bound to a presentation revision.</summary>
public sealed class SlideTablePastePreview
{
    internal SlideTablePastePreview(DocumentSnapshot snapshot, Slide slide, WorksTableClipboard source,
        ImmutableArray<TextPicture> pictures, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        _slide = slide;
        Source = source;
        _pictures = pictures;
        Notices = notices;
    }

    private readonly Slide _slide;
    private readonly ImmutableArray<TextPicture> _pictures;
    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public Guid SlideId => _slide.Id;
    public Guid ObjectId { get; } = Guid.NewGuid();
    public long Revision => Snapshot.Revision;
    public WorksTableClipboard Source { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal SetSlides Prepare(WorksPasteFormatting formatting, bool acceptChanges, (double X, double Y)? position = null)
    {
        if (!Enum.IsDefined(formatting)) throw new ArgumentOutOfRangeException(nameof(formatting));
        if (RequiresConfirmation && !acceptChanges) throw new InvalidOperationException("请先确认幻灯片表格粘贴预览。");
        if (position is { } point && (!double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            throw new ArgumentOutOfRangeException(nameof(position));

        var deck = (PresentationDocument)Snapshot.Document;
        if (Source.Presentation is { } original)
        {
            var item = PlacePresentationTable(deck, original, formatting, position);
            var bullets = SlidePictureAssets.Bullets(item).Select(bullet => bullet.AssetId).Distinct();
            return new(deck.Slides.Replace(_slide, _slide with { Objects = _slide.Objects.Add(item) }),
                bullets.Select(id => Source.Assets[id]).ToImmutableArray());
        }

        double imageHeight = _pictures.IsEmpty ? 0 : deck.Height * .27;
        double gap = _pictures.IsEmpty ? 0 : Math.Min(12, deck.Height * .04);
        double width = Math.Min(Source.ColumnWidths.Sum(), deck.Width * .86);
        var table = BuildTable(width, formatting == WorksPasteFormatting.KeepSource);
        double maximumHeight = deck.Height * .84 - imageHeight - gap;
        if (table.Height > maximumHeight)
            table = new SlidePageTransform(maximumHeight / table.Height, 0, 0).Resize(table);

        double totalHeight = table.Height + gap + imageHeight;
        double imageWidth = _pictures.IsEmpty ? 0 : deck.Width * .76;
        double halfWidth = Math.Max(table.Width, imageWidth) / 2;
        double centerX = Math.Clamp(position?.X ?? deck.Width / 2, halfWidth, deck.Width - halfWidth);
        double top = Math.Clamp((position?.Y ?? deck.Height / 2) - totalHeight / 2, 0, Math.Max(0, deck.Height - totalHeight));
        var bounds = new LogicalBounds(centerX - table.Width / 2, top, table.Width, table.Height);
        var objects = _slide.Objects.Add(new SlideObject(ObjectId, SlideObjectKind.Table, bounds) { Table = table });
        if (!_pictures.IsEmpty)
            objects = objects.AddRange(PlacePictures(centerX - imageWidth / 2, bounds.Y + bounds.Height + gap, imageWidth, imageHeight));
        var assets = _pictures.Select(picture => Source.Assets[picture.AssetId]).DistinctBy(asset => asset.Id).ToImmutableArray();
        return new(deck.Slides.Replace(_slide, _slide with { Objects = objects }), assets);
    }

    private SlideTable BuildTable(double width, bool preserve)
    {
        int rowCount = Source.Rows.Length, columnCount = Source.ColumnWidths.Length;
        var defaults = SlideTable.Create(rowCount, columnCount, width, rowCount * 30);
        double widthScale = width / Source.ColumnWidths.Sum();
        var widths = Source.ColumnWidths.Select(value => value * widthScale).ToImmutableArray();
        var heights = defaults.Rows.Select(row => row.Height).ToArray();
        var rows = defaults.Rows.ToBuilder();
        var vertical = new TableMergeMap(Source.VerticalMerges, rowCount, columnCount);
        var merges = ImmutableArray.CreateBuilder<SlideTableRange>();
        for (int row = 0; row < rowCount; row++)
        {
            var source = Source.Rows[row];
            var cells = rows[row].Cells.ToBuilder();
            int column = 0;
            foreach (var cell in source.Cells)
            {
                int left = column;
                column += cell.ColumnSpan;
                var verticalMerge = vertical.At(row, left);
                int bottom = verticalMerge?.Bottom ?? row;
                if (verticalMerge is { } continued && continued.Top != row) continue;
                if (bottom != row || cell.ColumnSpan > 1)
                    merges.Add(new(row, left, bottom, column - 1));
                var target = cells[left] with { Text = Normalize(cell.Text), Bold = cells[left].Bold || source.Header };
                if (preserve)
                    target = ApplySourceStyle(target, cell);
                cells[left] = target;

                double availableWidth = 0;
                for (int index = left; index < column; index++) availableWidth += widths[index];
                double fontSize = target.RichText?.Paragraphs[0].Runs.Max(run => run.Style?.PointSize ?? target.PointSize) ?? target.PointSize;
                var margins = target.Margins ?? new();
                double charactersPerLine = Math.Max(1, (availableWidth - margins.Left - margins.Right) / (fontSize * .78));
                double lines = target.Text.Split('\n').Sum(line => Math.Max(1, Math.Ceiling(line.Length / charactersPerLine)));
                double height = Math.Min(144, (lines * fontSize * 1.3 + margins.Top + margins.Bottom) / (bottom - row + 1));
                for (int index = row; index <= bottom; index++)
                    heights[index] = Math.Max(heights[index], height);
            }
            rows[row] = rows[row] with { Cells = cells.MoveToImmutable() };
        }
        for (int index = 0; index < rows.Count; index++)
            rows[index] = rows[index] with { Height = heights[index] };
        return new(widths, rows.MoveToImmutable()) { Merges = merges.ToImmutable() };
    }

    private static SlideTableCell ApplySourceStyle(SlideTableCell target, WorksTableClipboardCell source)
    {
        if (source.Style is { } style)
        {
            var margins = style.Indent is >= 1 and <= 250 ? new SlideTableMargins(Left: 7.2 + style.Indent * 3) : null;
            target = target with
            {
                Fill = style.Fill, Color = style.Color ?? target.Color, Bold = style.Bold, Italic = style.Italic,
                Font = FontName(style.FontFamily), PointSize = PointSize(style.PointSize) ?? target.PointSize, Margins = margins,
                Alignment = style.HorizontalAlignment switch
                {
                    CellHorizontalAlignment.Center => ParagraphAlignment.Center,
                    CellHorizontalAlignment.Right => ParagraphAlignment.Right,
                    CellHorizontalAlignment.Justify => ParagraphAlignment.Justify,
                    _ => ParagraphAlignment.Left
                },
                Anchor = style.VerticalAlignment switch
                {
                    CellVerticalAlignment.Center => SlideCellAnchor.Center,
                    CellVerticalAlignment.Bottom => SlideCellAnchor.Bottom,
                    _ => SlideCellAnchor.Top
                },
                Direction = style.TextRotation switch
                {
                    -90 => SlideCellDirection.Vertical,
                    90 => SlideCellDirection.VerticalReversed,
                    _ => SlideCellDirection.Horizontal
                },
                Borders = style.Borders is { } edges
                    ? new(Border(edges.Left), Border(edges.Right), Border(edges.Top), Border(edges.Bottom)) : null
            };
        }

        var underline = source.Style?.FontDetails?.Underline ?? WorksheetUnderline.None;
        if (target.Text.Length == 0 || source.RichText is null && underline == WorksheetUnderline.None)
            return target;
        var runs = ImmutableArray.CreateBuilder<SlideTextRun>();
        bool previousCarriageReturn = false;
        if (source.RichText is { } rich)
        {
            foreach (var run in rich.Runs)
            {
                string text = previousCarriageReturn && run.Text[0] == '\n' ? run.Text[1..] : run.Text;
                previousCarriageReturn = run.Text[^1] == '\r';
                if (text.Length != 0) runs.Add(new(Normalize(text), CharacterStyle(run.Style)));
            }
        }
        else runs.Add(new(target.Text, CharacterStyle(null)));
        return target.WithRichText(new([new(runs.ToImmutable())]));

        SlideRunStyle CharacterStyle(WorksheetCharacterStyle? format)
        {
            string? font = FontName(format?.FontFamily) ?? target.Font;
            return new(PointSize(format?.PointSize),
                format?.Color is { } color ? WorkbookCellPalette.Default.Resolve(color, target.Color) : null,
                format?.Bold, format?.Italic ?? target.Italic, (format?.Underline ?? underline) != WorksheetUnderline.None,
                font, font);
        }

        static string? FontName(string? value) => value is { Length: > 0 and <= 127 } && !value.Any(char.IsControl) ? value : null;
        static double? PointSize(double? size) => size is { } value && double.IsFinite(value) ? Math.Clamp(value, 1, 400) : null;
    }

    private static SlideTableBorder? Border(WorksheetCellBorder? edge) => edge is null ? null :
        new(WorkbookCellPalette.Default.Resolve(edge.Color), edge.Line switch
        {
            WorksheetBorderLine.Hair => .26,
            WorksheetBorderLine.Medium or WorksheetBorderLine.MediumDashed or WorksheetBorderLine.MediumDashDot or WorksheetBorderLine.MediumDashDotDot => 1.05,
            WorksheetBorderLine.Thick or WorksheetBorderLine.Double => 1.65,
            _ => .55
        });

    private SlideObject PlacePresentationTable(PresentationDocument deck, WorksSlideTableSource source,
        WorksPasteFormatting formatting, (double X, double Y)? position)
    {
        var table = formatting == WorksPasteFormatting.KeepSource ? source.Table : MatchDestination(source.Table);
        var (width, height) = RotatedSize(source);
        double scale = Math.Min(1, Math.Min(deck.Width / width, deck.Height / height));
        if (scale < 1)
            table = new SlidePageTransform(scale, 0, 0).Resize(table);
        double halfWidth = Math.Min(deck.Width, width * scale) / 2;
        double halfHeight = Math.Min(deck.Height, height * scale) / 2;
        double centerX = Math.Clamp(position?.X ?? deck.Width / 2, halfWidth, deck.Width - halfWidth);
        double centerY = Math.Clamp(position?.Y ?? deck.Height / 2, halfHeight, deck.Height - halfHeight);
        var bounds = new LogicalBounds(centerX - source.Width * scale / 2, centerY - source.Height * scale / 2,
            source.Width * scale, source.Height * scale);
        return new SlideObject(ObjectId, SlideObjectKind.Table, bounds, Rotation: source.Rotation,
            AlternateText: source.AlternateText) { Table = table };
    }

    internal static (double Width, double Height) RotatedSize(WorksSlideTableSource source)
    {
        double angle = source.Rotation % 360 * Math.PI / 180;
        double cos = Math.Abs(Math.Cos(angle)), sin = Math.Abs(Math.Sin(angle));
        return (source.Width * cos + source.Height * sin, source.Width * sin + source.Height * cos);
    }

    private static SlideTable MatchDestination(SlideTable source)
    {
        var defaults = SlideTable.Create(source.RowCount, source.ColumnCount, source.Width, source.Height);
        return source with
        {
            Rows = source.Rows.Select((row, index) => row with
            {
                Cells = row.Cells.Select((cell, column) => MatchCell(cell, defaults.Rows[index].Cells[column])).ToImmutableArray()
            }).ToImmutableArray()
        };

        static SlideTableCell MatchCell(SlideTableCell source, SlideTableCell target)
        {
            target = target with { Text = source.Text, Direction = source.Direction };
            if (source.RichText is not { } rich || rich.Paragraphs.All(paragraph => paragraph.Bullet == SlideBulletKind.None))
                return target;
            return target.WithRichText(new(rich.Paragraphs.Select(paragraph => paragraph with
            {
                Runs = [new SlideTextRun(paragraph.PlainText)], Alignment = null, Placeholder = null, BulletAppearance = null
            }).ToImmutableArray()));
        }
    }

    private IEnumerable<SlideObject> PlacePictures(double left, double top, double width, double height)
    {
        int columns = (int)Math.Ceiling(Math.Sqrt(_pictures.Length));
        int rows = (_pictures.Length + columns - 1) / columns;
        double slotWidth = width / columns, slotHeight = height / rows;
        for (int index = 0; index < _pictures.Length; index++)
        {
            var picture = _pictures[index];
            var frame = picture.Layout(slotWidth * .9, slotHeight * .9);
            double x = left + (index % columns + .5) * slotWidth;
            double y = top + (index / columns + .5) * slotHeight;
            yield return new SlideObject(Guid.NewGuid(), SlideObjectKind.Image,
                new(x - frame.ImageWidth / 2, y - frame.ImageHeight / 2, frame.ImageWidth, frame.ImageHeight),
                AssetId: picture.AssetId, Crop: picture.Crop, Rotation: picture.Rotation, AlternateText: picture.AlternateText)
            {
                PictureOpacity = picture.Opacity is >= 0 and <= 1 ? picture.Opacity : null
            };
        }
    }

    private static string Normalize(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

public static partial class PowerPointSdk
{
    /// <summary>Reviews a native clipboard table before inserting it into a slide.</summary>
    public static SlideTablePastePreview PreviewPasteTable(WorksSession session, Guid slideId, WorksTableClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteTable(session.GetSnapshot(revision), slideId, source);
    }

    /// <summary>Inserts the reviewed table and any associated images in one undoable revision.</summary>
    public static EditResult PasteTable(WorksSession session, SlideTablePastePreview preview, WorksPasteFormatting formatting,
        bool acceptChanges = false, (double X, double Y)? position = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "powerpoint.clipboard",
            [preview.Prepare(formatting, acceptChanges, position)]));
    }

    internal static SlideTablePastePreview PreviewPasteTable(DocumentSnapshot snapshot, Guid slideId, WorksTableClipboard source)
    {
        WorksClipboard.Validate(source);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        if (source.Rows.Length > SlideTable.MaximumRows || source.ColumnWidths.Length > SlideTable.MaximumColumns)
            throw new InvalidDataException("单个幻灯片表格最多支持 100 行和 100 列。");

        var cells = source.Rows.SelectMany(row => row.Cells);
        var pictures = cells.SelectMany(cell => cell.Pictures).ToImmutableArray();
        long tableCells = deck.Slides.SelectMany(item => SlideObjectTree.All(item.Objects)).Select(item => item.Table).OfType<SlideTable>()
            .Sum(table => (long)table.RowCount * table.ColumnCount);
        if (SlideObjectTree.All(slide.Objects).Count() + pictures.Length + 1 > SlideObjectTree.MaximumObjects ||
            tableCells + (long)source.Rows.Length * source.ColumnWidths.Length > SlideTable.MaximumDocumentCells)
            throw new InvalidDataException("粘贴后的表格或对象数量超出演示文稿预算。");
        if (source.Presentation is { } original)
        {
            var bullets = SlidePictureAssets.Bullets(original.Table).Select(bullet => bullet.AssetId).Distinct();
            DocumentValidation.AssetBudget(deck.Assets.SetItems(bullets.Select(id => KeyValuePair.Create(id, source.Assets[id]))));
            var review = source.Notices.Where(notice => notice.Code is not ("PRESENTATION-TABLE-LAYOUT" or
                "PRESENTATION-TABLE-WIDTH" or "PRESENTATION-TABLE-TYPOGRAPHY" or "PRESENTATION-TABLE-BORDER")).ToImmutableArray();
            var (width, height) = SlideTablePastePreview.RotatedSize(original);
            var placement = width > deck.Width || height > deck.Height
                ? new WorksPasteNotice("SLIDE-TABLE-FIT", "表格超出目标幻灯片，将按比例缩小表格、文字和边框。")
                : new WorksPasteNotice("SLIDE-TABLE-SIZE", "表格将保留原始尺寸、行高和列宽。");
            return new(snapshot, slide, source, pictures, review.Add(placement));
        }

        DocumentValidation.AssetBudget(deck.Assets.SetItems(pictures.Select(picture => KeyValuePair.Create(picture.AssetId, source.Assets[picture.AssetId]))));
        var notices = source.Notices.ToBuilder();
        notices.Add(new("SLIDE-TABLE-POSITION", "表格会保留列宽比例，并根据幻灯片空间计算行高和整体尺寸。"));
        if (cells.Any(HasStyleChanges))
            notices.Add(new("SLIDE-TABLE-STYLE", "部分边框线型、字符装饰或单元格文字方向会转换为幻灯片支持的样式。"));
        if (!pictures.IsEmpty)
            notices.Add(new("SLIDE-TABLE-PICTURES", $"将 {pictures.Length} 张单元格图片作为独立的可编辑对象放在表格下方。"));
        return new(snapshot, slide, source, pictures, notices.ToImmutable());
    }

    private static bool HasStyleChanges(WorksTableClipboardCell cell)
    {
        var style = cell.Style;
        var edges = style?.Borders;
        return style?.TextRotation is not (null or -90 or 0 or 90) ||
            style?.VerticalAlignment is CellVerticalAlignment.Justify or CellVerticalAlignment.Distributed ||
            style?.PatternFill is not null || style?.ShrinkToFit == true || style?.PointSize is > 400 ||
            style?.FontDetails is { } font && (font.StrikeThrough || font.Baseline != default || font.Underline is not (WorksheetUnderline.None or WorksheetUnderline.Single)) ||
            edges?.Diagonal is not null || AdaptBorder(edges?.Left) || AdaptBorder(edges?.Right) || AdaptBorder(edges?.Top) || AdaptBorder(edges?.Bottom) ||
            cell.RichText?.Runs.Any(run => run.Style is { } format && (format.StrikeThrough == true || format.Baseline is not (null or WorksheetFontBaseline.Baseline) ||
                format.PointSize is > 400 || format.Underline is not (null or WorksheetUnderline.None or WorksheetUnderline.Single))) == true;

        static bool AdaptBorder(WorksheetCellBorder? edge) =>
            edge?.Line is not (null or WorksheetBorderLine.Thin or WorksheetBorderLine.Hair or WorksheetBorderLine.Medium or WorksheetBorderLine.Thick);
    }
}
