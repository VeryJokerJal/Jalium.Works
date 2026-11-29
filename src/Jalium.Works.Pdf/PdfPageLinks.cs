using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.Works.Output;

namespace Jalium.Works.Pdf;

/// <summary>A convex activation area in fractions of the rotated, visible page. The origin is the top left.</summary>
public sealed record PdfPageLinkRegion(ImmutableArray<PdfAnnotationPoint> Points)
{
    public PdfAnnotationBox Bounds => Points.IsDefaultOrEmpty ? default :
        new(Points.Min(point => point.X), Points.Min(point => point.Y), Points.Max(point => point.X), Points.Max(point => point.Y));

    /// <summary>Tests this polygon, including its edges, in visible page coordinates.</summary>
    public bool Contains(double x, double y)
    {
        if (Points.IsDefault || Points.Length < 3 || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        bool positive = false, negative = false;
        var previous = Points[^1];
        foreach (var point in Points)
        {
            double side = (point.X - previous.X) * (y - previous.Y) - (point.Y - previous.Y) * (x - previous.X);
            positive |= side > 0;
            negative |= side < 0;
            if (positive && negative) return false;
            previous = point;
        }
        return positive || negative;
    }
}

/// <summary>A page annotation with one internal destination or external address and one or more activation areas.</summary>
public sealed record PdfPageLink(PdfAnnotationAddress Annotation, string Label, ImmutableArray<PdfPageLinkRegion> Regions,
    PdfPageDestination? Destination, Uri? ExternalUri);

internal static class PdfPageLinkReader
{
    internal static Task<ImmutableArray<PdfPageLink>> ReadAsync(ImmutableArray<byte> bytes, int pageNumber,
        ReadOnlyMemory<char>? password, CancellationToken token) => Task.Run(() =>
    {
        if (!password.HasValue && NativePdfStructure.TryReadPageLinks(bytes.AsMemory(), pageNumber, out var links, token))
            return AdaptPage(links, pageNumber);
        return AdaptPage(ReadCompatibility(bytes, pageNumber, password, token), pageNumber);
    }, token);

    private static ImmutableArray<PdfPageLink> AdaptPage(ImmutableArray<NativePdfPageLink> links, int pageNumber) =>
        [.. links.Select(link => new PdfPageLink(new(pageNumber, link.Index),
            link.Label ?? link.Address?.AbsoluteUri ?? $"转到第 {link.Destination!.Value.PageNumber} 页",
            [.. link.Regions.Select(region => new PdfPageLinkRegion([.. region.Select(point => new PdfAnnotationPoint(point.X, point.Y))]))],
            link.Destination is { } target ? PdfNavigationReader.Adapt(target) : null, link.Address))];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ImmutableArray<NativePdfPageLink> ReadCompatibility(ImmutableArray<byte> bytes, int pageNumber,
        ReadOnlyMemory<char>? password, CancellationToken token) =>
        new CompatibilityPdfNavigationReader(token).ReadPageLinks(bytes, pageNumber, password);
}
