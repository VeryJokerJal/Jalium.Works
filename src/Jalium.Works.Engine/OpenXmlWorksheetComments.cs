using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ThreadedCommentRelationship = "http://schemas.microsoft.com/office/2017/10/relationships/threadedComment";
    private const string CommentPersonRelationship = "http://schemas.microsoft.com/office/2017/10/relationships/person";
    private const string ThreadedCommentMime = "application/vnd.ms-excel.threadedcomments+xml";
    private const string CommentPersonMime = "application/vnd.ms-excel.person+xml";
    private static readonly XNamespace ThreadedSpreadsheet = "http://schemas.microsoft.com/office/spreadsheetml/2018/threadedcomments";

    private static ImmutableDictionary<Guid, WorksheetCommentPerson> ReadWorkbookCommentPeople(PackageReader package,
        string workbookPart, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var people = ImmutableDictionary.CreateBuilder<Guid, WorksheetCommentPerson>();
        int relationships = package.RelationshipTypes(workbookPart).Count(type => type == "person");
        if (relationships == 0) return people.ToImmutable();
        string? part = package.Related(workbookPart, CommentPersonRelationship);
        var source = OptionalNoteXml(package, part);
        if (source?.Name != ThreadedSpreadsheet + "personList")
        {
            ReportWorksheetThreadLoss(notices, part ?? workbookPart);
            return people.ToImmutable();
        }
        bool lost = relationships != 1 || !HasOnlyAttributes(source);
        foreach (var person in source.Elements())
        {
            package.CheckCancellation();
            if (people.Count >= WorksheetCommentRules.MaximumPeople) { lost = true; break; }
            if (person.Name != ThreadedSpreadsheet + "person" || !Guid.TryParse(Attr(person, "id"), out var id))
            { lost = true; continue; }
            var entry = new WorksheetCommentPerson(id, CommentText(person, "displayName") ?? "",
                CommentText(person, "userId"), CommentText(person, "providerId"));
            if (!WorksheetCommentRules.IsValidPerson(entry) || !people.TryAdd(id, entry) || person.HasElements ||
                !HasOnlyAttributes(person, "id", "displayName", "userId", "providerId"))
                lost = true;
        }
        if (lost) ReportWorksheetThreadLoss(notices, part ?? workbookPart);
        return people.ToImmutable();
    }

    private static ImmutableDictionary<CellAddress, WorksheetCommentThread> ReadWorksheetThreads(PackageReader package,
        string sheetPart, IReadOnlyDictionary<Guid, CellAddress> placeholderAnchors,
        ImmutableDictionary<Guid, WorksheetCommentPerson> people, WorksheetCommentRules.Budget budget,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var threads = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetCommentThread>();
        int relationships = package.RelationshipTypes(sheetPart).Count(type => type == "threadedComment");
        if (relationships == 0) return threads.ToImmutable();
        string? part = package.Related(sheetPart, ThreadedCommentRelationship);
        var source = OptionalNoteXml(package, part);
        if (source?.Name != ThreadedSpreadsheet + "ThreadedComments")
        {
            ReportWorksheetThreadLoss(notices, sheetPart);
            return threads.ToImmutable();
        }

        bool lost = relationships != 1 || !HasOnlyAttributes(source);
        var messages = new Dictionary<Guid, (WorksheetCommentMessage Message, CellAddress? Address, int Order)>();
        int order = 0;
        foreach (var item in source.Elements())
        {
            package.CheckCancellation();
            if (order++ >= WorksheetCommentRules.MaximumMessages) { lost = true; break; }
            if (item.Name != ThreadedSpreadsheet + "threadedComment" || ReadCommentMessage(item, ref lost) is not { } message)
            { lost = true; continue; }
            var cell = CellAddress.TryParse(Attr(item, "ref") ?? "", out var address) ? address : (CellAddress?)null;
            if (!messages.TryAdd(message.Id, (message, cell, order))) lost = true;
        }
        var children = messages.Values.Where(item => item.Message.ParentId is not null)
            .ToLookup(item => item.Message.ParentId!.Value);
        int joined = 0;
        foreach (var (root, address, _) in messages.Values.Where(item => item.Message.ParentId is null))
        {
            package.CheckCancellation();
            CellAddress? anchor = placeholderAnchors.TryGetValue(root.Id, out var relocated) ? relocated : address;
            if (anchor is not { } cell || threads.ContainsKey(cell)) { lost = true; continue; }

            var replies = ImmutableArray.CreateBuilder<WorksheetCommentMessage>();
            var pending = new PriorityQueue<WorksheetCommentMessage, int>();
            QueueReplies(root.Id);
            while (pending.TryDequeue(out var reply, out _))
            {
                package.CheckCancellation();
                replies.Add(reply);
                QueueReplies(reply.Id);
            }
            var thread = new WorksheetCommentThread(root) { Replies = replies.ToImmutable() };
            if (!budget.TryAdd(thread, people)) { lost = true; continue; }
            threads.Add(cell, thread);
            joined += 1 + replies.Count;

            void QueueReplies(Guid messageId)
            {
                foreach (var (reply, _, position) in children[messageId]) pending.Enqueue(reply, position);
            }
        }
        if (lost || joined != messages.Count) ReportWorksheetThreadLoss(notices, sheetPart);
        return threads.ToImmutable();
    }

    private static WorksheetCommentMessage? ReadCommentMessage(XElement item, ref bool lost)
    {
        if (!Guid.TryParse(Attr(item, "id"), out var id) ||
            !Guid.TryParse(Attr(item, "personId"), out var person))
            return null;
        Guid? parent = null;
        if (Attr(item, "parentId") is { } input)
        {
            if (!Guid.TryParse(input, out var parsed)) return null;
            parent = parsed;
        }
        DateTimeOffset? created = null;
        if (Attr(item, "dT") is { } time)
        {
            if (!DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return null;
            created = parsed;
        }
        if (Attr(item, "done") is { } done && done is not ("0" or "1" or "false" or "true")) return null;
        var text = item.Element(ThreadedSpreadsheet + "text");
        var mentionsElement = item.Element(ThreadedSpreadsheet + "mentions");
        lost |= item.Elements().Any(child => child != text && child != mentionsElement) ||
            !HasOnlyAttributes(item, "id", "parentId", "personId", "ref", "dT", "done") ||
            text is not null && (text.HasElements || text.Attributes().Any(attribute =>
                !attribute.IsNamespaceDeclaration && attribute.Name != XNamespace.Xml + "space")) ||
            mentionsElement is not null && !HasOnlyAttributes(mentionsElement);
        var mentions = ImmutableArray.CreateBuilder<WorksheetCommentMention>();
        foreach (var mention in mentionsElement?.Elements() ?? [])
        {
            if (mentions.Count >= WorksheetCommentRules.MaximumMentions) return null;
            if (mention.Name != ThreadedSpreadsheet + "mention" || !Guid.TryParse(Attr(mention, "mentionId"), out var mentionId) ||
                !Guid.TryParse(Attr(mention, "mentionpersonId"), out var mentioned) ||
                !int.TryParse(Attr(mention, "startIndex"), NumberStyles.None, CultureInfo.InvariantCulture, out int start) ||
                !int.TryParse(Attr(mention, "length"), NumberStyles.None, CultureInfo.InvariantCulture, out int length))
            { lost = true; continue; }
            lost |= mention.HasElements || !HasOnlyAttributes(mention, "mentionId", "mentionpersonId", "startIndex", "length");
            mentions.Add(new(mentionId, mentioned, start, length));
        }
        return new WorksheetCommentMessage(id, person, DecodeSpreadsheetText(text?.Value ?? ""),
            created, parent, Flag(item, "done")) { Mentions = mentions.ToImmutable() };
    }

    private static string? CommentText(XElement element, string name) =>
        Attr(element, name) is { } value ? DecodeSpreadsheetText(value) : null;

    private static void ReportWorksheetThreadLoss(ImmutableArray<CompatibilityNotice>.Builder notices, string part)
    {
        if (!notices.Any(notice => notice.Code == "XLS-THREADED-COMMENTS" && notice.Location == part))
            notices.Add(Loss("XLS-THREADED-COMMENTS", part, "部分线程批注、参与者或附加内容无法完整重写，原工作簿保留相应数据。"));
    }

    private static string ThreadGuid(Guid value) => value.ToString("B").ToUpperInvariant();

    private static void WriteWorkbookCommentPeople(PackageWriter package, WorkbookDocument workbook,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (workbook.CommentPeople.IsEmpty) return;
        const string path = "persons/person.xml";
        relationships.Add(("rIdCommentPeople", CommentPersonRelationship, path));
        package.Add("xl/" + path, new XElement(ThreadedSpreadsheet + "personList",
            workbook.CommentPeople.Values.OrderBy(person => person.Id).Select(person => new XElement(ThreadedSpreadsheet + "person",
                new XAttribute("id", ThreadGuid(person.Id)), new XAttribute("displayName", EncodeSpreadsheetText(person.DisplayName)),
                person.UserId is { } user ? new XAttribute("userId", EncodeSpreadsheetText(user)) : null,
                person.ProviderId is { } provider ? new XAttribute("providerId", EncodeSpreadsheetText(provider)) : null))),
            CommentPersonMime);
    }

    private static void WriteWorksheetThreads(PackageWriter package, Worksheet sheet, int ordinal,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (sheet.CommentThreads.IsEmpty) return;
        string path = $"threadedComments/threadedComment{ordinal + 1}.xml";
        relationships.Add(("rIdThreadedComments", ThreadedCommentRelationship, "../" + path));
        package.Add("xl/" + path, new XElement(ThreadedSpreadsheet + "ThreadedComments",
            sheet.CommentThreads.OrderBy(entry => entry.Key.Row).ThenBy(entry => entry.Key.Column)
                .SelectMany(entry => entry.Value.Replies.Prepend(entry.Value.Root).Select(message => WriteMessage(entry.Key, message)))),
            ThreadedCommentMime);

        XElement WriteMessage(CellAddress cell, WorksheetCommentMessage message)
        {
            package.CheckCancellation();
            return new(ThreadedSpreadsheet + "threadedComment",
                new XAttribute("ref", cell.ToString()), new XAttribute("id", ThreadGuid(message.Id)),
                new XAttribute("personId", ThreadGuid(message.PersonId)),
                message.ParentId is { } parent ? new XAttribute("parentId", ThreadGuid(parent)) : null,
                message.CreatedAt is { } time ? new XAttribute("dT", XmlConvert.ToString(time.UtcDateTime, XmlDateTimeSerializationMode.Utc)) : null,
                message.Resolved ? new XAttribute("done", "1") : null,
                Literal(ThreadedSpreadsheet + "text", EncodeSpreadsheetText(message.Text)),
                message.Mentions.IsEmpty ? null : new XElement(ThreadedSpreadsheet + "mentions",
                    message.Mentions.OrderBy(item => item.StartIndex).Select(item => new XElement(ThreadedSpreadsheet + "mention",
                        new XAttribute("mentionId", ThreadGuid(item.Id)), new XAttribute("mentionpersonId", ThreadGuid(item.PersonId)),
                        new XAttribute("startIndex", item.StartIndex), new XAttribute("length", item.Length)))));
        }
    }
}
