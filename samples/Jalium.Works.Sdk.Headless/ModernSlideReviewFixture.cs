using System.IO.Compression;
using System.Xml.Linq;

internal static class ModernSlideReviewFixture
{
    internal static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    internal static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    internal static readonly XNamespace Modern = "http://schemas.microsoft.com/office/powerpoint/2018/8/main";
    internal static readonly XNamespace Pc = "http://schemas.microsoft.com/office/powerpoint/2013/main/command";
    internal static readonly XNamespace Ac = "http://schemas.microsoft.com/office/drawing/2013/main/command";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Relationship = "http://schemas.microsoft.com/office/2018/10/relationships/";
    internal const string CommentsPart = "ppt/comments/imported-modern.xml", AuthorsPart = "ppt/authors.xml";
    internal const string SlidePart = "ppt/slides/slide1.xml", CommentRelationId = "rIdFixtureModernComments";
    internal const string FirstBody = "请核对源数据。", FirstReply = "已查阅原始记录。";
    internal const string NativeThreadId = "{12475E08-DFBB-447C-B35D-F17528D102EF}",
        NativeReplyId = "{476489F1-2D14-487D-859E-31F7CDD87525}", NativeAuthorId = "{F9821A17-BFC4-45B8-8B49-E81A16377893}";

    internal static void Attach(ZipArchive package)
    {
        var slide = Read(package, SlidePart);
        var shapeId = (uint)slide.Descendants(P + "sp").First().Element(P + "nvSpPr")!.Element(P + "cNvPr")!.Attribute("id")!;
        var number = (uint)Read(package, "ppt/presentation.xml").Descendants(P + "sldId").First().Attribute("id")!;
        var extensions = slide.Element(P + "extLst");
        if (extensions is null) slide.Add(extensions = new XElement(P + "extLst"));
        extensions.Add(new XElement(P + "ext", new XAttribute("uri", "{6950BFC3-D8DA-4A85-94F7-54DA5524770B}"),
            new XElement(Modern + "commentRel", new XAttribute(R + "id", CommentRelationId))));
        Write(package, SlidePart, slide);
        AddRelationship("ppt/slides/_rels/slide1.xml.rels", CommentRelationId, "comments", "../comments/imported-modern.xml");
        AddRelationship("ppt/_rels/presentation.xml.rels", "rIdFixtureAuthors", "authors", "authors.xml");

        var types = Read(package, "[Content_Types].xml");
        types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + CommentsPart),
            new XAttribute("ContentType", "application/vnd.ms-powerpoint.comments+xml")),
            new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + AuthorsPart),
                new XAttribute("ContentType", "application/vnd.ms-powerpoint.authors+xml")));
        Write(package, "[Content_Types].xml", types);
        Write(package, AuthorsPart, new XElement(Modern + "authorLst", new XElement(Modern + "author",
            new XAttribute("id", NativeAuthorId), new XAttribute("name", "Lin"), new XAttribute("initials", "L"),
            new XAttribute("userId", "lin@example.invalid"), new XAttribute("providerId", ""))));
        Write(package, CommentsPart, new XElement(Modern + "cmLst", new XElement(Modern + "cm",
            new XAttribute("id", NativeThreadId), new XAttribute("authorId", NativeAuthorId),
            new XAttribute("created", "2026-11-27T12:00:00Z"), new XAttribute("status", "resolved"),
            new XElement(Ac + "deMkLst", new XElement(Pc + "docMk"), new XElement(Pc + "sldMk", new XAttribute("sldId", number)),
                new XElement(Ac + "spMk", new XAttribute("id", shapeId))),
            new XElement(Modern + "pos", new XAttribute("x", 12700), new XAttribute("y", 25400)),
            new XElement(Modern + "replyLst", new XElement(Modern + "reply", new XAttribute("id", NativeReplyId),
                new XAttribute("authorId", NativeAuthorId), new XAttribute("created", "2026-11-27T12:01:00Z"), Text(FirstReply))), Text(FirstBody))));

        void AddRelationship(string path, string id, string type, string target)
        {
            var relations = Read(package, path);
            relations.Add(new XElement(relations.Name.Namespace + "Relationship", new XAttribute("Id", id),
                new XAttribute("Type", Relationship + type), new XAttribute("Target", target)));
            Write(package, path, relations);
        }
    }

    internal static XElement Text(string body) => new(Modern + "txBody", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
        new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", body))));

    internal static XElement Read(ZipArchive package, string path)
    {
        using var stream = package.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }

    internal static void Write(ZipArchive package, string path, XElement xml)
    {
        package.GetEntry(path)?.Delete();
        using var stream = package.CreateEntry(path).Open();
        xml.Save(stream);
    }
}
