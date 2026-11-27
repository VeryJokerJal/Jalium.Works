using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

[JsonDerivedType(typeof(MathAtom), "atom")]
[JsonDerivedType(typeof(MathGroup), "group")]
[JsonDerivedType(typeof(MathFraction), "fraction")]
[JsonDerivedType(typeof(MathRadical), "radical")]
[JsonDerivedType(typeof(MathScripts), "scripts")]
[JsonDerivedType(typeof(MathMatrix), "matrix")]
[JsonDerivedType(typeof(MathLimits), "limits")]
[JsonDerivedType(typeof(MathFence), "fence")]
[JsonDerivedType(typeof(MathPreserved), "preserved")]
public abstract record MathExpression;

public enum MathAtomStyle { Mathematical, Upright, Bold, BoldItalic }
public sealed record MathAtom(string Text, MathAtomStyle Style = MathAtomStyle.Mathematical) : MathExpression;
public sealed record MathGroup(ImmutableArray<MathExpression> Items) : MathExpression;
public sealed record MathFraction(MathExpression Numerator, MathExpression Denominator) : MathExpression;
public sealed record MathRadical(MathExpression Radicand, MathExpression? Degree = null) : MathExpression;
public sealed record MathScripts(MathExpression Base, MathExpression? Subscript = null, MathExpression? Superscript = null) : MathExpression;
public sealed record MathRow(ImmutableArray<MathExpression> Cells);
public sealed record MathMatrix(ImmutableArray<MathRow> Rows) : MathExpression;
public sealed record MathLimits(MathExpression Base, MathExpression? Lower = null, MathExpression? Upper = null) : MathExpression;
public sealed record MathFence(string Opening, string Closing, MathExpression Body) : MathExpression;

/// <summary>An unsupported OMML subtree that remains intact when saved again.</summary>
public sealed record MathPreserved(string OfficeMathXml) : MathExpression;

public sealed record TextEquation(Guid Id, MathExpression Expression, bool Display = false)
{
    public const char Anchor = '\uFFFC';
    public static TextEquation Create(MathExpression expression, bool display = false) => new(Guid.NewGuid(), expression, display);
}

/// <summary>Inserts an equation at a UTF-16 body offset or updates the equation with the same ID.</summary>
public sealed record SetParagraphEquation(Guid ParagraphId, TextEquation Equation, int? Offset = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, Equation.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextEquations.Editable(document);
        var paragraph = text.Paragraphs[DocumentValidation.IndexOf(text.Paragraphs, item => item.Id == ParagraphId)];
        int at = 0;
        foreach (var run in paragraph.Runs)
        {
            if (run.Equation?.Id == Equation.Id)
            {
                if (Offset is not null) throw new InvalidDataException("请使用独立命令插入新公式。目前不能移动现有公式。");
                if (run.Equation == Equation) return text;
                return TextRevisions.ApplyEquation(text, paragraph, at, 1, [run with { Equation = Equation }]);
            }
            at += run.Text.Length;
        }
        return Offset is { } offset
            ? TextRevisions.ApplyEquation(text, paragraph, offset, 0, [TextRun.FromEquation(Equation)])
            : throw new InvalidDataException("新公式需要插入位置。");
    }
}

public sealed record DeleteParagraphEquation(Guid ParagraphId, Guid EquationId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, EquationId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextEquations.Editable(document);
        int index = DocumentValidation.FindIndex(text.Paragraphs, item => item.Id == ParagraphId);
        if (index < 0) return text;
        int at = 0;
        var paragraph = text.Paragraphs[index];
        foreach (var run in paragraph.Runs)
        {
            if (run.Equation?.Id == EquationId) return TextRevisions.ApplyEquation(text, paragraph, at, 1, []);
            at += run.Text.Length;
        }
        return text;
    }
}

public sealed record InsertDisplayEquation(Guid AfterParagraphId, Guid ParagraphId, TextEquation Equation) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [AfterParagraphId, ParagraphId, Equation.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextEquations.Editable(document);
        int index = DocumentValidation.IndexOf(text.Paragraphs, item => item.Id == AfterParagraphId);
        var block = new TextParagraph(ParagraphId, [TextRun.FromEquation(Equation with { Display = true })], Alignment: ParagraphAlignment.Center);
        return new ReplaceParagraphs(text.Paragraphs.Insert(index + 1, block), UseSuppliedPictures: true).Apply(text);
    }
}

internal static class TextEquations
{
    internal const int Maximum = 1500;
    internal const int MaximumNodes = 768;
    internal const int MaximumDepth = 16;
    internal const int MaximumOpaqueXmlLength = 32_768;
    internal const int MaximumMatrixSide = 12;
    internal const string OmmlNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    internal const string StrictOmmlNamespace = "http://purl.oclc.org/ooxml/officeDocument/math";
    internal const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    internal const string StrictWordNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";

    internal static TextDocument Editable(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持数学公式。");
        if (text.TrackTextRevisions) throw new InvalidOperationException("请关闭追踪修订后编辑公式对象。");
        return text;
    }

    internal static void Validate(MathExpression? expression)
    {
        int nodes = 0, rawLength = 0;
        Check(expression, 0);

        void Check(MathExpression? node, int depth)
        {
            if (node is null || ++nodes > MaximumNodes || depth > MaximumDepth) Fail();
            switch (node)
            {
                case MathAtom atom:
                    if (atom.Text is null || atom.Text.Length > 1024 || atom.Text.Any(char.IsControl) || !Enum.IsDefined(atom.Style)) Fail();
                    try { XmlConvert.VerifyXmlChars(atom.Text); } catch (XmlException) { Fail(); }
                    break;
                case MathGroup group:
                    if (group.Items.IsDefault) Fail();
                    foreach (var item in group.Items) Check(item, depth + 1);
                    break;
                case MathFraction fraction:
                    Check(fraction.Numerator, depth + 1);
                    Check(fraction.Denominator, depth + 1);
                    break;
                case MathRadical radical:
                    Check(radical.Radicand, depth + 1);
                    if (radical.Degree is not null) Check(radical.Degree, depth + 1);
                    break;
                case MathScripts scripts:
                    Check(scripts.Base, depth + 1);
                    if (scripts.Subscript is null && scripts.Superscript is null) Fail();
                    if (scripts.Subscript is not null) Check(scripts.Subscript, depth + 1);
                    if (scripts.Superscript is not null) Check(scripts.Superscript, depth + 1);
                    break;
                case MathMatrix matrix:
                    if (matrix.Rows.IsDefaultOrEmpty || matrix.Rows.Length > MaximumMatrixSide ||
                        matrix.Rows[0]?.Cells.Length is not (> 0 and <= MaximumMatrixSide)) Fail();
                    foreach (var row in matrix.Rows)
                    {
                        if (row is null || row.Cells.IsDefault || row.Cells.Length != matrix.Rows[0].Cells.Length) Fail();
                        foreach (var cell in row.Cells) Check(cell, depth + 1);
                    }
                    break;
                case MathLimits limits:
                    Check(limits.Base, depth + 1);
                    if (limits.Lower is null && limits.Upper is null) Fail();
                    if (limits.Lower is not null) Check(limits.Lower, depth + 1);
                    if (limits.Upper is not null) Check(limits.Upper, depth + 1);
                    break;
                case MathFence fence:
                    if (!CanRenderDelimiter(fence.Opening) || !CanRenderDelimiter(fence.Closing)) Fail();
                    Check(fence.Body, depth + 1);
                    break;
                case MathPreserved preserved:
                    if (preserved.OfficeMathXml is null || (rawLength += preserved.OfficeMathXml.Length) > MaximumOpaqueXmlLength) Fail();
                    _ = ReadPreserved(preserved.OfficeMathXml);
                    break;
                default: Fail(); break;
            }
        }
    }

    internal static XElement ReadPreserved(string xml)
    {
        if (xml.Length is < 1 or > MaximumOpaqueXmlLength) Fail();
        var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumOpaqueXmlLength };
        try
        {
            using var input = XmlReader.Create(new StringReader(xml), options);
            var tree = XElement.Load(input, LoadOptions.PreserveWhitespace);
            if (!IsMathNamespace(tree.Name.NamespaceName)) Fail();
            var nodes = new Stack<(XElement Element, int Depth)>();
            nodes.Push((tree, 0));
            while (nodes.TryPop(out var current))
            {
                var element = current.Element;
                if (current.Depth > MaximumDepth * 4 || !IsPreservable(element.Name.NamespaceName, element.Name.LocalName) ||
                    element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                        attribute.Name.NamespaceName is not ("" or "http://www.w3.org/XML/1998/namespace") &&
                        !IsMathNamespace(attribute.Name.NamespaceName) && !IsWordNamespace(attribute.Name.NamespaceName))) Fail();
                foreach (var child in element.Elements()) nodes.Push((child, current.Depth + 1));
            }
            return tree;
        }
        catch (XmlException error) { throw new InvalidDataException("无法保留公式中的原生数学节点。", error); }
    }

    internal static bool IsMathNamespace(string name) => name is OmmlNamespace or StrictOmmlNamespace;
    internal static bool IsWordNamespace(string name) => name is WordNamespace or StrictWordNamespace;
    internal static bool CanRenderDelimiter(string? value) => value is "" or "(" or ")" or "[" or "]" or "{" or "}" or "|" or "‖" or "⟨" or "⟩" or "⌊" or "⌋" or "⌈" or "⌉";

    private static bool IsPreservable(string ns, string name) => IsMathNamespace(ns) || IsWordNamespace(ns) && name is
        "rPr" or "rFonts" or "b" or "i" or "color" or "sz" or "szCs" or "lang" or "u" or "noProof" or "rStyle" or "rtl" or "bCs" or "iCs" ||
        ns == "http://schemas.openxmlformats.org/drawingml/2006/main" && name is
        "rPr" or "latin" or "ea" or "cs" or "sym" or "noFill" or "solidFill" or "srgbClr" or "scrgbClr" or "schemeClr" or "sysClr" or
        "prstClr" or "hslClr" or "alpha" or "alphaOff" or "alphaMod" or "tint" or "shade" or "lum" or "lumOff" or "lumMod" or
        "hue" or "hueOff" or "hueMod" or "sat" or "satOff" or "satMod";

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail() => throw new InvalidDataException("公式结构无效或超出支持的长度、深度和行列范围。");
}
