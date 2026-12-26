using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

/// <summary>A selectable page in one unprotected PDF revision, numbered from one.</summary>
public sealed record PdfIndexedPage(int PageNumber, string Text);

/// <summary>Only pages whose selectable text was verified are included. A missing page is not proof of an empty page.</summary>
public sealed record PdfTextIndex(Guid DocumentId, long Revision, int PageCount, ImmutableArray<PdfIndexedPage> Pages)
{
    internal const int MaximumPages = 256;
    public bool Incomplete => Pages.Length != PageCount;
}

public static partial class PdfSdk
{
    /// <summary>Read selectable text in page order. Does not request a password, run OCR or retain page images.</summary>
    public static Task<PdfTextIndex> ReadTextIndexAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = RequirePdfSnapshot(session, revision);
        return session.Start(token => Task.Run(() =>
            CreateTextIndex((PdfDocument)snapshot.Document, snapshot.Revision, token), token), cancellationToken, "pdf-text-index");
    }

    internal static PdfTextIndex CreateTextIndex(PdfDocument document, long revision, CancellationToken token)
    {
        const int maximumGlyphs = 250_000, maximumCharacters = 1_000_000;
        var (pageCount, pages) = NativePdfStructure.ReadSelectablePages(document.Bytes.AsMemory(), token);
        var result = ImmutableArray.CreateBuilder<PdfIndexedPage>();
        int number = 0, glyphs = 0, characters = 0;
        foreach (var page in pages.Take(PdfTextIndex.MaximumPages))
        {
            number++;
            if (page is null) continue;
            if (!page.Glyphs.TryGetNonEnumeratedCount(out int count)) count = page.Glyphs.Count();
            if (count > maximumGlyphs - glyphs) break;
            glyphs += count;
            PdfTextPage text;
            try { text = DocumentOutput.BuildTextPage(page, number, revision, token); }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or NotSupportedException)
            {
                continue;
            }
            if (!text.HasText || string.IsNullOrWhiteSpace(text.Text)) continue;
            if (text.Text.Length > maximumCharacters - characters) break;
            characters += text.Text.Length;
            result.Add(new(number, text.Text));
        }
        token.ThrowIfCancellationRequested();
        return new(document.Id, revision, pageCount, result.ToImmutable());
    }
}
