using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class WordColumnBookmarkReader
    {
        private readonly XNamespace _word;
        private readonly XName _start, _end, _table, _row;
        private readonly Dictionary<string, (XElement Start, XElement? End)> _markers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);
        private readonly Dictionary<XElement, (Guid TableId, Guid RowId)?> _rows = new();
        private readonly bool _hasInvalidStarts;

        internal WordColumnBookmarkReader(XElement body, CancellationToken token)
        {
            _word = body.Name.Namespace;
            _start = _word + "bookmarkStart";
            _end = _word + "bookmarkEnd";
            _table = _word + "tbl";
            _row = _word + "tr";
            foreach (var marker in body.Descendants(_start))
            {
                token.ThrowIfCancellationRequested();
                if (marker.Attribute(_word + "colFirst") is null && marker.Attribute(_word + "colLast") is null) continue;
                string? id = Id(marker);
                if (id is not { Length: >= 1 and <= 24 } || _markers.Count == TextNavigation.MaximumBookmarkCount)
                {
                    _hasInvalidStarts = true;
                    continue;
                }
                if (!_markers.TryAdd(id, (marker, null))) _ambiguous.Add(id);
            }
            if (_markers.Count == 0) return;
            foreach (var marker in body.Descendants())
            {
                if (marker.Name != _start && marker.Name != _end) continue;
                token.ThrowIfCancellationRequested();
                if (Id(marker) is not { } id || !_markers.TryGetValue(id, out var range)) continue;
                if (marker.Name == _start)
                {
                    if (!ReferenceEquals(marker, range.Start)) _ambiguous.Add(id);
                }
                else if (range.End is not null) _ambiguous.Add(id);
                else _markers[id] = (range.Start, marker);
            }
            foreach (var (start, end) in _markers.Values)
            {
                if (BoundaryRow(start, start: true) is { } first) _rows.TryAdd(first, null);
                if (end is not null && BoundaryRow(end, start: false) is { } last) _rows.TryAdd(last, null);
            }
        }

        internal bool Contains(XElement marker) => (marker.Name == _start || marker.Name == _end) &&
            Id(marker) is { } id && _markers.ContainsKey(id);

        internal void RegisterRow(XElement row, Guid tableId, Guid rowId)
        {
            if (_rows.ContainsKey(row)) _rows[row] = (tableId, rowId);
        }

        internal IEnumerable<(string Name, TextBookmarkTableColumns Scope)> Ranges(Action reportLoss)
        {
            if (_hasInvalidStarts) reportLoss();
            foreach (var (id, pair) in _markers)
            {
                var (start, end) = pair;
                var name = start.Attribute(_word + "name")?.Value;
                if (_ambiguous.Contains(id) || end is null || XNode.CompareDocumentOrder(start, end) >= 0 ||
                    name is null || !TextNavigation.IsBookmarkName(name) || start.HasElements || end.HasElements ||
                    start.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && (attribute.Name.Namespace != _word ||
                        attribute.Name.LocalName is not ("id" or "name" or "colFirst" or "colLast"))) ||
                    end.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != _word + "id") ||
                    !int.TryParse(start.Attribute(_word + "colFirst")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int first) ||
                    !int.TryParse(start.Attribute(_word + "colLast")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int last) ||
                    BoundaryRow(start, start: true) is not { } firstRow || _rows.GetValueOrDefault(firstRow) is not { } firstPosition ||
                    BoundaryRow(end, start: false) is not { } lastRow || _rows.GetValueOrDefault(lastRow) is not { } lastPosition ||
                    firstPosition.TableId != lastPosition.TableId)
                {
                    reportLoss();
                    continue;
                }
                yield return (name, new(firstPosition.TableId, firstPosition.RowId, lastPosition.RowId, first, last));
            }
        }

        private string? Id(XElement marker) => marker.Attribute(_word + "id")?.Value;

        private XElement? BoundaryRow(XElement marker, bool start)
        {
            // Paragraph, cell, and row annotations use their enclosing row. A table-level
            // boundary encloses the adjacent row on the inside of the marker pair.
            var container = marker.Ancestors().FirstOrDefault(parent => parent.Name == _row || parent.Name == _table);
            if (container?.Name == _row) return container;
            if (container is null || container != marker.Parent) return null;
            for (var node = start ? marker.NextNode : marker.PreviousNode; node is not null; node = start ? node.NextNode : node.PreviousNode)
                if (node is XElement row && row.Name == _row) return row;
            return null;
        }
    }
}
