using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Returns the readings in source order for a paragraph in the document body or a table cell.</summary>
    public static ImmutableArray<TextPhoneticGuide> GetPhoneticGuides(WorksSession session, Guid paragraphId, long? revision = null) =>
        TextProofing.Find(StyleDocument(session, revision), paragraphId).PhoneticGuides;

    /// <summary>Sets a manually supplied pronunciation above a complete range. A partial overlap is rejected.</summary>
    public static EditResult SetPhoneticGuide(WorksSession session, Guid paragraphId, TextPhoneticGuide guide,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(guide);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edit = WordPhoneticGuides.Prepare(snapshot, paragraphId, guide.Start, guide.Length, guide);
        return ApplyStyleEdit(session, edit, snapshot.Revision);
    }

    /// <summary>Removes a reading that exactly matches the given range without changing any base text or character styles.</summary>
    public static EditResult ClearPhoneticGuide(WorksSession session, Guid paragraphId, int start, int length,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edit = WordPhoneticGuides.Prepare(snapshot, paragraphId, start, length, null);
        return ApplyStyleEdit(session, edit, snapshot.Revision);
    }
}

internal static class WordPhoneticGuides
{
    internal static SetParagraphPhoneticGuides Prepare(DocumentSnapshot snapshot, Guid paragraphId, int start,
        int length, TextPhoneticGuide? replacement)
    {
        if (snapshot.Document is not TextDocument document) throw new InvalidOperationException("请选择文字文档。");
        var paragraph = TextProofing.Find(document, paragraphId);
        if (length <= 0 || length > TextPhoneticGuides.MaximumBaseLength || !TextNavigation.ValidSpan(paragraph.Text, start, length))
            throw new ArgumentOutOfRangeException(nameof(length), "请选择同一段落内的完整文字。");
        var guides = paragraph.PhoneticGuides.ToBuilder();
        int index = 0;
        while (index < guides.Count && guides[index].Start + guides[index].Length <= start) index++;
        if (index < guides.Count && guides[index].Start < start + length)
        {
            if (guides[index].Start != start || guides[index].Length != length)
                throw new InvalidOperationException("选区与现有注音部分重叠，请选中完整的原文。");
            guides.RemoveAt(index);
        }
        if (replacement is not null)
            guides.Insert(index, replacement with { Start = start, Length = length });
        var updated = guides.ToImmutable();
        TextPhoneticGuides.Validate(paragraph with { PhoneticGuides = updated });
        return new(paragraphId, updated);
    }
}
