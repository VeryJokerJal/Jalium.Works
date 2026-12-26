namespace Jalium.Works.Notes;

/// <summary>Array fields use value comparisons so reopening a notebook does not mark every object as modified.</summary>
internal static class NotesEquality
{
    internal static bool Same(NotesObject first, NotesObject second) =>
        first == second || first.Id == second.Id && first.PageId == second.PageId && first.Bounds == second.Bounds &&
        first.Tags.SequenceEqual(second.Tags) && first.SourceText.SequenceEqual(second.SourceText) &&
        SameContent(first.Content, second.Content);

    private static bool SameContent(NotesContent first, NotesContent second) => first == second || (first, second) switch
    {
        (NotesText a, NotesText b) => a.Blocks.SequenceEqual(b.Blocks),
        (NotesTable a, NotesTable b) => a.Rows.Length == b.Rows.Length &&
            a.Rows.Zip(b.Rows).All(pair => pair.First.SequenceEqual(pair.Second)),
        (NotesInk a, NotesInk b) => a.Strokes.Length == b.Strokes.Length &&
            a.Strokes.Zip(b.Strokes).All(pair => pair.First.Id == pair.Second.Id && pair.First.Width == pair.Second.Width &&
                pair.First.Color == pair.Second.Color && pair.First.Points.SequenceEqual(pair.Second.Points)),
        _ => false
    };

    internal static bool Same(NotesPageVersion a, NotesPageVersion b) =>
        a == b || a.Id == b.Id && a.PageId == b.PageId && a.Label == b.Label && a.Title == b.Title &&
        a.Revision == b.Revision && a.CapturedUtc == b.CapturedUtc && a.Objects.Length == b.Objects.Length &&
        a.Objects.Zip(b.Objects).All(pair => Same(pair.First, pair.Second));

    // Only compare validated assets. Validation checks the digest against the stored bytes.
    internal static bool Same(NotesAsset a, NotesAsset b) =>
        a.Id == b.Id && a.FileName == b.FileName && a.MediaType == b.MediaType && a.Sha256 == b.Sha256;

    internal static bool Same(NotesNode a, NotesNode b) => a == b;

    internal static void RequireSameProtection(NotesSnapshot before, NotesSnapshot next)
    {
        if (!before.UnlockedSections.IsEmpty || !next.UnlockedSections.IsEmpty)
            throw new NotesConflictException("请先锁定分区再同步。如有未保存的修改，可先另存一份受保护的副本。");
        if (before.LockedSections.Length != next.LockedSections.Length ||
            !before.LockedSections.Zip(next.LockedSections).All(pair => SameEnvelope(pair.First, pair.Second)))
            throw new NotesConflictException("受保护分区已变化。请先另存本地副本，再分别打开两个版本核对。");
    }

    private static bool SameEnvelope(NotesLockedSection a, NotesLockedSection b) =>
        a == b || a.SectionId == b.SectionId && a.Salt == b.Salt && a.Nonce == b.Nonce && a.Tag == b.Tag &&
        a.Ciphertext == b.Ciphertext && a.Pages.SequenceEqual(b.Pages) && a.Objects.SequenceEqual(b.Objects) &&
        (a.Usage with { OtherIds = b.Usage.OtherIds }) == b.Usage && a.Usage.OtherIds.SequenceEqual(b.Usage.OtherIds);
}
