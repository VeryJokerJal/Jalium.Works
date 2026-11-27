namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private bool VerifyExcerptSeparations(IEnumerable<NativePdfReference> selectedPages)
    {
        HashSet<NativePdfReference>? verified = null;
        HashSet<NativePdfReference>? pageReferences = null;
        foreach (var page in selectedPages)
        {
            if (!GetPageObject(page).TryGetValue("SeparationInfo", out var value)) continue;
            verified ??= [];
            if (verified.Contains(page)) continue;
            pageReferences ??= _pageReferences.ToHashSet();
            var group = ReadExcerptSeparation(value);
            if (!group.Contains(page)) throw Invalid();
            foreach (var member in group)
            {
                if (!pageReferences.Contains(member) || !verified.Add(member)) throw Invalid();
                if (member != page &&
                    !ReadExcerptSeparation(Required(GetPageObject(member), "SeparationInfo")).SequenceEqual(group)) throw Invalid();
            }
        }
        return verified is not null;
    }

    private List<NativePdfReference> ReadExcerptSeparation(NativePdfValueRange value)
    {
        var fields = ReadDictionary(value);
        if (fields.Keys.Any(key => key is not ("Pages" or "DeviceColorant" or "ColorSpace"))) throw Invalid();
        var colorant = Required(fields, "DeviceColorant");
        var cursor = OpenPageValue(colorant, out bool indirect);
        if (cursor.Next == '/')
        {
            if (cursor.ReadName().Length == 0) throw Invalid();
            FinishPageValue(ref cursor, indirect);
        }
        else VerifyExcerptString(colorant);
        if (fields.TryGetValue("ColorSpace", out var space)) VerifyExcerptSeparationColorSpace(space);
        return ReadExcerptReferenceArray(Required(fields, "Pages"));
    }

    private void VerifyExcerptSeparationColorSpace(NativePdfValueRange value)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        cursor.OpenArray();
        string kind = cursor.ReadName();
        if (kind == "Separation") _ = cursor.ReadName();
        else if (kind == "DeviceN")
        {
            var names = OpenPageValue(TakeExcerptValue(ref cursor), out bool indirectNames);
            names.OpenArray();
            _ = names.ReadName();
            while (!names.TryCloseArray()) _ = names.ReadName();
            FinishPageValue(ref names, indirectNames);
        }
        else throw Invalid();
        cursor.SkipValue(); // Alternate color space.
        cursor.SkipValue(); // Tint transform.
        if (!cursor.TryCloseArray())
        {
            if (kind != "DeviceN") throw Invalid();
            _ = ReadDictionary(TakeExcerptValue(ref cursor));
            if (!cursor.TryCloseArray()) throw Invalid();
        }
        FinishPageValue(ref cursor, indirect);
    }
}
