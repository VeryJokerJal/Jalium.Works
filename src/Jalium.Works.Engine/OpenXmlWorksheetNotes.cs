using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ThreadedCommentRelationship = "http://schemas.microsoft.com/office/2017/10/relationships/threadedComment";
    private static readonly XNamespace ThreadedSpreadsheet = "http://schemas.microsoft.com/office/spreadsheetml/2018/threadedcomments";
    private static readonly XNamespace NoteVml = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace NoteOffice = "urn:schemas-microsoft-com:office:office";
    private static readonly XNamespace NoteExcel = "urn:schemas-microsoft-com:office:excel";

    [GeneratedRegex(@"_x([0-9a-fA-F]{4})_", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedNoteCharacter();

    private static string DecodeSpreadsheetText(string text) => EscapedNoteCharacter().Replace(text,
        match => ((char)ushort.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    private static string EncodeSpreadsheetText(string text)
        => EscapedNoteCharacter().Replace(text, match => "_x005F_" + match.Value[1..]).Replace("\r", "_x000D_", StringComparison.Ordinal);

    private sealed class NoteReadBudget
    {
        internal readonly HashSet<Guid> Ids = [];
        internal int Characters;
    }

    private static ImmutableDictionary<CellAddress, WorksheetNote> ReadWorksheetNotes(PackageReader package, XElement sheet,
        string sheetPart, int sheetOrdinal, NoteReadBudget budget, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var relations = package.RelationshipTypes(sheetPart);
        var threaded = new HashSet<CellAddress>();
        if (relations.Contains("threadedComment"))
        {
            ReportThreadLoss();
            var modern = OptionalNoteXml(package, package.Related(sheetPart, ThreadedCommentRelationship));
            foreach (var item in modern?.Elements(ThreadedSpreadsheet + "threadedComment") ?? [])
                if (CellAddress.TryParse(Attr(item, "ref") ?? "", out var address)) threaded.Add(address);
        }

        var pins = ReadNoteDrawings(package, sheet, sheetPart, out bool unhandledVml);
        if (unhandledVml)
            notices.Add(Loss("XLS-NOTE-VML", sheetPart, "不受支持的旧式绘图、备注图形或控件仅随原工作簿保留。"));
        string? commentsPart = package.Related(sheetPart, "comments");
        if (!relations.Contains("comments"))
        {
            if (pins.Count > 0) ReportIncomplete();
            return ImmutableDictionary<CellAddress, WorksheetNote>.Empty;
        }
        var source = OptionalNoteXml(package, commentsPart);
        if (source?.Name.LocalName != "comments" || relations.Count(type => type == "comments") != 1)
        {
            ReportIncomplete();
            return ImmutableDictionary<CellAddress, WorksheetNote>.Empty;
        }

        var authors = Items(Child(source, "authors"), "author").Take(WorksheetNotes.MaximumCount + 1)
            .Select(item => DecodeSpreadsheetText(item.Value)).ToArray();
        var notes = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetNote>();
        bool rich = false;
        foreach (var entry in Items(Child(source, "commentList"), "comment"))
        {
            package.CheckCancellation();
            var authorIndex = Integer(Attr(entry, "authorId"), -1);
            if (!CellAddress.TryParse(Attr(entry, "ref") ?? "", out var address) ||
                authorIndex < 0 || authorIndex >= authors.Length || Child(entry, "text") is not { } body)
            {
                ReportIncomplete();
                continue;
            }
            string author = authors[authorIndex];
            if (threaded.Contains(address) || WorksheetNotes.IsThreadPlaceholderAuthor(author))
            {
                ReportThreadLoss();
                continue;
            }
            rich |= body.Elements().Any(item => item.Name.LocalName is not ("r" or "t") ||
                item.Name.LocalName == "r" && item.Elements().Any(piece => piece.Name.LocalName != "t"));
            Guid id = Guid.TryParse(Attr(entry, "guid"), out var nativeId) && nativeId != Guid.Empty
                ? nativeId : package.Identity($"sheet:{sheetOrdinal}:note:{address}");
            var note = new WorksheetNote(id, author, DecodeSpreadsheetText(SpreadsheetText(body)), pins.GetValueOrDefault(address));
            int size = note.Author.Length + note.Text.Length;
            if (budget.Ids.Count >= WorksheetNotes.MaximumCount || size > WorksheetNotes.MaximumCharacters - budget.Characters ||
                !WorksheetNotes.IsValid(note) || notes.ContainsKey(address) || !budget.Ids.Add(note.Id))
            {
                ReportIncomplete();
                continue;
            }
            notes.Add(address, note);
            budget.Characters += size;
        }
        if (rich) notices.Add(Loss("XLS-NOTE-RICH-TEXT", commentsPart!, "传统备注保留文字和作者。混合字体、颜色等字符格式随源工作簿保留。"));
        return notes.ToImmutable();

        void ReportIncomplete()
        {
            var location = commentsPart ?? sheetPart;
            if (!notices.Any(item => item.Code == "XLS-NOTE-INCOMPLETE" && item.Location == location))
                notices.Add(Loss("XLS-NOTE-INCOMPLETE", location, "部分传统备注的作者、文字或单元格锚点无法读取，原工作簿保留原始内容。"));
        }

        void ReportThreadLoss()
        {
            if (!notices.Any(item => item.Code == "XLS-THREADED-COMMENTS" && item.Location == sheetPart))
                notices.Add(Loss("XLS-THREADED-COMMENTS", sheetPart, "此处包含现代线程批注。重新生成的副本会失去线程、回复、提及和解决状态。"));
        }
    }

    private static XElement? OptionalNoteXml(PackageReader package, string? part)
    {
        if (part is null) return null;
        try { return package.TryXml(part); }
        catch (XmlException) { return null; }
    }

    private static Dictionary<CellAddress, bool> ReadNoteDrawings(PackageReader package, XElement sheet, string sheetPart,
        out bool incomplete)
    {
        incomplete = false;
        var pins = new Dictionary<CellAddress, bool>();
        var drawing = Child(sheet, "legacyDrawing");
        if (drawing is null) return pins;
        var relation = RelationshipId(drawing);
        var part = relation is null ? null : package.Related(sheetPart, "vmlDrawing", relation);
        var source = OptionalNoteXml(package, part);
        if (source is null)
        {
            incomplete = true;
            return pins;
        }
        foreach (var shape in source.Elements())
        {
            package.CheckCancellation();
            if (shape.Name == NoteVml + "shapetype" || shape.Name == NoteOffice + "shapelayout") continue;
            var client = shape.Element(NoteExcel + "ClientData");
            var address = new CellAddress(Integer(client?.Element(NoteExcel + "Row")?.Value, -1),
                Integer(client?.Element(NoteExcel + "Column")?.Value, -1));
            if (shape.Name != NoteVml + "shape" || Attr(client, "ObjectType") != "Note" || !address.IsValid ||
                !pins.TryAdd(address, client!.Element(NoteExcel + "Visible") is { Value: not ("False" or "false" or "0") }))
                incomplete = true;
        }
        return pins;
    }

    private static XElement? WriteWorksheetNotes(PackageWriter package, Worksheet sheet, int sheetOrdinal,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (sheet.Notes.IsEmpty) return null;
        var entries = sheet.Notes.OrderBy(item => item.Key.Row).ThenBy(item => item.Key.Column).ToArray();
        var authors = entries.Select(entry => entry.Value.Author).Distinct(StringComparer.Ordinal).ToArray();
        var authorIndices = authors.Select((author, index) => (author, index)).ToDictionary(item => item.author, item => item.index, StringComparer.Ordinal);
        var comments = new XElement(S + "comments", new XElement(S + "authors",
            authors.Select(author => Literal(S + "author", EncodeSpreadsheetText(author)))));
        var commentList = new XElement(S + "commentList");
        comments.Add(commentList);

        int fileNumber = sheetOrdinal + 1;
        const string drawingId = "rIdNoteDrawing";
        string commentsFile = $"comments{fileNumber}.xml", vmlFile = $"drawings/vmlDrawing{fileNumber}.vml";
        relationships.Add(("rIdNotes", "comments", "../" + commentsFile));
        relationships.Add((drawingId, "vmlDrawing", "../" + vmlFile));

        int firstBlock = 1 + sheetOrdinal * 32;
        int blockCount = entries.Length / 1024 + 1;
        var drawing = new XElement("xml", new XAttribute(XNamespace.Xmlns + "v", NoteVml),
            new XAttribute(XNamespace.Xmlns + "o", NoteOffice), new XAttribute(XNamespace.Xmlns + "x", NoteExcel),
            new XElement(NoteOffice + "shapelayout", new XAttribute(NoteVml + "ext", "edit"),
                new XElement(NoteOffice + "idmap", new XAttribute(NoteVml + "ext", "edit"),
                    new XAttribute("data", string.Join(',', Enumerable.Range(firstBlock, blockCount))))),
            new XElement(NoteVml + "shapetype", new XAttribute("id", "_x0000_t202"), new XAttribute("coordsize", "21600,21600"),
                new XAttribute(NoteOffice + "spt", 202), new XAttribute("path", "m,l,21600r21600,l21600,xe"),
                new XElement(NoteVml + "stroke", new XAttribute("joinstyle", "miter")),
                new XElement(NoteVml + "path", new XAttribute("gradientshapeok", "t"), new XAttribute(NoteOffice + "connecttype", "rect"))));
        for (int index = 0; index < entries.Length; index++)
        {
            package.CheckCancellation();
            var (address, note) = entries[index];
            commentList.Add(new XElement(S + "comment", new XAttribute("ref", address.ToString()),
                new XAttribute("authorId", authorIndices[note.Author]), new XAttribute("guid", note.Id.ToString("B").ToUpperInvariant()),
                new XElement(S + "text", Literal(S + "t", EncodeSpreadsheetText(note.Text)))));
            drawing.Add(WriteNoteShape(address, note.IsPinned, firstBlock * 1024 + index + 1, index + 1));
        }
        package.Add("xl/" + commentsFile, comments, SheetMime + "comments+xml");
        package.Add("xl/" + vmlFile, drawing, "application/vnd.openxmlformats-officedocument.vmlDrawing");
        return new XElement(S + "legacyDrawing", new XAttribute(R + "id", drawingId));
    }

    private static XElement WriteNoteShape(CellAddress address, bool visible, int shapeId, int zIndex)
    {
        int column = Math.Min(address.Column + 1, CellAddress.ColumnCount - 3);
        int row = Math.Clamp(address.Row - 1, 0, CellAddress.RowCount - 5);
        string anchor = FormattableString.Invariant($"{column}, 15, {row}, 2, {column + 2}, 30, {row + 4}, 4");
        string style = FormattableString.Invariant($"position:absolute;margin-left:{column * 48 + 11}pt;margin-top:{row * 15 + 2}pt;width:112.5pt;height:64pt;z-index:{zIndex};visibility:{(visible ? "visible" : "hidden")}");
        return new XElement(NoteVml + "shape", new XAttribute("id", "_x0000_s" + shapeId.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("type", "#_x0000_t202"), new XAttribute("style", style), new XAttribute("fillcolor", "#ffffe1"),
            new XAttribute(NoteOffice + "insetmode", "auto"), new XElement(NoteVml + "fill", new XAttribute("color2", "#ffffe1")),
            new XElement(NoteVml + "shadow", new XAttribute("on", "t"), new XAttribute("color", "black"), new XAttribute("obscured", "t")),
            new XElement(NoteVml + "path", new XAttribute(NoteOffice + "connecttype", "none")),
            new XElement(NoteVml + "textbox", new XElement("div", new XAttribute("style", "text-align:left"))),
            new XElement(NoteExcel + "ClientData", new XAttribute("ObjectType", "Note"), new XElement(NoteExcel + "MoveWithCells"),
                new XElement(NoteExcel + "SizeWithCells"), new XElement(NoteExcel + "Anchor", anchor),
                new XElement(NoteExcel + "AutoFill", "False"), new XElement(NoteExcel + "Row", address.Row),
                new XElement(NoteExcel + "Column", address.Column), visible ? new XElement(NoteExcel + "Visible") : null));
    }
}
