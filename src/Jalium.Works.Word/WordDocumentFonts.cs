using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordFontLayout(int PageCount, ImmutableArray<FixedPageFontUse> Fonts, bool DiagnosticsComplete);

public sealed record WordFontPageChange(Guid ParagraphId, int Offset, int SystemPage, int DocumentPage);

public sealed record WordFontComparison(long Revision, WordFontLayout DocumentFonts, WordFontLayout SystemFonts,
    ImmutableArray<WordFontPageChange> PageChanges, bool PageComparisonComplete);

public static partial class WordSdk
{
    /// <summary>Returns document-scoped font programs and optional replacement rules from a revision.</summary>
    public static ImmutableArray<TextDocumentFont> GetDocumentFonts(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).FontTable?.Families ?? [];

    /// <summary>Adds an approved static TrueType face to the document without installing it on the host.</summary>
    public static EditResult EmbedFont(WorksSession session, ReadOnlyMemory<byte> fontBytes, long? expectedRevision = null)
        => ApplyFontEdit(session, expectedRevision, document => PrepareFontEmbedding(document, fontBytes));

    /// <summary>Removes a privately embedded font face. A null style removes all faces of the family.</summary>
    public static EditResult RemoveEmbeddedFont(WorksSession session, string family, TextFontFaceStyle? style = null, long? expectedRevision = null)
        => ApplyFontEdit(session, expectedRevision, document => PrepareFontRemoval(document, family, style));

    /// <summary>Sets the fallback used when the requested family cannot be resolved. Null clears the fallback.</summary>
    public static EditResult SetFontSubstitution(WorksSession session, string requested, string? alternate, long? expectedRevision = null)
        => ApplyFontEdit(session, expectedRevision, document => PrepareFontSubstitution(document, requested, alternate));

    /// <summary>Compares physical pagination and font diagnostics with and without the document font table.</summary>
    public static Task<WordFontComparison> CompareFontLayoutsAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return CompareFontLayoutsAsync(session.GetSnapshot(revision), cancellationToken);
    }

    internal static Task<WordFontComparison> CompareFontLayoutsAsync(DocumentSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持字体对照。", nameof(snapshot));
        var culture = CultureInfo.CurrentCulture;
        return Task.Run(() =>
        {
            const int probeBudget = 4096;
            var paragraphs = TextNavigation.Story(document).Take(probeBudget + 1).ToArray();
            bool complete = paragraphs.Length <= probeBudget;
            ImmutableArray<WordLayoutAnchor> anchors = document.FontTable is null ? [] :
                [.. paragraphs.Take(probeBudget).SelectMany(paragraph => paragraph.Text.Length == 0
                    ? new[] { new WordLayoutAnchor(paragraph.Id, 0) }
                    : new[] { new WordLayoutAnchor(paragraph.Id, 0), new WordLayoutAnchor(paragraph.Id, paragraph.Text.Length) })];
            var (pages, fonts, diagnostics, positions) = DocumentOutput.InspectWordFontLayout(snapshot, anchors, culture, token);
            var current = new WordFontLayout(pages, fonts, diagnostics);
            if (document.FontTable is null) return new WordFontComparison(snapshot.Revision, current, current, [], true);
            var original = snapshot with { Document = document with { FontTable = null } };
            var (beforePages, beforeFonts, beforeDiagnostics, beforePositions) =
                DocumentOutput.InspectWordFontLayout(original, anchors, culture, token);
            var changes = ImmutableArray.CreateBuilder<WordFontPageChange>();
            foreach (var anchor in anchors)
                if (positions.TryGetValue(anchor, out var after) && beforePositions.TryGetValue(anchor, out var before) && after.Page != before.Page)
                    changes.Add(new(anchor.Paragraph, anchor.Offset, before.Page, after.Page));
            return new WordFontComparison(snapshot.Revision, current, new(beforePages, beforeFonts, beforeDiagnostics), changes.ToImmutable(), complete);
        }, token);
    }

    internal static SetTextFontTable PrepareFontEmbedding(TextDocument document, ReadOnlyMemory<byte> bytes)
    {
        var font = DocumentOutput.ReadWordEmbeddedFont(bytes);
        var face = font.Faces[0];
        return ChangeFont(document, font.Family, current =>
        {
            var existing = current.Faces.FirstOrDefault(item => item.Style == face.Style);
            if (existing is not null && !existing.IsSubset && existing.Bytes.AsSpan().SequenceEqual(face.Bytes.AsSpan()))
                return current;
            var faces = existing is null ? current.Faces.Add(face) : current.Faces.Replace(existing, face);
            return current with { Faces = faces };
        });
    }

    internal static SetTextFontTable PrepareFontRemoval(TextDocument document, string family, TextFontFaceStyle? style)
    {
        if (style is { } selected && !Enum.IsDefined(selected)) throw new ArgumentOutOfRangeException(nameof(style));
        return ChangeFont(document, family, current =>
        {
            var faces = style is null ? [] : current.Faces.RemoveAll(face => face.Style == style);
            return current.Faces == faces ? current : current with { Faces = faces };
        });
    }

    internal static SetTextFontTable PrepareFontSubstitution(TextDocument document, string family, string? alternate)
    {
        ArgumentNullException.ThrowIfNull(family);
        string? preferred = string.IsNullOrWhiteSpace(alternate) ? null : alternate.Trim();
        if (preferred is not null && (!TextFontTable.ValidFamily(preferred) ||
            string.Equals(family.Trim(), preferred, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请输入不同的有效替换字体名称。", nameof(alternate));
        return ChangeFont(document, family, current => current.AlternateName == preferred ? current : current with { AlternateName = preferred });
    }

    private static SetTextFontTable ChangeFont(TextDocument document, string family, Func<TextDocumentFont, TextDocumentFont> change)
    {
        ArgumentNullException.ThrowIfNull(family);
        family = family.Trim();
        if (!TextFontTable.ValidFamily(family)) throw new ArgumentException("请输入有效的字体名称。", nameof(family));
        var families = document.FontTable?.Families ?? [];
        var existing = families.FirstOrDefault(font => string.Equals(font.Family, family, StringComparison.OrdinalIgnoreCase));
        var updated = change(existing ?? new(family));
        if (ReferenceEquals(existing, updated)) return new(document.FontTable);
        if (updated.Faces.IsEmpty && updated.AlternateName is null)
        {
            if (existing is null) return new(document.FontTable);
            var remaining = families.Remove(existing);
            return new(remaining.IsEmpty ? null : new(remaining));
        }
        return new(new(existing is null ? families.Add(updated) : families.Replace(existing, updated)));
    }

    private static EditResult ApplyFontEdit(WorksSession session, long? revision, Func<TextDocument, SetTextFontTable> prepare)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument text)
            throw new ArgumentException("仅文字文档支持文档字体。", nameof(session));
        return session.ApplyCommands(new(text.Id, snapshot.Revision, Guid.NewGuid(), "word.fontTable", [prepare(text)]));
    }
}
