using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>A review bound to the destination slide and presentation revision.</summary>
public sealed class SlideRichPastePreview
{
    internal SlideRichPastePreview(DocumentSnapshot snapshot, Slide slide, WorksRichClipboard source, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        _slide = slide;
        Source = source;
        Notices = notices;
    }

    private readonly Slide _slide;
    public Guid DocumentId => Snapshot.Document.Id;
    public Guid SlideId => _slide.Id;
    public long Revision => Snapshot.Revision;
    public WorksRichClipboard Source { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;
    internal DocumentSnapshot Snapshot { get; }

    internal SetSlides Prepare(WorksPasteFormatting formatting, bool acceptChanges, out ImmutableArray<Guid> ids,
        (double X, double Y)? position = null)
    {
        if (!Enum.IsDefined(formatting)) throw new ArgumentOutOfRangeException(nameof(formatting));
        if (RequiresConfirmation && !acceptChanges) throw new InvalidOperationException("请先确认幻灯片粘贴预览。");
        var deck = (PresentationDocument)Snapshot.Document;
        bool preserve = formatting == WorksPasteFormatting.KeepSource;
        double width = deck.Width * .86, height = deck.Height * .84;
        double defaultFont = Math.Clamp(deck.Height / 30, 10, 32);
        const double gap = 11;
        var shapes = new List<SlideObject>();
        var text = new List<SlideRichParagraph>();
        int runs = 0, characters = 0;
        foreach (var block in Source.Blocks)
        {
            switch (block)
            {
                case WorksRichParagraph paragraph:
                    var line = ImmutableArray.CreateBuilder<SlideTextRun>();
                    foreach (var run in paragraph.Paragraph.Runs)
                    {
                        if (run.Picture is { } picture)
                        {
                            FinishLine(beforePicture: true);
                            FinishText();
                            AddPicture(picture);
                        }
                        else if (run.Text.Length > 0)
                            line.Add(new(run.Text, preserve ? Format(run.Format, paragraph.Paragraph.Role) : null));
                    }
                    FinishLine();

                    void FinishLine(bool beforePicture = false)
                    {
                        if (line.Count == 0) return;
                        if (beforePicture && line.All(run => string.IsNullOrWhiteSpace(run.Text)))
                        {
                            line.Clear();
                            return;
                        }
                        var parts = line.ToImmutable();
                        line.Clear();
                        int count = parts.Sum(item => item.Text.Length);
                        if (text.Count >= SlideRichText.MaximumParagraphs || characters + count + text.Count > SlideRichText.MaximumCharacters ||
                            runs + parts.Length > SlideRichText.MaximumRuns)
                            FinishText();
                        characters += count;
                        runs += parts.Length;
                        text.Add(new(parts, preserve ? paragraph.Paragraph.Alignment : null));
                    }
                    break;
                case WorksRichTable table:
                    FinishText();
                    shapes.Add(MakeTable(table, width, defaultFont, preserve));
                    foreach (var picture in CellParagraphs(table).SelectMany(item => item.Runs).Select(run => run.Picture).OfType<TextPicture>())
                        AddPicture(picture);
                    break;
            }
        }
        FinishText();
        if (shapes.Count == 0 || _slide.Objects.Length + shapes.Count > 5_000)
            throw new InvalidDataException("粘贴后的对象数量超出幻灯片预算。");

        double naturalHeight = shapes.Sum(item => item.Bounds.Height) + (shapes.Count - 1) * gap;
        double scale = Math.Min(1, height / naturalHeight);
        double groupWidth = shapes.Max(item => item.Bounds.Width) * scale, groupHeight = naturalHeight * scale;
        double centerX = Math.Clamp(position?.X ?? deck.Width / 2, groupWidth / 2, deck.Width - groupWidth / 2);
        double top = Math.Clamp((position?.Y ?? deck.Height / 2) - groupHeight / 2, 0, deck.Height - groupHeight);
        var result = ImmutableArray.CreateBuilder<SlideObject>(shapes.Count);
        foreach (var shape in shapes)
        {
            double w = Math.Max(double.Epsilon, shape.Bounds.Width * scale);
            double h = Math.Max(double.Epsilon, shape.Bounds.Height * scale);
            var placed = shape with
            {
                Bounds = new(centerX - w / 2, top, w, h),
                PointSize = Math.Max(1, shape.PointSize * scale)
            };
            if (scale < 1 && shape.RichText is { } rich)
                placed = placed.WithRichText(new(rich.Paragraphs.Select(paragraph => paragraph with
                {
                    Runs = paragraph.Runs.Select(run => run.Style is { PointSize: { } size } style
                        ? run with { Style = style with { PointSize = Math.Max(1, size * scale) } } : run).ToImmutableArray()
                }).ToImmutableArray()));
            if (scale < 1 && shape.Table is { } table)
                placed = placed with { Table = table with
                {
                    ColumnWidths = table.ColumnWidths.Select(value => Math.Max(double.Epsilon, value * scale)).ToImmutableArray(),
                    Rows = table.Rows.Select(row => row with
                    {
                        Height = Math.Max(double.Epsilon, row.Height * scale),
                        Cells = row.Cells.Select(cell =>
                        {
                            var margins = cell.Margins ?? new();
                            return cell with
                            {
                                PointSize = Math.Max(1, cell.PointSize * scale),
                                Margins = new(margins.Left * scale, margins.Top * scale, margins.Right * scale, margins.Bottom * scale)
                            };
                        }).ToImmutableArray()
                    }).ToImmutableArray()
                } };
            result.Add(placed);
            top += (shape.Bounds.Height + gap) * scale;
        }
        ids = result.Select(item => item.Id).ToImmutableArray();
        return new(deck.Slides.Replace(_slide, _slide with { Objects = _slide.Objects.AddRange(result) }),
            Source.Assets.IsEmpty ? default : Source.Assets.Values.ToImmutableArray());

        void AddPicture(TextPicture picture)
        {
            double factor = Math.Min(1, Math.Min(width / picture.Width, height / picture.Height));
            shapes.Add(new(Guid.NewGuid(), SlideObjectKind.Image, new(0, 0, picture.Width * factor, picture.Height * factor),
                AssetId: picture.AssetId, AlternateText: picture.AlternateText));
        }

        void FinishText()
        {
            if (text.Count == 0) return;
            var body = new SlideRichText(text.ToImmutableArray());
            double desiredHeight = text.Sum(para =>
            {
                double font = para.Runs.Select(run => run.Style?.PointSize ?? defaultFont).DefaultIfEmpty(defaultFont).Max();
                double columns = Math.Max(1, width / (font * .78));
                int lines = para.PlainText.Split('\n').Sum(line => Math.Max(1, (int)Math.Ceiling(line.Length / columns)));
                return lines * font * 1.35 + 4;
            });
            shapes.Add(new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, width, desiredHeight + 12),
                PointSize: defaultFont).WithRichText(body));
            text.Clear();
            characters = runs = 0;
        }
    }

    private static SlideRunStyle Format(TextFormat format, ParagraphRole role)
    {
        double? points = format.PointSize ?? (role switch { ParagraphRole.Heading => 25d, ParagraphRole.Subheading => 21d, _ => (double?)null });
        return new(points, format.Color, format.Bold || role is ParagraphRole.Heading or ParagraphRole.Subheading,
            format.Italic, format.Underline, format.Font, format.Font);
    }

    internal static IEnumerable<TextParagraph> CellParagraphs(WorksRichTable table) =>
        table.Table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs);

    private static SlideObject MakeTable(WorksRichTable rich, double width, double baseFont, bool preserve)
    {
        var source = rich.Table;
        double size = Math.Clamp(baseFont * .78, 8, 26);
        var table = SlideTable.Create(source.Rows.Length, source.ColumnWidths.Length, width, source.Rows.Length * 36);
        var rows = table.Rows.ToBuilder();
        var merges = ImmutableArray.CreateBuilder<SlideTableRange>();
        var grid = new TextTableGrid(source);
        double totalWidths = source.ColumnWidths.Sum();
        var widths = preserve ? source.ColumnWidths.Select(points => width * (points / totalWidths)).ToImmutableArray() : table.ColumnWidths;
        for (int row = 0; row < source.Rows.Length; row++)
        {
            var current = source.Rows[row];
            var target = rows[row].Cells.ToBuilder();
            double high = 36;
            foreach (var slot in grid.Row(row))
            {
                if (!slot.IsOwner) continue;
                var cell = slot.Cell;
                int column = slot.Range.Left;
                string text = string.Join('\n', cell.Paragraphs.Select(paragraph => paragraph.Text));
                var paragraph = cell.Paragraphs.FirstOrDefault(item => item.Text.Length > 0);
                var format = paragraph?.Runs.FirstOrDefault(run => run.Text.Length > 0)?.Format;
                var defaults = target[column];
                double font = preserve ? format?.PointSize ?? size : size;
                target[column] = defaults with
                {
                    Text = text, Fill = (preserve ? cell.Fill : null) ?? defaults.Fill, Color = (preserve ? format?.Color : null) ?? defaults.Color,
                    Bold = current.Header || preserve && format?.Bold == true,
                    Italic = preserve && format?.Italic == true, PointSize = font, Font = preserve ? format?.Font : null,
                    Alignment = preserve ? paragraph?.Alignment ?? ParagraphAlignment.Left : ParagraphAlignment.Left
                };
                int down = slot.Range.Bottom - row + 1;
                if (slot.Range.Count > 1) merges.Add(new(row, column, slot.Range.Bottom, slot.Range.Right));
                double available = widths.Skip(column).Take(cell.ColumnSpan).Sum();
                double letters = Math.Max(1, (available - 14) / (font * .78));
                int lines = text.Split('\n').Sum(item => Math.Max(1, (int)Math.Ceiling(item.Length / letters)));
                high = Math.Max(high, Math.Min(164, (lines * font * 1.35 + 12) / down));
            }
            rows[row] = new(high, target.MoveToImmutable());
        }
        table = new(widths, rows.MoveToImmutable()) { Merges = merges.ToImmutable() };
        table.Validate();
        return new(Guid.NewGuid(), SlideObjectKind.Table, new(0, 0, width, table.Height)) { Table = table };
    }
}

public static partial class PowerPointSdk
{
    public static SlideRichPastePreview PreviewPasteRich(WorksSession session, Guid slideId, WorksRichClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteRich(session.GetSnapshot(revision), slideId, source);
    }

    public static EditResult PasteRich(WorksSession session, SlideRichPastePreview preview, WorksPasteFormatting formatting,
        bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "powerpoint.clipboard",
            [preview.Prepare(formatting, acceptChanges, out _)]));
    }

    internal static SlideRichPastePreview PreviewPasteRich(DocumentSnapshot snapshot, Guid slideId, WorksRichClipboard source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("粘贴目标需要是演示文稿。", nameof(snapshot));
        var slide = VisualSlide(deck, slideId);
        if (source.Blocks.IsEmpty) throw new InvalidDataException("剪贴板中没有可粘贴的演示内容。");
        var tables = source.Blocks.OfType<WorksRichTable>().ToArray();
        if (tables.Any(table => table.Table.Rows.Length > SlideTable.MaximumRows))
            throw new InvalidDataException("单个幻灯片表格最多支持 100 行。");
        var body = source.Blocks.OfType<WorksRichParagraph>().Select(block => block.Paragraph);
        if (body.Any(paragraph => paragraph.Runs.Length > SlideRichText.MaximumRuns ||
            paragraph.Runs.Sum(run => run.Text.Length) > SlideRichText.MaximumCharacters))
            throw new InvalidDataException("单个段落超出幻灯片文本框的容量。请选择较短的内容。");
        var paragraphs = body.Concat(tables.SelectMany(SlideRichPastePreview.CellParagraphs));
        var notices = source.Notices.ToBuilder();
        if (paragraphs.Any(paragraph => !paragraph.Links.IsEmpty))
            notices.Add(new("SLIDE-HTML-LINK", "粘贴到幻灯片的段落和单元格会保留链接文字。"));
        if (tables.Any(table => SlideRichPastePreview.CellParagraphs(table).Any(item => item.Runs.Any(run => run.Picture is not null))))
            notices.Add(new("SLIDE-HTML-CELL-IMAGE", "单元格内的图片会作为可编辑图片放在所属表格之后。"));
        if (tables.Any(table => SlideRichPastePreview.CellParagraphs(table).Any(p => p.Runs.Any(run => run.Format.Underline) ||
            p.Runs.Where(run => run.Text.Length > 0).Select(run => run.Format).Distinct().Skip(1).Any())))
            notices.Add(new("SLIDE-HTML-CELL-TYPE", "单元格文字使用一种字符格式。混合字样和下划线会转换成表格支持的样式。"));
        if (source.Blocks.Length > 1 || tables.Length > 0)
            notices.Add(new("SLIDE-HTML-LAYOUT", "文字、表格和图片将按原顺序排列，并按页面空间调整尺寸。"));
        return new(snapshot, slide, source, notices.ToImmutable());
    }
}
