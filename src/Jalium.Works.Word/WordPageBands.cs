using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Content of one header or footer variant and its one-based source section.</summary>
public readonly record struct WordPageBandState(RunningPageText? Content, int? SourceSectionNumber, bool IsLinked);

public static partial class WordSdk
{
    /// <summary>Resolves a running header or footer. A null anchor selects the first section.</summary>
    public static WordPageBandState GetPageBand(WorksSession session, Guid? afterParagraphId, bool header, TextPageVariant variant,
        long? revision = null)
    {
        if (!Enum.IsDefined(variant)) throw new ArgumentOutOfRangeException(nameof(variant));
        var document = GetDocument(session, revision);
        return DescribePageBand(document, PageBandSectionIndex(document, afterParagraphId), header, variant);
    }

    /// <summary>Sets one local header or footer. Null clears the first section's band or links later sections to the preceding section.</summary>
    public static EditResult SetPageBand(WorksSession session, Guid? afterParagraphId, bool header, TextPageVariant variant,
        RunningPageText? content, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!Enum.IsDefined(variant)) throw new ArgumentOutOfRangeException(nameof(variant));
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持分节页眉页脚。", nameof(session));
        int index = PageBandSectionIndex(document, afterParagraphId);
        var local = LocalPageBands(document, index);
        PageHeaderFooter? bands = local?.GetBand(header, variant) == content ? local :
            (local ?? CreatePageBandDraft(document, index)).WithBand(header, variant, content);
        DocumentEdit edit = index == 0 ? new SetPageHeaderFooter(bands) :
            new SetTextSectionBreak(document.SectionBreaks[index - 1] with { HeaderFooter = bands });
        return session.ApplyCommands(new ApplyRequest(document.Id, snapshot.Revision, Guid.NewGuid(), "word.page-bands", [edit]));
    }

    /// <summary>Links a variant to the preceding section or makes a local copy of the inherited content.</summary>
    public static EditResult SetPageBandLink(WorksSession session, Guid afterParagraphId, bool header, TextPageVariant variant, bool linked,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!Enum.IsDefined(variant)) throw new ArgumentOutOfRangeException(nameof(variant));
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持分节页眉页脚。", nameof(session));
        int index = PageBandSectionIndex(document, afterParagraphId);
        var section = document.SectionBreaks[index - 1];
        var bands = section.HeaderFooter;
        if ((bands?.GetBand(header, variant) is null) != linked)
            bands = ChangePageBandLink(document, index, bands ?? CreatePageBandDraft(document, index), header, variant, linked);
        var edit = new SetTextSectionBreak(section with { HeaderFooter = bands });
        return session.ApplyCommands(new ApplyRequest(document.Id, snapshot.Revision, Guid.NewGuid(), "word.page-bands", [edit]));
    }

    internal static int PageBandSectionIndex(TextDocument document, Guid? afterParagraphId) => afterParagraphId is { } anchor
        ? DocumentValidation.IndexOf(document.SectionBreaks, section => section.AfterParagraphId == anchor) + 1
        : 0;

    internal static PageHeaderFooter? LocalPageBands(TextDocument document, int index) =>
        index == 0 ? document.HeaderFooter : document.SectionBreaks[index - 1].HeaderFooter;

    internal static WordPageBandState DescribePageBand(TextDocument document, int index, bool header, TextPageVariant variant)
    {
        for (int source = index; source >= 0; source--)
            if (LocalPageBands(document, source)?.GetBand(header, variant) is { } content)
                return new(content, source + 1, IsLinked: source != index);
        return new(null, null, IsLinked: index > 0);
    }

    internal static PageHeaderFooter CreatePageBandDraft(TextDocument document, int index)
    {
        if (LocalPageBands(document, index) is { } local) return local;
        var effective = index == 0 ? null : document.GetSectionLayouts()[index - 1].HeaderFooter;
        return new(HeaderDistance: effective?.HeaderDistance ?? 24, FooterDistance: effective?.FooterDistance ?? 24);
    }

    internal static PageHeaderFooter ChangePageBandLink(TextDocument document, int index, PageHeaderFooter bands,
        bool header, TextPageVariant variant, bool linked)
    {
        if (linked == (bands.GetBand(header, variant) is null)) return bands;
        var local = linked ? null : DescribePageBand(document, index - 1, header, variant).Content ??
            new RunningPageText("", DefaultPageBandAlignment(header));
        return bands.WithBand(header, variant, local);
    }

    internal static ParagraphAlignment DefaultPageBandAlignment(bool header) =>
        header ? ParagraphAlignment.Left : ParagraphAlignment.Right;
}
