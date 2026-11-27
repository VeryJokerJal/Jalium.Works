using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextLineNumbering? ReadWordLineNumbering(XElement? element, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (Attr(element, "countBy") is not { } interval || interval == "0") return null;
        string? restart = Attr(element, "restart");
        var numbering = new TextLineNumbering(Integer(Attr(element, "start"), 0) + 1, Integer(interval, 0),
            Attr(element, "distance") is { } distance ? Number(distance, -20) / 20 : null,
            restart switch
            {
                null or "newPage" => TextLineNumberRestart.Page,
                "newSection" => TextLineNumberRestart.Section,
                "continuous" => TextLineNumberRestart.Continuous,
                _ => (TextLineNumberRestart)(-1)
            });
        try { TextPageTypography.Validate(numbering, null); return numbering; }
        catch (InvalidDataException)
        {
            notices.Add(Loss("DOC-LINE-NUMBERING", part, "源文件的行号设置超出支持范围。"));
            return null;
        }
    }

    private static XElement? WriteWordLineNumbering(TextLineNumbering? numbering) => numbering is null ? null :
        new XElement(W + "lnNumType", new XAttribute(W + "countBy", numbering.CountBy),
            numbering.Distance is { } distance ? new XAttribute(W + "distance", (int)Math.Round(distance * 20)) : null,
            numbering.Start != 1 ? new XAttribute(W + "start", numbering.Start - 1) : null,
            numbering.Restart switch
            {
                TextLineNumberRestart.Continuous => new XAttribute(W + "restart", "continuous"),
                TextLineNumberRestart.Section => new XAttribute(W + "restart", "newSection"),
                _ => null
            });

    private static TextDocumentGrid? ReadWordDocumentGrid(XElement? element, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        string? type = Attr(element, "type");
        if (type is null or "default") return null;
        var mode = type switch
        {
            "lines" => TextDocumentGridMode.Lines,
            "linesAndChars" => TextDocumentGridMode.LinesAndCharacters,
            "snapToChars" => TextDocumentGridMode.SnapCharacters,
            _ => (TextDocumentGridMode)(-1)
        };
        var grid = new TextDocumentGrid(mode, Attr(element, "linePitch") is { } pitch ? Number(pitch, -20) / 20 : null,
            Number(Attr(element, "charSpace"), 0) / 4096);
        try { TextPageTypography.Validate(null, grid); return grid; }
        catch (InvalidDataException)
        {
            notices.Add(Loss("DOC-DOCUMENT-GRID", part, "源文件的文字网格超出支持范围。"));
            return null;
        }
    }

    private static XElement? WriteWordDocumentGrid(TextDocumentGrid? grid) => grid is null ? null :
        new XElement(W + "docGrid", new XAttribute(W + "type", grid.Mode switch
            {
                TextDocumentGridMode.LinesAndCharacters => "linesAndChars",
                TextDocumentGridMode.SnapCharacters => "snapToChars",
                _ => "lines"
            }),
            grid.LinePitch is { } pitch ? new XAttribute(W + "linePitch", (int)Math.Round(pitch * 20)) : null,
            grid.CharacterPitchDelta != 0 ? new XAttribute(W + "charSpace", (int)Math.Round(grid.CharacterPitchDelta * 4096)) : null);
}
