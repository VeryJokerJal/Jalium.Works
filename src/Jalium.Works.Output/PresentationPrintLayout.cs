using System.Collections.Immutable;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal enum PresentationPaperField { Header, Footer, Date, Number }

internal sealed class PresentationPaperLayout
{
    internal readonly record struct Field(PresentationPaperField Kind, PresentationMasterText Text, LogicalBounds Bounds);

    internal PresentationPaperLayout(PresentationPrintJob job, PresentationPageSize masterPaper)
    {
        var printable = job.PrintableArea;
        MasterPaper = masterPaper;
        MasterTransform = Matrix3x2.CreateScale((float)(printable.Width / masterPaper.Width), (float)(printable.Height / masterPaper.Height)) *
            Matrix3x2.CreateTranslation((float)printable.X, (float)printable.Y);

        double inset = Math.Min(24, Math.Min(printable.Width, printable.Height) / 18);
        var inside = new LogicalBounds(printable.X + inset, printable.Y + inset,
            printable.Width - 2 * inset, printable.Height - 2 * inset);
        double fieldHeight = Math.Min(17, inside.Height / 7);
        double half = (inside.Width - 8) / 2;
        double bottom = inside.Y + inside.Height - fieldHeight;
        var header = new LogicalBounds(inside.X, inside.Y, half, fieldHeight);
        var footer = header with { Y = bottom };
        var date = header with { X = inside.X + inside.Width - half };
        var number = date with { Y = bottom };
        var master = job.Master;
        var fields = ImmutableArray.CreateBuilder<Field>(4);
        Add(PresentationPaperField.Header, master?.Header, header);
        Add(PresentationPaperField.Footer, master?.Footer, footer);
        Add(PresentationPaperField.Date, master?.Date, date);
        if (job.Options.ShowPageNumbers ?? master?.PageNumber?.Visible ?? true)
            Add(PresentationPaperField.Number, (master?.PageNumber ?? new PresentationMasterText { PointSize = 9 }) with { Visible = true }, number);
        Fields = fields.ToImmutable();

        double topEdge = inside.Y, bottomEdge = inside.Y + inside.Height;
        foreach (var field in Fields)
        {
            if (field.Kind is PresentationPaperField.Header or PresentationPaperField.Date &&
                field.Bounds.Y + field.Bounds.Height <= inside.Y + inside.Height / 3)
                topEdge = Math.Max(topEdge, field.Bounds.Y + field.Bounds.Height + 6);
            if (field.Kind is PresentationPaperField.Footer or PresentationPaperField.Number &&
                field.Bounds.Y >= inside.Y + 2 * inside.Height / 3)
                bottomEdge = Math.Min(bottomEdge, field.Bounds.Y - 6);
        }
        Body = inside with { Y = topEdge, Height = bottomEdge - topEdge };
        if (Body.Width < 54 || Body.Height < 64)
            throw new ArgumentException("备注页和讲义需要更大的可打印区域。", nameof(job));

        void Add(PresentationPaperField kind, PresentationMasterText? text, LogicalBounds fallback)
        {
            if (text is not { Visible: true } || (kind != PresentationPaperField.Number &&
                !text.AutomaticDate && string.IsNullOrEmpty(text.Text))) return;

            var frame = text.Bounds is { } bounds ? Intersect(Map(bounds), printable) : fallback;
            if (frame.Width < 1 || frame.Height < 1) return;
            if (text.Bounds is null && kind is PresentationPaperField.Date or PresentationPaperField.Number)
                text = text with { Alignment = ParagraphAlignment.Right };
            fields.Add(new(kind, text, frame));
        }
    }

    internal PresentationPageSize MasterPaper { get; }
    internal Matrix3x2 MasterTransform { get; }
    internal ImmutableArray<Field> Fields { get; }
    internal LogicalBounds Body { get; }

    internal LogicalBounds Map(LogicalBounds source) => new(
        MasterTransform.M31 + source.X * MasterTransform.M11, MasterTransform.M32 + source.Y * MasterTransform.M22,
        source.Width * MasterTransform.M11, source.Height * MasterTransform.M22);

    internal static LogicalBounds Intersect(LogicalBounds first, LogicalBounds second)
    {
        double x = Math.Max(first.X, second.X), y = Math.Max(first.Y, second.Y);
        return new(x, y, Math.Max(0, Math.Min(first.X + first.Width, second.X + second.Width) - x),
            Math.Max(0, Math.Min(first.Y + first.Height, second.Y + second.Height) - y));
    }
}

public static partial class DocumentOutput
{
    internal static ImmutableArray<PresentationPrintSheet> PlanPresentationPrint(PresentationPrintJob job, PresentationDocument deck)
    {
        if (job.Options.Layout == PresentationPrintLayout.Slides)
            return [.. job.SlideNumbers.Select((number, index) =>
                new PresentationPrintSheet(new(index + 1, [new(number, job.PrintableArea)])))];
        if (job.Options.Layout == PresentationPrintLayout.Handouts)
            return PlanHandouts(job);

        using var renderer = CreatePrintRenderer(job, CancellationToken.None);
        return renderer.PlanNotes(job, deck);
    }

    private static ImmutableArray<PresentationPrintSheet> PlanHandouts(PresentationPrintJob job)
    {
        var slots = job.UsesHandoutFrames ? NativeHandoutSlots(job) : DefaultHandoutSlots(job);
        var sheets = ImmutableArray.CreateBuilder<PresentationPrintSheet>();
        for (int first = 0; first < job.SlideNumbers.Length; first += slots.Length)
        {
            int length = Math.Min(slots.Length, job.SlideNumbers.Length - first);
            var placements = ImmutableArray.CreateBuilder<PresentationPrintPlacement>(length);
            for (int index = 0; index < length; index++)
                placements.Add(new(job.SlideNumbers[first + index], slots[index]));
            sheets.Add(new(new(sheets.Count + 1, placements.MoveToImmutable())));
        }
        return sheets.ToImmutable();
    }

    private static LogicalBounds[] NativeHandoutSlots(PresentationPrintJob job)
    {
        var layout = job.Composite!;
        var slots = job.Master!.OrderedHandoutFrames(job.Options.HandoutOrder == PresentationHandoutOrder.Columns)
            .Select(frame => PresentationPaperLayout.Intersect(layout.Map(frame), job.PrintableArea))
            .Select(frame => frame with { Height = frame.Height - CaptionHeight(job, frame.Height) }).ToArray();
        if (slots.Any(frame => frame.Width < 12 || frame.Height < 12))
            throw new ArgumentException("当前纸张无法容纳讲义母版的缩略图位置。", nameof(job));
        return slots;
    }

    private static LogicalBounds[] DefaultHandoutSlots(PresentationPrintJob job)
    {
        var area = job.Composite!.Body;
        int perPage = job.Options.SlidesPerHandout;
        bool landscape = job.Paper.Width > job.Paper.Height;
        (int columns, int rows) = perPage switch
        {
            2 when landscape => (2, 1),
            2 => (1, 2),
            3 => (1, 3),
            4 => (2, 2),
            6 when landscape => (3, 2),
            6 => (2, 3),
            9 => (3, 3),
            _ => (1, 1)
        };
        double gap = Math.Min(16, Math.Min(area.Width / columns, area.Height / rows) / 6);
        double width = (area.Width - (columns - 1) * gap) / columns;
        double height = (area.Height - (rows - 1) * gap) / rows;
        double caption = CaptionHeight(job, height);
        double slideWidth = perPage == 3 ? (width - gap) / 2 : width;
        if (slideWidth < 12 || height - caption < 12)
            throw new ArgumentException("当前纸张无法容纳所选讲义版式。", nameof(job));

        var slots = new LogicalBounds[perPage];
        for (int index = 0; index < slots.Length; index++)
        {
            var (column, row) = job.Options.HandoutOrder == PresentationHandoutOrder.Rows
                ? (index % columns, index / columns) : (index / rows, index % rows);
            slots[index] = new(area.X + column * (width + gap), area.Y + row * (height + gap), slideWidth, height - caption);
        }
        return slots;
    }

    private static double CaptionHeight(PresentationPrintJob job, double height) =>
        job.Options.ShowSlideNumbers ? Math.Min(15, height / 4) : 0;

    private sealed partial class PageRenderer
    {
        internal ImmutableArray<PresentationPrintSheet> PlanNotes(PresentationPrintJob job, PresentationDocument deck)
        {
            var layout = job.Composite!;
            var area = layout.Body;
            var style = job.Master?.NotesBody ?? new PresentationMasterText { PointSize = 12 };
            var thumbnail = Frame(job.Master?.SlideFrame) ?? area with { Height = area.Height * .43 };
            var body = Frame(style.Bounds) ?? new(area.X, thumbnail.Y + thumbnail.Height + 16, area.Width,
                area.Y + area.Height - (thumbnail.Y + thumbnail.Height + 16));
            if (body.Width < 32 || body.Height < 24 || thumbnail.Width < 24 || thumbnail.Height < 18 ||
                PresentationPaperLayout.Intersect(body, thumbnail) is { Width: > 0, Height: > 0 })
            {
                thumbnail = area with { Height = area.Height * .38 };
                body = new(area.X, thumbnail.Y + thumbnail.Height + 12, area.Width,
                    area.Y + area.Height - (thumbnail.Y + thumbnail.Height + 12));
            }

            float left = (float)body.X, width = (float)body.Width, top = (float)body.Y, bottom = (float)(body.Y + body.Height);
            float points = (float)style.PointSize;
            var sheets = ImmutableArray.CreateBuilder<PresentationPrintSheet>();
            foreach (int number in job.SlideNumbers)
            {
                var slideFrame = job.Options.ShowSlideNumbers
                    ? thumbnail with { Y = thumbnail.Y + 15, Height = thumbnail.Height - 15 }
                    : thumbnail;
                var placements = ImmutableArray.Create(new PresentationPrintPlacement(number, slideFrame));
                string notes = deck.Slides[number - 1].Notes.ReplaceLineEndings("\n");
                float y = top;
                int part = 1;
                var drawing = CreateNotesDrawing();
                if (!string.IsNullOrEmpty(notes))
                {
                    foreach (var line in Lines(PaperText(notes, style), width, points))
                    {
                        if (line.Height > body.Height + .001)
                            throw new ArgumentException("备注文字超出可打印高度，请扩大纸张或调整备注母版。", nameof(job));
                        if (y > top && y + line.Height > bottom + .001f)
                        {
                            FinishPage();
                            drawing = CreateNotesDrawing();
                            y = top;
                            part++;
                        }
                        DrawLine(drawing, line, left, y, width, style.Alignment);
                        y += Math.Max(line.Height, points * 1.2f);
                        if (line.EndsParagraph) y += 3;
                    }
                }
                FinishPage();

                void FinishPage()
                {
                    if (sheets.Count == PresentationPrintJob.MaximumPages)
                        throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
                    drawing.Restore();
                    drawing.VerifyState();
                    sheets.Add(new(new(sheets.Count + 1, placements, part), drawing));
                }
            }
            return sheets.ToImmutable();

            FixedPageRecording CreateNotesDrawing()
            {
                var page = new FixedPageRecording(token);
                page.Save();
                page.ClipRect(PrintRect(body));
                return page;
            }

            LogicalBounds? Frame(LogicalBounds? bounds) => bounds is null ? null :
                PresentationPaperLayout.Intersect(layout.Map(bounds), layout.Body);
        }

        private static IEnumerable<TextPiece> PaperText(string text, PresentationMasterText style) =>
            SlideTextPieces(text, new(text, style.FontFamily ?? SlideTextBox.DefaultLatinFont, (float)style.PointSize,
                Color(style.Color, Color("#263640", FixedPageColor.White)), style.Bold, style.Italic),
                style.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont);
    }
}
