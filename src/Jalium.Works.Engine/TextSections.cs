using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextSectionStart { NextPage, Continuous, OddPage, EvenPage, NextColumn }

/// <summary>Starts a new section after a body paragraph. Unspecified settings may inherit from preceding sections.</summary>
public sealed record TextSectionBreak(Guid AfterParagraphId, TextSectionStart Start = TextSectionStart.NextPage,
    PageSetup? Page = null, PageHeaderFooter? HeaderFooter = null, int? PageNumberStart = null, TextPageDecorations? Decorations = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextColumnLayout? Columns { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextLineNumbering? LineNumbering { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextDocumentGrid? DocumentGrid { get; init; }
}

public sealed record SetTextSectionBreak(TextSectionBreak Section) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => Section.AfterParagraphId;
    public override ImmutableArray<Guid> Targets => [Section.AfterParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持分节。");

        var existing = text.SectionBreaks.FirstOrDefault(section => section.AfterParagraphId == Section.AfterParagraphId);
        if (existing == Section) return text;

        var breaks = text.SectionBreaks.RemoveAll(section => section.AfterParagraphId == Section.AfterParagraphId).Add(Section);
        var updated = text with { SectionBreaks = TextSections.InBodyOrder(text.Paragraphs, breaks) };
        TextSections.Validate(updated);
        return TextPictures.Prune(updated);
    }
}

public sealed record RemoveTextSectionBreak(Guid AfterParagraphId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [AfterParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? TextSections.Remove(text, AfterParagraphId)
        : throw new InvalidOperationException("当前文档不支持分节。");
}

public sealed record SetFirstPageNumber(int? Number) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => null;
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持页码设置。");
        TextSections.ValidatePageNumber(Number);
        return text.FirstPageNumber == Number ? text : text with { FirstPageNumber = Number };
    }
}

public sealed record TextSectionLayout(TextSectionStart Start, PageSetup Page, PageHeaderFooter? HeaderFooter, int? PageNumberStart,
    TextPageDecorations? Decorations = null)
{
    public TextPageBinding PageBinding { get; init; }
    public PageSetup ResolvePage(int pageNumber = 1) => Page.ResolveMargins(PageBinding, pageNumber);
    public TextColumnLayout Columns { get; init; } = new();
    public TextLineNumbering? LineNumbering { get; init; }
    public TextDocumentGrid? DocumentGrid { get; init; }
}

internal static class TextSections
{
    internal const int MaximumBreaks = 4096;

    internal static ImmutableArray<TextSectionLayout> Resolve(TextDocument document)
    {
        bool even = document.HeaderFooter?.DifferentEvenPages == true;
        var layouts = ImmutableArray.CreateBuilder<TextSectionLayout>(document.SectionBreaks.Length + 1);
        var page = document.Page;
        var bands = MergeBands(null, document.HeaderFooter, even);
        var decorations = document.PageDecorations;
        var columns = document.Columns ?? new TextColumnLayout();
        layouts.Add(new(TextSectionStart.NextPage, page, bands, document.FirstPageNumber, decorations)
        {
            PageBinding = document.PageBinding, Columns = columns, LineNumbering = document.LineNumbering, DocumentGrid = document.DocumentGrid
        });
        foreach (var section in document.SectionBreaks)
        {
            page = section.Page ?? page;
            bands = MergeBands(bands, section.HeaderFooter, even);
            decorations = section.Decorations ?? decorations;
            columns = section.Columns ?? columns;
            layouts.Add(new(section.Start, page, bands, section.PageNumberStart, decorations)
            {
                PageBinding = document.PageBinding, Columns = columns, LineNumbering = section.LineNumbering, DocumentGrid = section.DocumentGrid
            });
        }
        return layouts.MoveToImmutable();
    }

    private static PageHeaderFooter? MergeBands(PageHeaderFooter? preceding, PageHeaderFooter? current, bool even)
    {
        if (preceding is null && current is null && !even) return null;

        return new PageHeaderFooter(
            current?.Header ?? preceding?.Header,
            current?.Footer ?? preceding?.Footer,
            current?.FirstHeader ?? preceding?.FirstHeader,
            current?.FirstFooter ?? preceding?.FirstFooter,
            current?.EvenHeader ?? preceding?.EvenHeader,
            current?.EvenFooter ?? preceding?.EvenFooter,
            current?.DifferentFirstPage == true, even,
            current?.HeaderDistance ?? preceding?.HeaderDistance ?? 24,
            current?.FooterDistance ?? preceding?.FooterDistance ?? 24);
    }

    internal static void Validate(TextDocument document)
    {
        ValidatePageNumber(document.FirstPageNumber);
        if (!Enum.IsDefined(document.PageBinding))
            throw new InvalidDataException("未知的页边距装订方式。");
        var effectivePage = DocumentValidation.TextPage(document.Page, document.PageBinding);
        var effectiveColumns = document.Columns;
        effectiveColumns?.GetColumns(effectivePage);
        TextPageTypography.Validate(document.LineNumbering, document.DocumentGrid);
        TextPageDecorationValidation.Check(document.PageDecorations, document.Assets);
        if (document.SectionBreaks.IsDefault || document.SectionBreaks.Length > MaximumBreaks)
            throw new InvalidDataException("分节数量超出支持范围。");
        if (document.SectionBreaks.IsEmpty) return;

        var positions = Positions(document.Paragraphs);
        int previous = -1;
        foreach (var section in document.SectionBreaks)
        {
            if (section is null || !positions.TryGetValue(section.AfterParagraphId, out int position) || position <= previous || !Enum.IsDefined(section.Start))
                throw new InvalidDataException("分节需要按正文顺序锚定到不同的正文段落。");
            if (document.Paragraphs[position].Runs.Any(run => run.ContentControl?.Block == true))
                throw new InvalidDataException("块级内容控件与分节符需要分别使用独立段落。");
            if (section.Page is { } page)
                effectivePage = DocumentValidation.TextPage(page, document.PageBinding);
            effectiveColumns = section.Columns ?? effectiveColumns;
            effectiveColumns?.GetColumns(effectivePage);
            TextPageTypography.Validate(section.LineNumbering, section.DocumentGrid);
            DocumentValidation.HeaderFooter(section.HeaderFooter);
            if (section.HeaderFooter?.DifferentEvenPages == true)
                throw new InvalidDataException("奇偶页不同是文档级页眉页脚设置，请在首节设置。");
            ValidatePageNumber(section.PageNumberStart);
            TextPageDecorationValidation.Check(section.Decorations, document.Assets);
            previous = position;
        }
    }

    internal static void ValidatePageNumber(int? number)
    {
        if (number is < 0 or > 32767)
            throw new InvalidDataException("起始页码必须介于 0 和 32767 之间。");
    }

    internal static ImmutableArray<TextSectionBreak> InBodyOrder(ImmutableArray<TextParagraph> paragraphs,
        ImmutableArray<TextSectionBreak> breaks)
    {
        var positions = Positions(paragraphs);
        return breaks.OrderBy(section => positions.GetValueOrDefault(section.AfterParagraphId, int.MaxValue)).ToImmutableArray();
    }

    internal static TextDocument AfterBodyEdit(TextDocument document, ImmutableArray<TextParagraph> paragraphs)
    {
        if (document.SectionBreaks.IsEmpty) return document with { Paragraphs = paragraphs };

        var positions = Positions(paragraphs);
        // Deleting the paragraph mark also removes the break carried by that mark.
        var breaks = document.SectionBreaks;
        if (breaks.Any(section => !positions.ContainsKey(section.AfterParagraphId)))
        {
            var layouts = Resolve(document);
            var remaining = ImmutableArray.CreateBuilder<TextSectionBreak>();
            for (int index = 0; index < breaks.Length; index++)
            {
                var section = breaks[index];
                if (positions.ContainsKey(section.AfterParagraphId)) remaining.Add(section);
                else if (remaining.Count == 0) document = WithFirstLayout(document, layouts[index + 1]);
                else remaining[^1] = WithLayout(remaining[^1], layouts[index + 1]);
            }
            breaks = remaining.ToImmutable();
        }

        return document with
        {
            Paragraphs = paragraphs,
            SectionBreaks = breaks.OrderBy(section => positions[section.AfterParagraphId]).ToImmutableArray()
        };
    }

    internal static TextDocument Remove(TextDocument document, Guid anchor)
    {
        int index = 0;
        while (index < document.SectionBreaks.Length && document.SectionBreaks[index].AfterParagraphId != anchor) index++;
        if (index == document.SectionBreaks.Length) return document;

        // The merged section takes the following section's formatting and keeps its own start boundary.
        var following = Resolve(document)[index + 1];
        var remaining = document.SectionBreaks.RemoveAt(index);
        var updated = index == 0
            ? WithFirstLayout(document, following) with { SectionBreaks = remaining }
            : document with { SectionBreaks = remaining.SetItem(index - 1, WithLayout(remaining[index - 1], following)) };
        return TextPictures.Prune(updated);
    }

    private static TextDocument WithFirstLayout(TextDocument document, TextSectionLayout layout) => document with
    {
        Page = layout.Page, HeaderFooter = layout.HeaderFooter, FirstPageNumber = layout.PageNumberStart,
        PageDecorations = layout.Decorations, Columns = layout.Columns, LineNumbering = layout.LineNumbering, DocumentGrid = layout.DocumentGrid
    };

    private static TextSectionBreak WithLayout(TextSectionBreak section, TextSectionLayout layout) => section with
    {
        Page = layout.Page,
        HeaderFooter = layout.HeaderFooter is { } bands ? bands with { DifferentEvenPages = false } : null,
        PageNumberStart = layout.PageNumberStart,
        Decorations = layout.Decorations,
        Columns = layout.Columns,
        LineNumbering = layout.LineNumbering,
        DocumentGrid = layout.DocumentGrid
    };

    private static Dictionary<Guid, int> Positions(ImmutableArray<TextParagraph> paragraphs) => paragraphs
        .Select((paragraph, index) => (paragraph.Id, Index: index)).ToDictionary(entry => entry.Id, entry => entry.Index);
}
