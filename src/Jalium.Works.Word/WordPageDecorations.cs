using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Updates the decorations of one section. Null restores inheritance in a later section.</summary>
    public static EditResult SetPageDecorations(WorksSession session, TextPageDecorations? decorations,
        Guid? afterParagraphId = null, RasterAsset? image = null, bool? differentFirstPage = null, bool? differentEvenPages = null,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var document = snapshot.Document as TextDocument ?? throw new ArgumentException("仅文字文档支持页面装饰。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(document.Id, snapshot.Revision, Guid.NewGuid(), "word.decorations",
            CreateDecorationEdits(document, afterParagraphId, decorations, image, differentFirstPage, differentEvenPages)));
    }

    public static EditResult SetPageBackgroundColor(WorksSession session, string? color, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.decorations", [new SetTextPageBackground(color)]));
    }

    internal static ImmutableArray<DocumentEdit> CreateDecorationEdits(TextDocument document, Guid? afterParagraphId,
        TextPageDecorations? decorations, RasterAsset? image, bool? differentFirstPage, bool? differentEvenPages)
    {
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>();
        if (differentEvenPages is { } even && even != (document.HeaderFooter?.DifferentEvenPages == true) ||
            afterParagraphId is null && differentFirstPage is { } first && first != (document.HeaderFooter?.DifferentFirstPage == true))
        {
            var bands = document.HeaderFooter ?? new PageHeaderFooter();
            edits.Add(new SetPageHeaderFooter(bands with
            {
                DifferentFirstPage = afterParagraphId is null ? differentFirstPage ?? bands.DifferentFirstPage : bands.DifferentFirstPage,
                DifferentEvenPages = differentEvenPages ?? bands.DifferentEvenPages
            }));
        }
        if (afterParagraphId is { } anchor && differentFirstPage is { } sectionFirst)
        {
            int index = DocumentValidation.IndexOf(document.SectionBreaks, section => section.AfterParagraphId == anchor);
            var section = document.SectionBreaks[index];
            if (sectionFirst != (section.HeaderFooter?.DifferentFirstPage == true))
            {
                var effective = document.GetSectionLayouts()[index + 1].HeaderFooter;
                var bands = section.HeaderFooter ?? new PageHeaderFooter(HeaderDistance: effective?.HeaderDistance ?? 24, FooterDistance: effective?.FooterDistance ?? 24);
                edits.Add(new SetTextSectionBreak(section with { HeaderFooter = bands with { DifferentFirstPage = sectionFirst } }));
            }
        }
        edits.Add(new SetTextPageDecorations(afterParagraphId, decorations, image));
        return edits.ToImmutable();
    }
}
