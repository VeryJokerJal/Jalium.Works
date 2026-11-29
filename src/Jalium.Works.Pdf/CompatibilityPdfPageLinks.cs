using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Pdf;

internal sealed partial class CompatibilityPdfNavigationReader
{
    internal ImmutableArray<NativePdfPageLink> ReadPageLinks(ImmutableArray<byte> bytes, int pageNumber, ReadOnlyMemory<char>? password)
    {
        using var input = new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false);
        bool asked = false;
        PdfDocument? opened;
        try
        {
            opened = PdfFileReader.Open(input, password is { } supplied ? new string(supplied.Span) : null,
                PdfDocumentOpenMode.Import, args => { asked = true; args.Abort = true; });
        }
        catch (PdfReaderException) when (asked)
        {
            throw password.HasValue ? PdfAccessException.RejectedPassword() : PdfAccessException.RequiresPassword();
        }
        using var file = opened;
        _token.ThrowIfCancellationRequested();
        if (asked || file is null || !password.HasValue && PdfInputSecurity.IsEncrypted(file))
            throw password.HasValue ? PdfAccessException.RejectedPassword() : PdfAccessException.RequiresPassword();
        if (pageNumber < 1 || pageNumber > file.PageCount) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        var page = file.Pages[pageNumber - 1];
        if (Direct(page.Elements["/Annots"]) is not PdfArray { Elements.Count: > 0 } annotations) return [];

        InitializePageIndex(file);
        var catalog = file.Internals.Catalog.Elements;
        try { ReadNamedDestinations(Dictionary(Dictionary(catalog["/Names"])?.Elements["/Dests"]), Dictionary(catalog["/Dests"])); }
        catch (InvalidDataException) { }
        string? baseAddress = LinkText(Dictionary(catalog["/URI"])?.Elements["/Base"]);
        var box = VisiblePageBounds(page);
        int rotation = (page.Rotate % 360 + 360) % 360;
        string? order = Direct(page.Elements["/Tabs"]) is PdfName tabOrder ? tabOrder.Value.TrimStart('/') : null;
        var links = new List<NativePdfPageLink>();
        var references = new Dictionary<PdfObjectID, int>();
        int remainingRegions = NativePdfLinkGeometry.MaximumPageRegions;
        int count = Math.Min(annotations.Elements.Count, NativePdfLinkGeometry.MaximumAnnotations);
        for (int index = 0; index < count && remainingRegions > 0; index++)
        {
            _token.ThrowIfCancellationRequested();
            var entry = annotations.Elements[index];
            if (Dictionary(entry) is not { } annotation ||
                ReadLink(annotation, index, box, rotation, baseAddress) is not { } link || link.Regions.Length > remainingRegions)
                continue;
            links.Add(link);
            remainingRegions -= link.Regions.Length;
            if (order == "S" && entry is PdfReference reference)
                references.TryAdd(reference.ObjectID, index);
        }
        return NativePdfLinkGeometry.Order(links, order, StructuralOrder(Dictionary(catalog["/StructTreeRoot"]), references));
    }

    private NativePdfPageLink? ReadLink(PdfDictionary annotation, int index, NativePdfBox crop, int rotation, string? baseAddress)
    {
        var fields = annotation.Elements;
        if (Direct(fields["/Subtype"]) is not PdfName { Value: "/Link" } || fields.ContainsKey("/OC") || fields.ContainsKey("/AA") ||
            Direct(fields["/F"]) is PdfInteger flags && (flags.Value & NativePdfLinkGeometry.HiddenFlags) != 0 ||
            Direct(fields["/Rect"]) is not PdfArray { Elements.Count: 4 } bounds)
            return null;
        PdfPageDestination? target = null;
        Uri? address = null;
        var destination = fields["/Dest"];
        var actionValue = fields["/A"];
        if ((destination is null) == (actionValue is null)) return null;
        if (destination is not null) target = ResolveTarget(destination);
        else if (Dictionary(actionValue) is { } action && !action.Elements.ContainsKey("/Next"))
        {
            if (Direct(action.Elements["/S"]) is PdfName { Value: "/GoTo" })
                target = ResolveTarget(action.Elements["/D"]);
            else if (Direct(action.Elements["/S"]) is PdfName { Value: "/URI" })
                address = NativePdfLinkGeometry.Address(LinkText(action.Elements["/URI"]), baseAddress);
        }
        if (target is null && address is null) return null;

        double x1 = Number(bounds.Elements[0]), y1 = Number(bounds.Elements[1]);
        double x2 = Number(bounds.Elements[2]), y2 = Number(bounds.Elements[3]);
        var rectangle = new NativePdfBox(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
        double[] points = Direct(fields["/QuadPoints"]) is PdfArray quads && quads.Elements.Count <= NativePdfLinkGeometry.MaximumQuads * 8
            ? [.. quads.Elements.Select(Number)] : [];
        var regions = NativePdfLinkGeometry.Project(crop, rotation, rectangle, points);
        if (regions.IsEmpty) return null;
        return new(index, NativePdfLinkGeometry.Label(LinkText(fields["/Contents"])), regions,
            target is null ? null : new(target.PageNumber, target.Left, target.Top), address);
    }

    private Dictionary<int, int>? StructuralOrder(PdfDictionary? root, Dictionary<PdfObjectID, int> references)
    {
        if (root is null || references.Count == 0) return null;
        var rank = new Dictionary<int, int>();
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        _remaining = MaximumEntries;
        try { Visit(root.Elements["/K"], 0); }
        catch (InvalidDataException) { }
        return rank;

        void Visit(PdfItem? item, int depth)
        {
            if (rank.Count == references.Count) return;
            CheckBudget(depth);
            if (Direct(item) is not PdfObject value || !seen.Add(value)) return;
            if (value is PdfArray children)
            {
                foreach (PdfItem child in children.Elements)
                {
                    Visit(child, depth + 1);
                    if (rank.Count == references.Count) break;
                }
            }
            else if (value is PdfDictionary node)
            {
                if (Direct(node.Elements["/Type"]) is PdfName { Value: "/OBJR" } &&
                    node.Elements["/Obj"] is PdfReference source && references.TryGetValue(source.ObjectID, out int index))
                    rank.TryAdd(index, rank.Count);
                Visit(node.Elements["/K"], depth + 1);
            }
        }
    }

    private static string? LinkText(PdfItem? item) => (Direct(item) as PdfString)?.Value;

    private static double Number(PdfItem? item) => Direct(item) switch
    {
        PdfInteger number => number.Value,
        PdfReal number => number.Value,
        _ => double.NaN
    };
}
