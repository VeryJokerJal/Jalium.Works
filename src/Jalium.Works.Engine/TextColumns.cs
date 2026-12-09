using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Width and following gutter of a custom column, measured in points.</summary>
public sealed record TextColumn(double Width, double GapAfter = 0);

/// <summary>Equal columns use Count and Gap. Custom columns use the specified widths and gutters.</summary>
public sealed record TextColumnLayout(int Count = 1, double Gap = 36, bool Separator = false)
{
    public const int MaximumCount = 12;
    /// <summary>The inline control character used by TextRun for a column break.</summary>
    public const char Break = '\f';

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<TextColumn> CustomColumns { get; init; }

    public ImmutableArray<TextColumn> GetColumns(PageSetup page)
    {
        double area = page.Width - page.Left - page.Right;
        if (Count is < 1 or > MaximumCount || !double.IsFinite(Gap) || Gap is < 0 or > 14_400 || !double.IsFinite(area) || area <= 0)
            throw new InvalidDataException("分栏数量、栏间距或可用宽度无效。");
        if (Count == 1 && CustomColumns.IsDefaultOrEmpty) return [new(area)];
        if (CustomColumns.IsDefaultOrEmpty)
        {
            double width = (area - Gap * (Count - 1)) / Count;
            if (width < 1) throw new InvalidDataException("栏间距超过正文可用宽度。");
            return Enumerable.Range(0, Count).Select(index => new TextColumn(width, index == Count - 1 ? 0 : Gap)).ToImmutableArray();
        }

        if (CustomColumns.Length != Count || CustomColumns.Any(column => column is null || !double.IsFinite(column.Width) ||
            column.Width < 1 || !double.IsFinite(column.GapAfter) || column.GapAfter < 0) ||
            CustomColumns[^1].GapAfter != 0 || CustomColumns.Sum(column => column.Width + column.GapAfter) > area + 0.65)
            throw new InvalidDataException("自定义栏宽与栏间距必须适合正文可用宽度，且末栏之后不留栏间距。");
        return CustomColumns;
    }

    public bool HasSameGeometry(TextColumnLayout other, PageSetup page) =>
        GetColumns(page).SequenceEqual(other.GetColumns(page)) && Separator == other.Separator;
}

/// <summary>Sets the column layout of the first section or the section following the specified paragraph.</summary>
public sealed record SetTextSectionColumns(TextColumnLayout? Columns, Guid? AfterParagraphId = null) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => AfterParagraphId;
    public override ImmutableArray<Guid> Targets => AfterParagraphId is { } id ? [id] : [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持分栏。");
        if (AfterParagraphId is not { } anchor)
        {
            if (text.Columns == Columns) return text;
            var updated = text with { Columns = Columns };
            TextSections.Validate(updated);
            return updated;
        }

        int index = DocumentValidation.IndexOf(text.SectionBreaks, section => section.AfterParagraphId == anchor);
        return new SetTextSectionBreak(text.SectionBreaks[index] with { Columns = Columns }).Apply(text);
    }
}
