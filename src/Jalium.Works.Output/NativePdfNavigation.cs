using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfDestination(int PageNumber, double? Left, double? Top);
internal readonly record struct NativePdfNamedDestination(string Name, NativePdfDestination Destination);
internal sealed record NativePdfBookmark(string Title, NativePdfDestination? Destination, bool InitiallyExpanded,
    ImmutableArray<NativePdfBookmark> Children);
internal sealed record NativePdfNavigation(ImmutableArray<NativePdfBookmark> Outline, ImmutableArray<NativePdfNamedDestination> NamedDestinations);

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadNavigation(ReadOnlyMemory<byte> bytes, [NotNullWhen(true)] out NativePdfNavigation? navigation,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        navigation = null;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var source = new NativePdfStructure(bytes, token, allowPageUnits: true);
            _ = source.Read();
            var catalog = source.GetPageObject(source.ReadReference(Required(source._trailer!, "Root")));
            navigation = new NavigationGraph(source, catalog).Read();
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private sealed class NavigationGraph(NativePdfStructure source, Dictionary<string, NativePdfValueRange> catalog)
    {
        // A Works export can carry 8,192 Word bookmarks and two destinations for each of its 4,096 notes.
        private const int MaximumEntries = 16_384, MaximumStringBytes = 64 * 1024, MaximumDecodedBytes = 4 * 1024 * 1024;
        private readonly Dictionary<NativePdfReference, int> _pages = [];
        private readonly Dictionary<string, NativePdfValueRange> _named = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NativePdfValueRange> _legacyNames = new(StringComparer.Ordinal);
        private readonly HashSet<int> _seen = [];
        private int _remaining, _decodedBytes;
        private bool _allowUtf8;

        internal NativePdfNavigation Read()
        {
            var names = catalog.TryGetValue("Names", out var nameTree) ? source.ReadDictionary(nameTree) : null;
            var outline = catalog.TryGetValue("Outlines", out var outlines) ? source.ReadDictionary(outlines) : null;
            var legacy = catalog.TryGetValue("Dests", out var destinations) ? source.ReadDictionary(destinations) : null;
            if (outline is null && legacy is null && (names is null || !names.ContainsKey("Dests"))) return new([], []);

            _allowUtf8 = source.HeaderVersion.SequenceEqual("2.0"u8) ||
                catalog.TryGetValue("Version", out var declared) && source.ReadName(declared) == "2.0";
            for (int index = 0; index < source._pageReferences.Count; index++)
                _pages.Add(source._pageReferences[index], index);
            _remaining = MaximumEntries;
            if (names is not null && names.TryGetValue("Dests", out var tree)) ReadNameTree(tree, 0);
            if (legacy is not null)
                foreach (var (name, value) in legacy)
                {
                    CheckBudget();
                    _legacyNames.TryAdd(LegacyName(name), value);
                }

            var result = ImmutableArray.CreateBuilder<NativePdfNamedDestination>();
            foreach (string name in _named.Keys.Concat(_legacyNames.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                source._token.ThrowIfCancellationRequested();
                if (ResolveName(name, preferLegacy: false) is { } target) result.Add(new(name, target));
            }

            _remaining = MaximumEntries;
            _seen.Clear();
            return new(outline is not null && outline.TryGetValue("First", out var first) ? ReadOutline(first, 0) : [],
                result.ToImmutable());
        }

        private void ReadNameTree(NativePdfValueRange range, int depth)
        {
            if (!TryVisit(range, depth, out var tree)) return;
            if (tree.TryGetValue("Names", out var entries))
            {
                var cursor = source.OpenPageValue(entries, out bool indirect);
                cursor.OpenArray();
                while (!cursor.TryCloseArray())
                {
                    CheckBudget();
                    string? name = ReadString(TakeNavigationValue(ref cursor));
                    var value = TakeNavigationValue(ref cursor);
                    if (name is { Length: > 0 }) _named.TryAdd(name, value);
                }
                FinishPageValue(ref cursor, indirect);
            }
            if (tree.TryGetValue("Kids", out var children))
            {
                var cursor = source.OpenPageValue(children, out bool indirect);
                cursor.OpenArray();
                while (!cursor.TryCloseArray())
                {
                    CheckBudget();
                    ReadNameTree(TakeNavigationValue(ref cursor), depth + 1);
                }
                FinishPageValue(ref cursor, indirect);
            }
        }

        private ImmutableArray<NativePdfBookmark> ReadOutline(NativePdfValueRange range, int depth)
        {
            var entries = ImmutableArray.CreateBuilder<NativePdfBookmark>();
            while (TryVisit(range, depth, out var item))
            {
                string title = item.TryGetValue("Title", out var label) ? ReadString(label)?.Trim() ?? "" : "";
                NativePdfDestination? target = null;
                if (item.TryGetValue("Dest", out var destination))
                    target = ResolveTarget(destination);
                else if (item.TryGetValue("A", out var action))
                {
                    var fields = source.ReadDictionary(action);
                    if (fields.TryGetValue("S", out var kind) && source.ReadName(kind) == "GoTo" && fields.TryGetValue("D", out destination))
                        target = ResolveTarget(destination);
                }
                var children = item.TryGetValue("First", out var first) ? ReadOutline(first, depth + 1) : [];
                bool expanded = item.TryGetValue("Count", out var count) && source.ReadPageInteger(count) > 0;
                if (title.Length != 0) entries.Add(new(title, target, expanded, children));
                else entries.AddRange(children);
                if (!item.TryGetValue("Next", out range)) break;
            }
            return entries.ToImmutable();
        }

        private bool TryVisit(NativePdfValueRange range, int depth,
            [NotNullWhen(true)] out Dictionary<string, NativePdfValueRange>? node)
        {
            node = null;
            var cursor = source.OpenPageValue(range, out bool indirect);
            if (cursor.TryKeyword("null"u8))
            {
                FinishPageValue(ref cursor, indirect);
                return false;
            }
            cursor.SkipTrivia();
            if (!_seen.Add(cursor.Position)) return false;
            CheckBudget(depth);
            node = cursor.ReadDictionary();
            FinishPageValue(ref cursor, indirect);
            return true;
        }

        private NativePdfDestination? ResolveTarget(NativePdfValueRange destination)
        {
            var cursor = source.OpenPageValue(destination, out bool indirect);
            if (cursor.Next == '/')
            {
                string name = LegacyName(cursor.ReadName());
                FinishPageValue(ref cursor, indirect);
                return ResolveName(name, preferLegacy: true);
            }
            if (!cursor.AtDictionary && cursor.Next is (byte)'(' or (byte)'<')
                return ReadString(destination) is { } nameValue ? ResolveName(nameValue, preferLegacy: false) : null;
            return ReadDestination(destination);
        }

        private NativePdfDestination? ResolveName(string name, bool preferLegacy)
        {
            var first = preferLegacy ? _legacyNames : _named;
            var second = preferLegacy ? _named : _legacyNames;
            return (first.TryGetValue(name, out var preferred) ? ReadDestination(preferred) : null) ??
                (second.TryGetValue(name, out var alternative) ? ReadDestination(alternative) : null);
        }

        private NativePdfDestination? ReadDestination(NativePdfValueRange range)
        {
            var cursor = source.OpenPageValue(range, out bool indirect);
            if (cursor.AtDictionary)
            {
                var wrapper = cursor.ReadDictionary();
                FinishPageValue(ref cursor, indirect);
                if (!wrapper.TryGetValue("D", out range)) return null;
                cursor = source.OpenPageValue(range, out indirect);
            }
            if (cursor.Next != '[') return null;
            cursor.OpenArray();
            if (!cursor.AtReference) return null;
            var reference = cursor.ReadReference();
            if (!_pages.TryGetValue(reference, out int index) || cursor.TryCloseArray()) return null;
            string kind = cursor.ReadName();
            double? left = null, top = null;
            switch (kind)
            {
                case "XYZ":
                    left = ReadPosition(ref cursor);
                    top = ReadPosition(ref cursor);
                    _ = ReadPosition(ref cursor);
                    break;
                case "FitH":
                case "FitBH":
                    top = ReadPosition(ref cursor);
                    break;
                case "FitV":
                case "FitBV":
                    left = ReadPosition(ref cursor);
                    break;
                case "FitR":
                    left = ReadPosition(ref cursor);
                    _ = ReadPosition(ref cursor);
                    _ = ReadPosition(ref cursor);
                    top = ReadPosition(ref cursor);
                    break;
                case "Fit":
                case "FitB":
                    break;
                default:
                    throw Invalid();
            }
            if (!cursor.TryCloseArray()) throw Invalid();
            FinishPageValue(ref cursor, indirect);

            var page = source._pages[index];
            var fields = source.GetPageObject(reference);
            var box = source.InheritedPageValue(fields, "CropBox") is { } declaredCrop ? source.ReadBox(declaredCrop) : page.MediaBox;
            return ProjectNavigationDestination(index + 1, box, page.Rotation, left, top);
        }

        private double? ReadPosition(ref NativePdfStructureCursor cursor)
        {
            if (cursor.Next == ']') return null;
            var range = TakeNavigationValue(ref cursor);
            var value = source.OpenPageValue(range, out bool indirect);
            double? coordinate = value.TryKeyword("null"u8) ? null : value.ReadReal();
            FinishPageValue(ref value, indirect);
            return coordinate;
        }

        private string? ReadString(NativePdfValueRange range)
        {
            var cursor = source.OpenPageValue(range, out bool indirect);
            if (cursor.AtDictionary || cursor.Next is not ((byte)'(' or (byte)'<')) return null;
            var token = TakeNavigationValue(ref cursor);
            FinishPageValue(ref cursor, indirect);
            int length = token.End - token.Start;
            if (length > MaximumStringBytes || length > MaximumDecodedBytes - _decodedBytes) throw Invalid();
            _decodedBytes += length;
            byte[]? rented = null;
            Span<byte> decoded = length <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(length));
            try
            {
                int used = NativePdfStringBytes.Decode(source._input.Span[token.Start..token.End], decoded);
                return NativePdfTextString.Decode(decoded[..used], _allowUtf8);
            }
            finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
        }

        private void CheckBudget(int depth = 0)
        {
            source._token.ThrowIfCancellationRequested();
            if (--_remaining < 0 || depth > MaximumPageDepth) throw Invalid();
        }

        private static string LegacyName(string name) => name.All(char.IsAscii) ? name : throw Invalid();
    }

    private static NativePdfValueRange TakeNavigationValue(ref NativePdfStructureCursor cursor)
    {
        cursor.SkipTrivia();
        int start = cursor.Position;
        cursor.SkipValue();
        return new(start, cursor.Position);
    }

    internal static NativePdfDestination ProjectNavigationDestination(int page, NativePdfBox bounds, int rotation, double? left, double? top)
    {
        double? x = Normalize(left - bounds.Left, bounds.Right - bounds.Left);
        double? y = Normalize(bounds.Top - top, bounds.Top - bounds.Bottom);
        (x, y) = rotation switch
        {
            90 => (1 - y, x), 180 => (1 - x, 1 - y), 270 => (y, 1 - x), _ => (x, y)
        };
        return new(page, x, y);

        static double? Normalize(double? value, double length) =>
            value is { } offset && double.IsFinite(offset) && double.IsFinite(length) && length > 0
                ? Math.Clamp(offset / length, 0, 1) : null;
    }
}
