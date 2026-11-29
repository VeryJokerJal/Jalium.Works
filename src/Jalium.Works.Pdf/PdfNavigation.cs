using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Pdf;

/// <summary>Points to a one-based page and optional position as fractions of the rotated visible page.</summary>
public sealed record PdfPageDestination(int PageNumber, double? Left = null, double? Top = null);

public sealed record PdfNamedDestination(string Name, PdfPageDestination Destination);

public sealed record PdfOutlineEntry(string Title, PdfPageDestination? Destination, bool InitiallyExpanded,
    ImmutableArray<PdfOutlineEntry> Children);

public sealed record PdfNavigation(ImmutableArray<PdfOutlineEntry> Outline, ImmutableArray<PdfNamedDestination> NamedDestinations);

internal static class PdfNavigationReader
{
    internal static Task<PdfNavigation> ReadAsync(ModelPdf source, CancellationToken token) =>
        Task.Run(() =>
        {
            if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > PdfPageComposer.MaximumBytes)
                throw new InvalidDataException("PDF 导航输入无效或超过文件预算。");
            if (NativePdfStructure.TryReadNavigation(source.Bytes.AsMemory(), out var managed, token))
                return new PdfNavigation([.. managed.Outline.Select(Adapt)],
                    [.. managed.NamedDestinations.Select(entry => new PdfNamedDestination(entry.Name, Adapt(entry.Destination)))]);
            return ReadCompatibility(source, token);
        }, token);

    private static PdfOutlineEntry Adapt(NativePdfBookmark bookmark) => new(bookmark.Title,
        bookmark.Destination is { } target ? Adapt(target) : null, bookmark.InitiallyExpanded,
        [.. bookmark.Children.Select(Adapt)]);

    internal static PdfPageDestination Adapt(NativePdfDestination target) => new(target.PageNumber, target.Left, target.Top);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PdfNavigation ReadCompatibility(ModelPdf source, CancellationToken token) =>
        new CompatibilityPdfNavigationReader(token).Read(source);
}

internal sealed partial class CompatibilityPdfNavigationReader
{
    private const int MaximumEntries = 4096;
    private const int MaximumDepth = 32;
    private readonly CancellationToken _token;
    private readonly Dictionary<PdfObjectID, (int Number, PdfPage Page)> _pages = new();
    private readonly Dictionary<string, PdfItem> _named = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PdfItem> _legacyNames = new(StringComparer.Ordinal);
    private readonly HashSet<PdfDictionary> _seen = new(ReferenceEqualityComparer.Instance);
    private int _remaining;

    internal CompatibilityPdfNavigationReader(CancellationToken token) => _token = token;

    internal PdfNavigation Read(ModelPdf source)
    {
        using var input = new MemoryStream(ImmutableCollectionsMarshal.AsArray(source.Bytes)!, writable: false);
        using var file = PdfFileReader.Open(input, PdfDocumentOpenMode.Import);
        if (PdfInputSecurity.IsEncrypted(file))
            throw new NotSupportedException("受保护的 PDF 无法读取导航结构。");
        var catalog = file.Internals.Catalog.Elements;
        var outline = Dictionary(catalog["/Outlines"]);
        var names = Dictionary(Dictionary(catalog["/Names"])?.Elements["/Dests"]);
        var legacy = Dictionary(catalog["/Dests"]);
        if (outline is null && names is null && legacy is null)
            return new PdfNavigation([], []);

        InitializePageIndex(file);
        ReadNamedDestinations(names, legacy);
        var destinations = ImmutableArray.CreateBuilder<PdfNamedDestination>();
        foreach (string name in _named.Keys.Concat(_legacyNames.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            _token.ThrowIfCancellationRequested();
            if (ResolveName(name, preferLegacy: false) is { } target)
                destinations.Add(new PdfNamedDestination(name, target));
        }

        _remaining = MaximumEntries;
        _seen.Clear();
        return new PdfNavigation(ReadOutline(Dictionary(outline?.Elements["/First"]), 0), destinations.ToImmutable());
    }

    private void InitializePageIndex(PdfDocument file)
    {
        for (int index = 0; index < file.PageCount; index++)
        {
            _token.ThrowIfCancellationRequested();
            var page = file.Pages[index];
            if (page.Reference is { } reference)
                _pages.TryAdd(reference.ObjectID, (index + 1, page));
        }
    }

    private void ReadNamedDestinations(PdfDictionary? names, PdfDictionary? legacy)
    {
        _remaining = MaximumEntries;
        ReadNameTree(names, 0);
        if (legacy is not null)
            foreach (string key in legacy.Elements.Keys)
            {
                CheckBudget();
                if (legacy.Elements[key] is { } target)
                    _legacyNames.TryAdd(key[1..], target);
            }
    }

    private void ReadNameTree(PdfDictionary? tree, int depth)
    {
        if (tree is null || !_seen.Add(tree)) return;
        CheckBudget(depth);
        if (Direct(tree.Elements["/Names"]) is PdfArray entries)
            for (int i = 0; i + 1 < entries.Elements.Count; i += 2)
            {
                CheckBudget();
                if (Direct(entries.Elements[i]) is PdfString { Value.Length: > 0 } name)
                    _named.TryAdd(name.Value, entries.Elements[i + 1]);
            }
        if (Direct(tree.Elements["/Kids"]) is PdfArray children)
            foreach (PdfItem child in children.Elements)
            {
                CheckBudget();
                ReadNameTree(Dictionary(child), depth + 1);
            }
    }

    private ImmutableArray<PdfOutlineEntry> ReadOutline(PdfDictionary? item, int depth)
    {
        var entries = ImmutableArray.CreateBuilder<PdfOutlineEntry>();
        while (item is not null && _seen.Add(item))
        {
            CheckBudget(depth);
            var fields = item.Elements;
            string title = Direct(fields["/Title"]) is PdfString text ? text.Value.Trim() : "";
            var action = Dictionary(fields["/A"]);
            PdfItem? destination = fields["/Dest"];
            if (destination is null && action?.Elements.GetName("/S") == "/GoTo")
                destination = action.Elements["/D"];
            var target = ResolveTarget(destination);
            var children = ReadOutline(Dictionary(fields["/First"]), depth + 1);
            bool expanded = Direct(fields["/Count"]) is PdfInteger { Value: > 0 };
            if (title.Length > 0)
                entries.Add(new PdfOutlineEntry(title, target, expanded, children));
            else
                entries.AddRange(children);
            item = Dictionary(fields["/Next"]);
        }
        return entries.ToImmutable();
    }

    private PdfPageDestination? ResolveTarget(PdfItem? destination) => Direct(destination) switch
    {
        PdfString textName => ResolveName(textName.Value, preferLegacy: false),
        PdfName name => ResolveName(name.Value.TrimStart('/'), preferLegacy: true),
        _ => ReadDestination(destination)
    };

    private PdfPageDestination? ResolveName(string name, bool preferLegacy)
    {
        var preferred = preferLegacy ? _legacyNames : _named;
        var fallback = preferLegacy ? _named : _legacyNames;
        return ReadDestination(preferred.GetValueOrDefault(name)) ?? ReadDestination(fallback.GetValueOrDefault(name));
    }

    private PdfPageDestination? ReadDestination(PdfItem? target)
    {
        var direct = Direct(target);
        if (direct is PdfDictionary wrapper)
            direct = Direct(wrapper.Elements["/D"]);
        if (direct is not PdfArray destination || destination.Elements.Count < 2 ||
            destination.Elements[0] is not PdfReference reference || !_pages.TryGetValue(reference.ObjectID, out var page))
            return null;

        double? left = null, top = null;
        double? Position(int index)
        {
            if (index >= destination.Elements.Count) return null;
            return Direct(destination.Elements[index]) switch
            {
                PdfInteger number => number.Value,
                PdfReal number when double.IsFinite(number.Value) => number.Value,
                _ => null
            };
        }
        switch (Direct(destination.Elements[1]))
        {
            case PdfName { Value: "/XYZ" }:
                left = Position(2);
                top = Position(3);
                break;
            case PdfName { Value: "/FitH" or "/FitBH" }:
                top = Position(2);
                break;
            case PdfName { Value: "/FitV" or "/FitBV" }:
                left = Position(2);
                break;
            case PdfName { Value: "/FitR" }:
                left = Position(2);
                top = Position(5);
                break;
            case PdfName { Value: "/Fit" or "/FitB" }:
                break;
            default:
                return null;
        }
        int rotation = (page.Page.Rotate % 360 + 360) % 360;
        return PdfNavigationReader.Adapt(NativePdfStructure.ProjectNavigationDestination(page.Number,
            VisiblePageBounds(page.Page), rotation, left, top));
    }

    private static NativePdfBox VisiblePageBounds(PdfPage page)
    {
        var crop = page.EffectiveCropBoxReadOnly;
        var media = page.MediaBoxReadOnly;
        return new(Math.Max(crop.X1, media.X1), Math.Max(crop.Y1, media.Y1),
            Math.Min(crop.X2, media.X2), Math.Min(crop.Y2, media.Y2));
    }

    private void CheckBudget(int depth = 0)
    {
        _token.ThrowIfCancellationRequested();
        if (--_remaining < 0 || depth > MaximumDepth)
            throw new InvalidDataException("PDF 导航结构超出条目数量或层级预算。");
    }

    private static PdfDictionary? Dictionary(PdfItem? item) => Direct(item) as PdfDictionary;

    private static PdfItem? Direct(PdfItem? item) => item is PdfReference reference ? reference.Value : item;
}
