namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private NativePdfValueRange ReadExcerptInlineStream(NativePdfReference reference)
    {
        var stream = ReadObject(reference);
        if (stream.Stream is not { } data || stream.Fields.Keys.Any(key => key is "F" or "FFilter" or "FDecodeParms")) throw Invalid();
        return data;
    }

    private void VerifyExcerptMetadata(NativePdfValueRange value)
    {
        var metadata = ReadObject(ReadReference(value));
        if (metadata.Stream is null || ReadName(Required(metadata.Fields, "Subtype")) != "XML" ||
            metadata.Fields.Keys.Any(key => key is "F" or "FFilter" or "FDecodeParms")) throw Invalid();
    }

    private void VerifyExcerptViewports(NativePdfValueRange value)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        cursor.OpenArray();
        while (!cursor.TryCloseArray())
        {
            var viewport = ReadDictionary(TakeExcerptValue(ref cursor));
            if (viewport.TryGetValue("Type", out var type) && ReadName(type) != "Viewport") throw Invalid();
            _ = ReadBox(Required(viewport, "BBox"));
            if (viewport.TryGetValue("Name", out var name)) VerifyExcerptString(name);
            if (viewport.TryGetValue("Measure", out var measure)) _ = ReadDictionary(measure);
            if (viewport.TryGetValue("PtData", out var points)) _ = ReadDictionary(points);
        }
        FinishPageValue(ref cursor, indirect);
    }

    private void VerifyExcerptCollection(NativePdfValueRange value)
    {
        var collection = ReadDictionary(value);
        if (collection.TryGetValue("Type", out var type) && ReadName(type) != "Collection") throw Invalid();
        if (collection.TryGetValue("Schema", out var schema)) _ = ReadDictionary(schema);
        if (collection.TryGetValue("D", out var initialFile)) VerifyExcerptString(initialFile);
    }

    private bool VerifyExcerptXfa(NativePdfValueRange value, HashSet<NativePdfReference>? dynamicXfaStreams)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        if (cursor.Next != '[') return HasData(ReadReference(value));

        bool hasData = false;
        cursor.OpenArray();
        while (!cursor.TryCloseArray())
        {
            VerifyExcerptString(TakeExcerptValue(ref cursor), allowIndirect: false);
            hasData |= HasData(cursor.ReadReference());
        }
        FinishPageValue(ref cursor, indirect);
        return hasData;

        bool HasData(NativePdfReference reference)
        {
            dynamicXfaStreams?.Add(reference);
            var data = ReadExcerptInlineStream(reference);
            return data.End > data.Start;
        }
    }

    private void VerifyExcerptBasePageContent(Dictionary<string, NativePdfValueRange> page)
    {
        if (!page.TryGetValue("Contents", out var value)) return;
        var cursor = OpenPageValue(value, out bool indirect);
        if (cursor.TryKeyword("null"u8))
            FinishPageValue(ref cursor, indirect);
        else if (cursor.Next == '[')
        {
            cursor.OpenArray();
            while (!cursor.TryCloseArray()) _ = ReadExcerptInlineStream(cursor.ReadReference());
            FinishPageValue(ref cursor, indirect);
        }
        else _ = ReadExcerptInlineStream(ReadReference(value));
    }

    private NativePdfReference ReadExcerptPartRoot(NativePdfValueRange rootValue)
    {
        var rootReference = ReadReference(rootValue);
        var root = ReadNonstreamObject(rootReference);
        if (root.TryGetValue("Type", out var type) && ReadName(type) != "DPartRoot") throw Invalid();
        var top = ReadNonstreamObject(ReadReference(Required(root, "DPartRootNode")));
        if (ReadReference(Required(top, "Parent")) != rootReference) throw Invalid();
        return rootReference;
    }

    private void VerifyExcerptPagePart(NativePdfValueRange value, NativePdfReference? root)
    {
        if (root is null) throw Invalid();
        var part = ReadReference(value);
        for (int depth = 0; depth < MaximumPageDepth; depth++)
        {
            var node = ReadNonstreamObject(part);
            if (node.TryGetValue("Type", out var type) && ReadName(type) != "DPart") throw Invalid();
            part = ReadReference(Required(node, "Parent"));
            if (part == root) return;
        }
        throw Invalid();
    }
}
