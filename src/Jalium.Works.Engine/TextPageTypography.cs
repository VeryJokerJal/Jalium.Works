using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum TextLineNumberRestart { Page, Section, Continuous }

/// <summary>Numbers laid-out body lines, including wrapped lines. Start is the first logical number, with one as the default.</summary>
public sealed record TextLineNumbering(int Start = 1, int CountBy = 1, double? Distance = null,
    TextLineNumberRestart Restart = TextLineNumberRestart.Page);

public enum TextDocumentGridMode { Lines, LinesAndCharacters, SnapCharacters }

/// <summary>Section grid settings measured in points. CharacterPitchDelta is relative to the Normal style's character pitch.</summary>
public sealed record TextDocumentGrid(TextDocumentGridMode Mode = TextDocumentGridMode.Lines, double? LinePitch = 18,
    double CharacterPitchDelta = 0);

/// <summary>Updates line numbering and the grid for one section. A null setting disables its feature for the section.</summary>
public sealed record SetTextSectionTypography(TextLineNumbering? LineNumbering, TextDocumentGrid? Grid, Guid? AfterParagraphId = null) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => AfterParagraphId;
    public override ImmutableArray<Guid> Targets => AfterParagraphId is { } id ? [id] : [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持文字网格或行号。");
        TextPageTypography.Validate(LineNumbering, Grid);
        if (AfterParagraphId is not { } anchor)
            return text.LineNumbering == LineNumbering && text.DocumentGrid == Grid ? text : text with { LineNumbering = LineNumbering, DocumentGrid = Grid };

        int index = DocumentValidation.IndexOf(text.SectionBreaks, section => section.AfterParagraphId == anchor);
        return new SetTextSectionBreak(text.SectionBreaks[index] with { LineNumbering = LineNumbering, DocumentGrid = Grid }).Apply(text);
    }
}

/// <summary>Sets direct numbering suppression and line-grid alignment for one body paragraph.</summary>
public sealed record SetTextParagraphGrid(Guid ParagraphId, bool SuppressLineNumbering, bool? SnapToGrid = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持段落网格设置。");
        int index = DocumentValidation.IndexOf(text.Paragraphs, paragraph => paragraph.Id == ParagraphId);
        var paragraph = text.Paragraphs[index];
        if (paragraph.SuppressLineNumbering == SuppressLineNumbering && paragraph.Typography?.SnapToGrid == SnapToGrid) return text;
        var typography = (paragraph.Typography ?? new TextTypography()) with { SnapToGrid = SnapToGrid };
        var updated = paragraph with
        {
            SuppressLineNumbering = SuppressLineNumbering,
            Typography = typography == new TextTypography() ? null : typography
        };
        return text with { Paragraphs = text.Paragraphs.SetItem(index, updated) };
    }
}

internal static class TextPageTypography
{
    internal static void Validate(TextLineNumbering? numbering, TextDocumentGrid? grid)
    {
        if (numbering is not null && (numbering.Start is < 1 or > 32_768 || numbering.CountBy is < 1 or > 100 ||
            !Enum.IsDefined(numbering.Restart) || numbering.Distance is { } distance && (!double.IsFinite(distance) || distance is < 0 or > 14_400)))
            throw new InvalidDataException("行号起始值、间隔、位置或重编方式无效。");
        if (grid is not null && (!Enum.IsDefined(grid.Mode) || grid.LinePitch is { } pitch && (!double.IsFinite(pitch) || pitch is < 1 or > 720) ||
            !double.IsFinite(grid.CharacterPitchDelta) || grid.CharacterPitchDelta is < -11.45 or > 400))
            throw new InvalidDataException("文字网格的行距、字符间距或模式无效。");
    }
}
