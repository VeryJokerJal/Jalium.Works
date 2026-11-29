using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadPageLinks(ReadOnlyMemory<byte> bytes, int pageNumber,
        out ImmutableArray<NativePdfPageLink> links, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        links = [];
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            links = ReadNavigationGraph(bytes, token).ReadLinks(pageNumber);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private sealed partial class NavigationGraph
    {
        internal ImmutableArray<NativePdfPageLink> ReadLinks(int pageNumber)
        {
            if (pageNumber < 1 || pageNumber > _source._pages.Count)
                throw new ArgumentOutOfRangeException(nameof(pageNumber));
            int pageIndex = pageNumber - 1;
            var fields = _source.GetPageObject(_source._pageReferences[pageIndex]);
            if (!fields.TryGetValue("Annots", out var annotations)) return [];
            var cursor = _source.OpenPageValue(annotations, out _);
            if (cursor.Next != '[') return [];
            cursor.OpenArray();
            if (cursor.TryCloseArray()) return [];

            InitializePageIndex();
            // A damaged optional name tree should not hide direct destinations or URI actions.
            try { ReadNamedDestinations(); }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException) { }
            string? baseAddress = ReadBaseAddress();
            var page = _source._pages[pageIndex];
            string? tabOrder = TryReadLinkName(fields, "Tabs");
            var references = new Dictionary<NativePdfReference, int>();
            var links = new List<NativePdfPageLink>();
            int remainingRegions = NativePdfLinkGeometry.MaximumPageRegions;
            for (int index = 0; index < NativePdfLinkGeometry.MaximumAnnotations; index++)
            {
                _source._token.ThrowIfCancellationRequested();
                var item = TakeNavigationValue(ref cursor);
                if (ReadLink(item, index, page, baseAddress) is { } link && link.Regions.Length <= remainingRegions)
                {
                    links.Add(link);
                    remainingRegions -= link.Regions.Length;
                    if (tabOrder == "S" && _source.Cursor(item.Start, item.End).AtReference)
                        references.TryAdd(_source.ReadReference(item), index);
                }
                if (remainingRegions == 0 || cursor.TryCloseArray()) break;
            }
            return NativePdfLinkGeometry.Order(links, tabOrder, ReadStructuralOrder(references));
        }

        private NativePdfPageLink? ReadLink(NativePdfValueRange item, int index, NativePdfPageMetadata page, string? baseAddress)
        {
            try
            {
                var cursor = _source.OpenPageValue(item, out bool indirect);
                if (!cursor.AtDictionary) return null;
                var fields = cursor.ReadDictionary();
                FinishPageValue(ref cursor, indirect);
                if (TryReadLinkName(fields, "Subtype") != "Link" || fields.ContainsKey("OC") || fields.ContainsKey("AA") ||
                    fields.TryGetValue("F", out var flags) && (_source.ReadPageInteger(flags) & NativePdfLinkGeometry.HiddenFlags) != 0 ||
                    !fields.TryGetValue("Rect", out var bounds))
                    return null;

                NativePdfDestination? destination = null;
                Uri? address = null;
                bool hasDestination = fields.TryGetValue("Dest", out var target);
                bool hasAction = fields.TryGetValue("A", out var actionValue);
                if (hasDestination == hasAction) return null;
                if (hasDestination) destination = ResolveTarget(target);
                else
                {
                    var action = _source.ReadDictionary(actionValue);
                    if (action.ContainsKey("Next")) return null;
                    string? kind = TryReadLinkName(action, "S");
                    if (kind == "GoTo" && action.TryGetValue("D", out target))
                        destination = ResolveTarget(target);
                    else if (kind == "URI" && action.TryGetValue("URI", out var uri))
                        address = NativePdfLinkGeometry.Address(ReadString(uri), baseAddress);
                }
                if (destination is null && address is null) return null;

                var regions = NativePdfLinkGeometry.Project(page.CropBox, page.Rotation, _source.ReadBox(bounds),
                    fields.TryGetValue("QuadPoints", out var points) ? ReadQuads(points) : []);
                if (regions.IsEmpty) return null;
                string? label = fields.TryGetValue("Contents", out var contents) ? ReadLinkLabel(contents) : null;
                return new(index, label, regions, destination, address);
            }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
            {
                return null;
            }
        }

        private string? ReadLinkLabel(NativePdfValueRange contents)
        {
            try { return NativePdfLinkGeometry.Label(ReadString(contents)); }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException) { return null; }
        }

        private string? ReadBaseAddress()
        {
            try
            {
                return _catalog.TryGetValue("URI", out var value) &&
                    _source.ReadDictionary(value).TryGetValue("Base", out var root) ? ReadString(root) : null;
            }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException) { return null; }
        }

        private double[] ReadQuads(NativePdfValueRange value)
        {
            try
            {
                var cursor = _source.OpenPageValue(value, out bool indirect);
                if (cursor.Next != '[') return [];
                cursor.OpenArray();
                var points = new List<double>();
                while (!cursor.TryCloseArray())
                {
                    if (points.Count == NativePdfLinkGeometry.MaximumQuads * 8) return [];
                    points.Add(cursor.ReadReal());
                }
                FinishPageValue(ref cursor, indirect);
                return [.. points];
            }
            catch (InvalidDataException) { return []; }
        }

        private string? TryReadLinkName(Dictionary<string, NativePdfValueRange> fields, string key)
        {
            if (!fields.TryGetValue(key, out var range)) return null;
            var cursor = _source.OpenPageValue(range, out bool indirect);
            if (cursor.Next != '/') return null;
            string name = cursor.ReadName();
            FinishPageValue(ref cursor, indirect);
            return name;
        }

        private Dictionary<int, int>? ReadStructuralOrder(Dictionary<NativePdfReference, int> references)
        {
            if (references.Count == 0 || !_catalog.TryGetValue("StructTreeRoot", out var root)) return null;
            var rank = new Dictionary<int, int>();
            _remaining = MaximumEntries;
            _seen.Clear();
            try
            {
                if (_source.ReadDictionary(root).TryGetValue("K", out var kids))
                    Visit(kids, 0);
            }
            catch (InvalidDataException) { }
            return rank;

            void Visit(NativePdfValueRange range, int depth)
            {
                CheckBudget(depth);
                if (rank.Count == references.Count) return;
                var cursor = _source.OpenPageValue(range, out bool indirect);
                if (cursor.Next != '[' && !cursor.AtDictionary || !_seen.Add(cursor.Position)) return;
                if (cursor.Next == '[')
                {
                    cursor.OpenArray();
                    while (rank.Count < references.Count && !cursor.TryCloseArray())
                        Visit(TakeNavigationValue(ref cursor), depth + 1);
                    return;
                }
                var node = cursor.ReadDictionary();
                FinishPageValue(ref cursor, indirect);
                if (TryReadLinkName(node, "Type") == "OBJR" && node.TryGetValue("Obj", out var item) &&
                    _source.Cursor(item.Start, item.End).AtReference && references.TryGetValue(_source.ReadReference(item), out int index))
                    rank.TryAdd(index, rank.Count);
                if (node.TryGetValue("K", out var child)) Visit(child, depth + 1);
            }
        }
    }
}
