using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A sheet of die-cut labels. All dimensions and offsets are in points.</summary>
public sealed record WordLabelStock(double PaperWidth, double PaperHeight, int Columns, int Rows,
    double Left, double Top, double LabelWidth, double LabelHeight, double HorizontalPitch, double VerticalPitch)
{
    public static WordLabelStock Avery5160 { get; } = new(612, 792, 3, 10, 13.5, 36, 189, 72, 198, 72);
    public static WordLabelStock FourBySix { get; } = new(288, 432, 1, 1, 0, 0, 288, 432, 288, 432);
}

/// <summary>Envelope dimensions and address areas measured from the upper-left corner in points.</summary>
public sealed record WordEnvelopeStock(double PaperWidth, double PaperHeight, LayoutRect DeliveryArea, LayoutRect ReturnArea)
{
    public static WordEnvelopeStock NumberTen { get; } = new(684, 297, new(288, 132, 360, 129), new(27, 25, 234, 93));
    public static WordEnvelopeStock Dl { get; } = new(WordSdk.MailingPoints(220), WordSdk.MailingPoints(110),
        new(258, 138, 330, 135), new(25, 24, 209, 95));
}

/// <summary>Signed offsets in points. Positive values move addresses right and down.</summary>
public readonly record struct WordMailingOffset(double Horizontal, double Vertical);

public sealed record WordLabelOptions(WordLabelStock Stock, int FirstLabel = 1,
    WordMailingOffset Offset = default, double Inset = 6, double FontSize = 10);

public sealed record WordEnvelopeOptions(WordEnvelopeStock Stock,
    WordMailingOffset Offset = default, double Inset = 4, double FontSize = 11);

public sealed record WordMailingAddress(string Text, int? SourceRow = null);

/// <summary>The printable bounds and editable paragraphs of one address in the generated document.</summary>
public sealed record WordMailingPlacement(int Page, int Position, int? SourceRow, LayoutRect PrintableArea,
    ImmutableArray<Guid> Paragraphs);

public sealed record WordMailingDocument(TextDocument Document, int PageCount, ImmutableArray<WordMailingPlacement> Placements);

public static partial class WordSdk
{
    private const int MaximumMailingAddresses = 1_000;
    private const int MaximumLabelSlots = 256;
    private const double Twip = .05;

    /// <summary>Converts millimetres to Word points.</summary>
    public static double MailingPoints(double millimetres) => millimetres * 72 / 25.4;

    /// <summary>Places addresses left to right, top to bottom, starting at a one-based label on the first sheet.</summary>
    public static WordMailingDocument CreateAddressLabels(IReadOnlyList<WordMailingAddress> addresses,
        WordLabelOptions options, CancellationToken cancellationToken = default)
    {
        CheckAddressCount(addresses);
        var stock = CheckLabelStock(options, out var paper);
        int slots = stock.Columns * stock.Rows;
        int first = options.FirstLabel - 1;
        int pages = (first + addresses.Count + slots - 1) / slots;
        var document = new MailingLayout(paper, pages, options.FontSize, cancellationToken);
        for (int index = 0; index < addresses.Count; index++)
        {
            int slot = first + index;
            document.Add(slot / slots + 1, slot % slots + 1, addresses[index],
                PrintableArea(LabelArea(stock, slot % slots), options.Offset, options.Inset));
        }
        return document.Finish();
    }

    public static WordMailingDocument CreateRepeatedAddressLabels(string address, int copies,
        WordLabelOptions options, CancellationToken cancellationToken = default)
    {
        if (copies is < 1 or > MaximumMailingAddresses)
            throw new ArgumentOutOfRangeException(nameof(copies), "标签数量须在 1 至 1,000 之间。");
        return CreateAddressLabels(Enumerable.Repeat(new WordMailingAddress(address), copies).ToArray(), options, cancellationToken);
    }

    /// <summary>Creates a one-sheet test with a numbered marker in every printable label area.</summary>
    public static WordMailingDocument CreateLabelCalibration(WordLabelOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options = options with { FirstLabel = 1 };
        var stock = CheckLabelStock(options, out _);
        var markers = Enumerable.Range(0, stock.Columns * stock.Rows)
            .Select(slot => new WordMailingAddress(string.Create(CultureInfo.InvariantCulture,
                $"{slot / stock.Columns + 1:00} / {slot % stock.Columns + 1:00}  +"))).ToArray();
        return CreateAddressLabels(markers, options, cancellationToken);
    }

    /// <summary>Creates one editable envelope per recipient with independently positioned addresses.</summary>
    public static WordMailingDocument CreateEnvelopes(IReadOnlyList<WordMailingAddress> recipients,
        string? returnAddress, WordEnvelopeOptions options, CancellationToken cancellationToken = default)
    {
        CheckAddressCount(recipients);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Stock);
        var stock = options.Stock;
        var paper = MailingPage(stock.PaperWidth, stock.PaperHeight);
        CheckMailingStyle(options.Inset, options.FontSize, options.Offset);
        var delivery = CheckMailingArea(paper, stock.DeliveryArea, options.Offset, options.Inset);
        var sender = CheckMailingArea(paper, stock.ReturnArea, options.Offset, options.Inset);
        if (delivery.X < sender.Right && sender.X < delivery.Right && delivery.Y < sender.Bottom && sender.Y < delivery.Bottom)
            throw new InvalidDataException("信封的收件与寄件区域发生重叠。");

        var document = new MailingLayout(paper, recipients.Count, options.FontSize, cancellationToken);
        for (int index = 0; index < recipients.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(returnAddress)) document.Add(index + 1, 0, new(returnAddress), sender);
            document.Add(index + 1, 1, recipients[index], delivery);
        }
        return document.Finish();
    }

    /// <summary>Freezes selected data columns as address lines in the order specified by the caller.</summary>
    public static ImmutableArray<WordMailingAddress> GetMailingAddresses(WordMergeSource source,
        IReadOnlyList<string> addressColumns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(addressColumns);
        ValidateMergeSource(source);
        if (source.Rows.Length > MaximumMailingAddresses)
            throw new InvalidDataException("每批地址最多 1,000 条记录。");
        if (addressColumns.Count is < 1 or > 12)
            throw new ArgumentOutOfRangeException(nameof(addressColumns), "请选择 1 至 12 个地址列。");
        var indices = new int[addressColumns.Count];
        for (int index = 0; index < addressColumns.Count; index++)
        {
            string column = addressColumns[index];
            indices[index] = DocumentValidation.FindIndex(source.Columns, name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
            if (indices[index] < 0) throw new InvalidDataException($"地址数据缺少列「{column}」。");
        }
        var result = ImmutableArray.CreateBuilder<WordMailingAddress>(source.Rows.Length);
        foreach (var row in source.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!row.Problems.IsEmpty)
                throw new InvalidDataException($"数据源第 {row.SourceRow} 行有读取或计算错误。");
            var text = string.Join("\n", indices.Select(index => row.Values[index]).Where(value => !string.IsNullOrWhiteSpace(value)));
            if (text.Length == 0) throw new InvalidDataException($"数据源第 {row.SourceRow} 行缺少地址。");
            result.Add(new(text, row.SourceRow));
        }
        return result.MoveToImmutable();
    }

    private static void CheckAddressCount(IReadOnlyList<WordMailingAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count is < 1 or > MaximumMailingAddresses)
            throw new ArgumentOutOfRangeException(nameof(addresses), "地址数量须在 1 至 1,000 之间。");
    }

    private static WordLabelStock CheckLabelStock(WordLabelOptions options, out PageSetup paper)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Stock);
        var stock = options.Stock;
        paper = MailingPage(stock.PaperWidth, stock.PaperHeight);
        CheckMailingStyle(options.Inset, options.FontSize, options.Offset);
        if (stock.Columns is < 1 or > 32 || stock.Rows is < 1 or > 64 || stock.Columns * stock.Rows > MaximumLabelSlots ||
            options.FirstLabel < 1 || options.FirstLabel > stock.Columns * stock.Rows ||
            !double.IsFinite(stock.HorizontalPitch) || !double.IsFinite(stock.VerticalPitch) ||
            stock.HorizontalPitch < stock.LabelWidth || stock.VerticalPitch < stock.LabelHeight)
            throw new InvalidDataException("请检查标签的行列数、节距和起始位置。");
        for (int slot = 0; slot < stock.Columns * stock.Rows; slot++)
            CheckMailingArea(paper, LabelArea(stock, slot), options.Offset, options.Inset);
        return stock;
    }

    private static LayoutRect LabelArea(WordLabelStock stock, int slot) =>
        new(stock.Left + slot % stock.Columns * stock.HorizontalPitch,
            stock.Top + slot / stock.Columns * stock.VerticalPitch, stock.LabelWidth, stock.LabelHeight);

    private static LayoutRect PrintableArea(LayoutRect stock, WordMailingOffset offset, double inset)
    {
        double left = ToTwip(stock.X + offset.Horizontal + inset), top = ToTwip(stock.Y + offset.Vertical + inset);
        return new(left, top, ToTwip(stock.Right + offset.Horizontal - inset) - left,
            ToTwip(stock.Bottom + offset.Vertical - inset) - top);
    }

    private static PageSetup MailingPage(double width, double height)
    {
        if (!double.IsFinite(width) || width is < 72 or > 1584 || !double.IsFinite(height) || height is < 72 or > 1584)
            throw new InvalidDataException("邮寄纸张的宽与高须在 1 至 22 英寸之间。");
        return new(ToTwip(width), ToTwip(height), 0, 0, 0, 0);
    }

    private static void CheckMailingStyle(double inset, double font, WordMailingOffset offset)
    {
        if (!double.IsFinite(inset) || inset is < 1 or > 72 ||
            !double.IsFinite(font) || font is < 6 or > 36 ||
            !double.IsFinite(offset.Horizontal) || !double.IsFinite(offset.Vertical) ||
            Math.Abs(offset.Horizontal) > 72 || Math.Abs(offset.Vertical) > 72)
            throw new InvalidDataException("请检查字号、留边和打印补偿。补偿须在正负 25.4 毫米之间。");
    }

    private static LayoutRect CheckMailingArea(PageSetup paper, LayoutRect stock, WordMailingOffset offset, double inset)
    {
        var area = PrintableArea(stock, offset, inset);
        if (!stock.IsValid || stock.X < 0 || stock.Y < 0 || ToTwip(stock.Right) > paper.Width || ToTwip(stock.Bottom) > paper.Height ||
            !area.IsValid || area.X < 0 || area.Y < 0 || area.Width < 12 || area.Height < 10 ||
            area.Right > paper.Width + 1e-6 || area.Bottom > paper.Height + 1e-6)
            throw new InvalidDataException("地址区域超出纸张，或扣除留边后过小。请检查纸型、节距和打印补偿。");
        return area;
    }

    private static double ToTwip(double value) => Math.Round(value / Twip, MidpointRounding.AwayFromZero) * Twip;

    private sealed class MailingLayout
    {
        private readonly PageSetup _paper;
        private readonly ImmutableArray<TextParagraph> _anchors;
        private readonly ImmutableArray<TextTable>.Builder _tables = ImmutableArray.CreateBuilder<TextTable>();
        private readonly ImmutableArray<WordMailingPlacement>.Builder _placements = ImmutableArray.CreateBuilder<WordMailingPlacement>();
        private readonly TextFormat _format;
        private readonly TextParagraphLayout _layout;
        private readonly CancellationToken _token;

        internal MailingLayout(PageSetup paper, int pages, double font, CancellationToken token)
        {
            _paper = paper;
            _token = token;
            double size = Math.Round(font * 2, MidpointRounding.AwayFromZero) / 2;
            _format = new("Arial", size);
            _layout = new(SpaceBefore: 0, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, ToTwip(size * 1.3)));
            var anchors = ImmutableArray.CreateBuilder<TextParagraph>(pages);
            for (int page = 0; page < pages; page++)
                anchors.Add(new(Guid.NewGuid(), [new("", new TextFormat(PointSize: 1))])
                {
                    Layout = new(SpaceBefore: 0, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 1))
                });
            _anchors = anchors.MoveToImmutable();
        }

        internal void Add(int page, int position, WordMailingAddress address, LayoutRect printable)
        {
            _token.ThrowIfCancellationRequested();
            if (address is null || string.IsNullOrWhiteSpace(address.Text) || !MergeXmlText(address.Text, 2048))
                throw new InvalidDataException($"{Location(page, position, address?.SourceRow)}的地址为空或含有不支持的字符。");
            var lines = address.Text.ReplaceLineEndings("\n").Split('\n');
            if (lines.Length > 24)
                throw new InvalidDataException($"{Location(page, position, address.SourceRow)}的地址行数过多。");
            var paragraphs = lines.Select(line => new TextParagraph(Guid.NewGuid(), [new(line, _format)]) { Layout = _layout }).ToImmutableArray();
            var cell = new TextTableCell(Guid.NewGuid(), paragraphs);
            // Page-relative tables keep addresses editable without allowing one address to push another out of its slot.
            var table = new TextTable(Guid.NewGuid(), page == 1 ? null : _anchors[page - 2].Id, [printable.Width],
                [new TextTableRow(Guid.NewGuid(), [cell]) { KeepTogether = true }])
            {
                CellMargins = new(0, 0, 0, 0),
                PreferredWidth = new(TextTableWidthUnit.Points, printable.Width),
                FloatingPosition = new(_anchors[page - 1].Id, TextTablePositionReference.Page, TextTablePositionReference.Page,
                    printable.X, printable.Y)
            };
            _tables.Add(table);
            _placements.Add(new(page, position, address.SourceRow, printable, [.. paragraphs.Select(paragraph => paragraph.Id)]));
        }

        internal WordMailingDocument Finish()
        {
            var document = new TextDocument(Guid.NewGuid(), _anchors, _paper)
            {
                Tables = _tables.ToImmutable(),
                SectionBreaks = [.. _anchors.Take(_anchors.Length - 1).Select(anchor => new TextSectionBreak(anchor.Id))]
            };
            DocumentValidation.Validate(document);
            var measurements = DocumentOutput.MeasurePageRelativeWordTables(document, _token);
            for (int index = 0; index < measurements.Length; index++)
            {
                var position = _placements[index];
                var (height, fitsWidth) = measurements[index];
                if (!fitsWidth || height > position.PrintableArea.Height + .001)
                    throw new InvalidDataException($"{Location(position.Page, position.Position, position.SourceRow)}排不下。请缩短地址或调整字号、留边和纸型。");
            }
            return new(document, _anchors.Length, _placements.ToImmutable());
        }

        private static string Location(int page, int position, int? sourceRow) => sourceRow is int row
            ? $"数据源第 {row} 行"
            : position == 0 ? $"第 {page} 页寄件地址" : $"第 {page} 页第 {position} 个地址";
    }
}
