using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public sealed record PresentationFontDiagnostic(Guid SlideId, FixedPageFontUse Font);
public sealed record PresentationFontInspection(ImmutableArray<PresentationFontDiagnostic> Diagnostics, bool IsComplete);

public static partial class DocumentOutput
{
    /// <summary>Inspects font decisions in the fixed-page renderer, including hidden slides.</summary>
    public static async Task<PresentationFontInspection> InspectPresentationFontsAsync(DocumentSnapshot snapshot, CancellationToken token = default)
    {
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("当前文档不是演示文稿。", nameof(snapshot));
        await FixedLayoutRenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                const int maximumDiagnostics = 4096;
                var issues = ImmutableArray.CreateBuilder<PresentationFontDiagnostic>();
                bool complete = true;
                using var renderer = new PageRenderer(snapshot, token);
                foreach (var slide in deck.Slides)
                {
                    token.ThrowIfCancellationRequested();
                    var page = renderer.RecordSlide(deck, slide, includeImages: false);
                    using var picture = page.Picture;
                    complete &= page.FontManifestComplete;
                    foreach (var font in page.Fonts)
                    {
                        if (!font.HasDiagnostic) continue;
                        if (issues.Count == maximumDiagnostics) return new PresentationFontInspection(issues.ToImmutable(), false);
                        issues.Add(new(slide.Id, font));
                    }
                }
                return new PresentationFontInspection(issues.ToImmutable(), complete);
            }, token).ConfigureAwait(false);
        }
        finally { FixedLayoutRenderGate.Release(); }
    }
}
