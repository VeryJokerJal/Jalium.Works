namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private HashSet<NativePdfReference> ReadExcerptValidationStore(NativePdfValueRange value)
    {
        var fields = ReadDictionary(value);
        var omitted = new HashSet<NativePdfReference>();
        TrackIndirect(value);
        foreach (var (key, field) in fields)
        {
            switch (key)
            {
                case "Type":
                    if (ReadName(field) != "DSS") throw Invalid();
                    break;
                case "Certs":
                case "CRLs":
                case "OCSPs":
                    TrackIndirect(field);
                    foreach (var reference in ReadExcerptReferenceArray(field))
                    {
                        var payload = ReadExcerptInlineStream(reference);
                        if (payload.End == payload.Start) throw Invalid();
                        omitted.Add(reference);
                    }
                    break;
                case "VRI":
                    if (ReadDictionary(field).Count != 0) throw Invalid();
                    TrackIndirect(field);
                    break;
                default:
                    throw Invalid();
            }
        }
        return omitted;

        void TrackIndirect(NativePdfValueRange field)
        {
            if (CursorFor(field).AtReference) omitted.Add(ReadReference(field));
        }
    }
}
