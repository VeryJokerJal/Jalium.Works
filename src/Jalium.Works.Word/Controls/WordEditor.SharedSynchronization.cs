using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    public override bool HasPendingInput => HasInputComposition || _inlineCellDraft is not null || _tools.PageBands.Changed ||
        _tools.Speech.Pending || _tools.Pictures.HasPendingChange || _tables?.HasPendingInput == true;

    private static SavedTextPosition? MapSharedTextPosition(SavedTextPosition? position, TextDocument before,
        TextDocument after, bool stickToFollowingText)
    {
        if (position is not { } saved) return null;
        int index = -1;
        for (int i = 0; i < before.Paragraphs.Length; i++)
            if (before.Paragraphs[i].Id == saved.Paragraph) { index = i; break; }
        if (index < 0) return null;
        var paragraph = after.Paragraphs.FirstOrDefault(item => item.Id == saved.Paragraph);
        if (paragraph is null)
        {
            var retained = after.Paragraphs.ToDictionary(item => item.Id);
            for (int i = index + 1; i < before.Paragraphs.Length; i++)
                if (retained.TryGetValue(before.Paragraphs[i].Id, out var following)) return new(following.Id, 0);
            for (int i = index - 1; i >= 0; i--)
                if (retained.TryGetValue(before.Paragraphs[i].Id, out var previous)) return new(previous.Id, previous.Text.Length);
            return new(after.Paragraphs[0].Id, 0);
        }

        string oldText = before.Paragraphs[index].Text;
        string newText = paragraph.Text;
        int offset = Math.Clamp(saved.Offset, 0, oldText.Length);
        int delta = 0;
        foreach (var change in WordTextDifferences.Find(saved.Paragraph, oldText, newText))
        {
            int end = change.Start + change.Original.Length;
            if (offset < change.Start || offset == change.Start && !stickToFollowingText) break;
            if (offset < end)
                return new(saved.Paragraph, change.Start + delta + (stickToFollowingText ? change.Replacement.Length : 0));
            delta += change.Replacement.Length - change.Original.Length;
        }
        return new(saved.Paragraph, Math.Clamp(offset + delta, 0, newText.Length));
    }
}
