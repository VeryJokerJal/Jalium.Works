using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record WordCitationParagraphChange(int Position, TextParagraph Before, TextParagraph After)
{
    internal static bool CanPatch(TextParagraph before, TextParagraph after) =>
        before.Links.IsEmpty && after.Links.IsEmpty && before.Bookmarks.IsEmpty && after.Bookmarks.IsEmpty &&
        after with { Runs = before.Runs, Fields = before.Fields, Links = before.Links, Bookmarks = before.Bookmarks } == before &&
        !after.Fields.IsEmpty && before.Fields.All(IsCitation) && after.Fields.All(IsCitation) &&
        before.Fields.All(field => after.Fields.Any(current => current.Id == field.Id)) &&
        WordBodySave.CanWriteRuns(after.Runs) && Outside(before).SequenceEqual(Outside(after));

    internal static string OutsideText(TextParagraph paragraph) => string.Concat(Outside(paragraph).Select(run => run.Text));

    private static bool IsCitation(TextField field) => field.Definition is { HasResult: true, Arguments.IsEmpty: true } &&
        field.ResultFields.IsEmpty && TextBibliography.IsCitation(field.Definition.Code);

    private static IEnumerable<TextRun> Outside(TextParagraph paragraph)
    {
        var runs = new List<TextRun>();
        int field = 0;
        foreach (var (at, run, _) in TextNavigation.Segments(paragraph))
        {
            while (field < paragraph.Fields.Length && paragraph.Fields[field].Start + paragraph.Fields[field].Length <= at) field++;
            if (run.Text.Length == 0 || field < paragraph.Fields.Length && paragraph.Fields[field].Start <= at) continue;
            if (runs.LastOrDefault() is { } prior && prior.Format == run.Format)
                runs[^1] = prior with { Text = prior.Text + run.Text };
            else runs.Add(run);
        }
        return runs;
    }
}

internal static partial class OpenXmlFormat
{
    private static bool CanPatchWordCitations(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        var plain = paragraph.Elements().Where(node => !TryWordCitationControl(node, out _)).ToArray();
        return plain.All(node => node.Name == ns + "pPr" || node.Name == ns + "proofErr" && node.IsEmpty ||
                node.Name == ns + "r" &&
                    (node.Element(ns + "rPr") is not { } format || format.Element(ns + "rPrChange") is null)) &&
            ReadNativeDirectoryMarks(paragraph, plain) is { Marks.Count: 0 } && plain.Length != paragraph.Elements().Count();
    }

    private static void PatchWordCitations(XElement paragraph, WordCitationParagraphChange row, Action<string, Guid> identify,
        Func<int> allocateControlId)
    {
        var ns = paragraph.Name.Namespace;
        var controls = paragraph.Elements(ns + "sdt").Select(node => (Control: node,
            Citation: TryWordCitationControl(node, out var citation) ? citation : null)).ToArray();
        if (controls.Length != row.Before.Fields.Length) throw InvalidParagraph();
        var native = new Dictionary<Guid, (XElement Control, NativeWordCitation Citation, TextField Field)>();
        for (int index = 0; index < controls.Length; index++)
        {
            var (control, citation) = controls[index];
            var field = row.Before.Fields[index];
            if (citation is null || citation.Code != field.Definition.Code ||
                string.Concat(citation.Cache.SelectMany(run => run.Elements().Where(node => node.Name != ns + "rPr")
                    .Select(node => WordDirectoryText(node, ns)))) != row.Before.Text.Substring(field.Start, field.Length))
                throw InvalidParagraph();
            native.Add(field.Id, (control, citation, field));
            control.Remove();
        }
        var original = ReadNativeDirectoryMarks(paragraph);
        if (original is null || original.Marks.Count != 0 || original.Text != WordCitationParagraphChange.OutsideText(row.Before))
            throw InvalidParagraph();

        int removed = 0;
        var insertions = new SortedDictionary<int, List<XElement>>();
        for (int index = 0; index < row.After.Fields.Length; index++)
        {
            var field = row.After.Fields[index];
            int offset = field.Start - removed;
            removed += field.Length;
            identify(FieldKey(row.After.Id, index), field.Id);
            if (!insertions.TryGetValue(offset, out var nodes)) insertions.Add(offset, nodes = []);
            var runs = TextNavigation.Segments(row.After).Where(segment =>
                segment.Offset >= field.Start && segment.Offset < field.Start + field.Length).Select(segment => segment.Run).ToArray();
            if (native.TryGetValue(field.Id, out var old))
            {
                var citation = old.Citation;
                if (citation.Code != field.Definition.Code)
                {
                    citation.Instruction[0].ReplaceWith(new XElement(ns + "r", Literal(ns + "instrText", field.Definition.Code)));
                    foreach (var part in citation.Instruction.Skip(1)) part.Remove();
                }
                citation.Begin.Element(ns + "fldChar")!.SetAttributeValue(ns + "dirty", field.Definition.Dirty ? "1" : null);
                if (row.Before.Text.AsSpan(old.Field.Start, old.Field.Length).SequenceEqual(row.After.Text.AsSpan(field.Start, field.Length)))
                {
                    nodes.Add(old.Control);
                    continue;
                }
                foreach (var cacheRun in citation.Cache) cacheRun.Remove();
                citation.End.AddBeforeSelf(runs.Select(run => InWordNamespace(WriteProofedRun(run, new(null, true)), ns)));
                nodes.Add(old.Control);
            }
            else
            {
                var run = new XElement(W + "p", WordFieldWriter.NativeMarker("begin", field.Definition),
                    new XElement(W + "r", Literal(W + "instrText", field.Definition.Code)), WordFieldWriter.NativeMarker("separate"),
                    runs.Select(run => WriteProofedRun(run, new(null, true))), WordFieldWriter.NativeMarker("end"));
                WrapWordCitations(run, allocateControlId);
                nodes.AddRange(InWordNamespace(run, ns).Elements());
            }
        }
        foreach (var (offset, nodes) in insertions.Reverse()) InsertDirectoryAt(paragraph, original, offset, nodes);

    }
}
