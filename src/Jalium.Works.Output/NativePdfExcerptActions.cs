namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private void VerifyExcerptNames(NativePdfValueRange names)
    {
        int remaining = MaximumExcerptFields;
        foreach (var (key, value) in ReadDictionary(names))
        {
            if (key is "Dests" or "EmbeddedFiles") continue;
            bool scripts = key == "JavaScript";
            // Catalog name trees are omitted from excerpts. Inspect their index without opening
            // the discarded appearances, templates, web capture payloads, or media.
            if (!scripts && key is not ("AP" or "Pages" or "Templates" or "IDS" or "URLs" or "URLS" or
                    "AlternatePresentations" or "Renditions")) throw Invalid();
            var visited = new HashSet<NativePdfReference>();
            VisitNode(value, 0);

            void VisitNode(NativePdfValueRange node, int depth)
            {
                if (depth >= MaximumPageDepth || remaining-- <= 0) throw Invalid();
                if (CursorFor(node).AtReference && !visited.Add(ReadReference(node))) throw Invalid();
                var fields = ReadDictionary(node);
                if (fields.TryGetValue("Limits", out var limits))
                {
                    var range = OpenPageValue(limits, out bool limitsIndirect);
                    range.OpenArray();
                    VerifyExcerptString(TakeExcerptValue(ref range), allowIndirect: false);
                    VerifyExcerptString(TakeExcerptValue(ref range), allowIndirect: false);
                    if (!range.TryCloseArray()) throw Invalid();
                    FinishPageValue(ref range, limitsIndirect);
                }
                if (fields.TryGetValue("Kids", out var kids))
                {
                    if (fields.ContainsKey("Names")) throw Invalid();
                    var children = OpenPageValue(kids, out bool kidsIndirect);
                    children.OpenArray();
                    while (!children.TryCloseArray())
                    {
                        var child = TakeExcerptValue(ref children);
                        if (!CursorFor(child).AtReference) throw Invalid();
                        VisitNode(child, depth + 1);
                    }
                    FinishPageValue(ref children, kidsIndirect);
                    return;
                }
                var pairs = OpenPageValue(Required(fields, "Names"), out bool indirect);
                pairs.OpenArray();
                while (!pairs.TryCloseArray())
                {
                    if (remaining-- <= 0) throw Invalid();
                    var name = TakeExcerptValue(ref pairs);
                    VerifyExcerptString(name, allowIndirect: false);
                    var entry = TakeExcerptValue(ref pairs);
                    if (scripts) VerifyExcerptAction(entry, scriptRequired: true);
                    else if (CursorFor(entry).AtReference) _ = GetEntry(ReadReference(entry));
                }
                FinishPageValue(ref pairs, indirect);
            }
        }
    }

    private void VerifyExcerptOpenAction(NativePdfValueRange action)
    {
        var cursor = OpenPageValue(action, out bool indirect);
        if (cursor.Next != '[')
        {
            VerifyExcerptAction(action);
            return;
        }
        cursor.SkipValue();
        FinishPageValue(ref cursor, indirect);
    }

    private bool VerifyExcerptAdditionalActions(NativePdfValueRange actions, bool document)
    {
        var fields = ReadDictionary(actions);
        foreach (var (eventName, value) in fields)
        {
            bool known = document ? eventName is "WC" or "WS" or "DS" or "WP" or "DP" : eventName is "O" or "C";
            if (!known) throw Invalid();
            VerifyExcerptAction(value);
        }
        return fields.Count != 0;
    }

    private void VerifyExcerptAction(NativePdfValueRange action, bool scriptRequired = false)
    {
        var ancestors = new HashSet<NativePdfReference>();
        int count = 0;
        Visit(action, 0);

        void Visit(NativePdfValueRange entry, int depth)
        {
            if (depth >= MaximumPageDepth || ++count > MaximumExcerptFields) throw Invalid();
            NativePdfReference? reference = CursorFor(entry).AtReference ? ReadReference(entry) : null;
            if (reference is { } target && !ancestors.Add(target)) throw Invalid();
            var fields = ReadDictionary(entry);
            if (fields.TryGetValue("Type", out var type) && ReadName(type) != "Action") throw Invalid();
            string actionType = ReadName(Required(fields, "S"));
            if (depth == 0 && scriptRequired && actionType != "JavaScript") throw Invalid();
            // Copied pages never inherit document, page or presentation actions.
            switch (actionType)
            {
                case "JavaScript":
                    VerifyExcerptActionScript(Required(fields, "JS"));
                    break;
                case "URI":
                    VerifyExcerptString(Required(fields, "URI"));
                    break;
                case "Named":
                    _ = ReadName(Required(fields, "N"));
                    break;
                case "GoTo":
                    _ = Required(fields, "D");
                    break;
                case "GoToR":
                    _ = Required(fields, "D");
                    _ = Required(fields, "F");
                    break;
                case "SetOCGState":
                    var state = OpenPageValue(Required(fields, "State"), out bool indirect);
                    if (state.Next != '[') throw Invalid();
                    state.SkipValue();
                    FinishPageValue(ref state, indirect);
                    break;
                default:
                    throw Invalid();
            }
            if (fields.TryGetValue("Next", out var next))
            {
                var cursor = OpenPageValue(next, out bool arrayIndirect);
                if (cursor.Next == '[')
                {
                    cursor.OpenArray();
                    while (!cursor.TryCloseArray()) Visit(TakeExcerptValue(ref cursor), depth + 1);
                    FinishPageValue(ref cursor, arrayIndirect);
                }
                else Visit(next, depth + 1);
            }
            if (reference is { } visited) ancestors.Remove(visited);
        }
    }

    private void VerifyExcerptActionScript(NativePdfValueRange script)
    {
        var cursor = OpenPageValue(script, out bool indirect);
        if (!indirect || !cursor.AtDictionary)
        {
            VerifyExcerptString(script);
            return;
        }
        _ = ReadExcerptInlineStream(ReadReference(script));
    }

    private void VerifyExcerptPresentation(NativePdfValueRange presentation)
    {
        var visited = new HashSet<NativePdfReference>();
        Visit(presentation, 0);

        void Visit(NativePdfValueRange value, int depth)
        {
            if (depth >= MaximumPageDepth || visited.Count >= MaximumExcerptFields) throw Invalid();
            if (CursorFor(value).AtReference && !visited.Add(ReadReference(value))) return;
            var node = ReadDictionary(value);
            if (node.TryGetValue("Type", out var type) && ReadName(type) != "NavNode") throw Invalid();
            if (node.TryGetValue("NA", out var forward)) VerifyExcerptAction(forward);
            if (node.TryGetValue("PA", out var backward)) VerifyExcerptAction(backward);
            if (node.TryGetValue("Next", out var next)) Visit(next, depth + 1);
            if (node.TryGetValue("Prev", out var previous)) Visit(previous, depth + 1);
        }
    }

    private static NativePdfValueRange TakeExcerptValue(ref NativePdfStructureCursor cursor)
    {
        cursor.SkipTrivia();
        int start = cursor.Position;
        cursor.SkipValue();
        return new(start, cursor.Position);
    }
}
