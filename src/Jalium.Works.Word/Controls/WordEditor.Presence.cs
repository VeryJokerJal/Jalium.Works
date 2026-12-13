using Jalium.UI.Documents;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

public partial class WordEditor : IWorksPresenceSurface
{
    public RemotePresenceLocation? CapturePresenceLocation()
    {
        if (_editor is not { } editor || IsPageViewOpen || _projecting) return null;
        if (editor.Selection.IsEmpty)
        {
            if (CaptureTextPosition(editor.CaretPosition) is not { } insertion) return null;
            return new RemoteTextPresence(insertion.Paragraph, insertion.Offset, insertion.Paragraph, insertion.Offset,
                insertion.Paragraph, insertion.Offset);
        }

        if (CaptureTextPosition(editor.Selection.Start) is not { } start ||
            CaptureTextPosition(editor.Selection.End) is not { } end) return null;
        var caret = CaptureTextPosition(editor.CaretPosition) == start ? start : end;
        return new RemoteTextPresence(start.Paragraph, start.Offset, end.Paragraph, end.Offset, caret.Paragraph, caret.Offset);
    }

    public void ShowPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers)
    {
        if (_editor is not WordTextCanvas canvas) return;
        if (peers.Count == 0 || IsPageViewOpen)
        {
            canvas.SetPresence([]);
            return;
        }
        var paragraphs = ProjectedPresenceParagraphs();
        canvas.SetPresence([.. peers.Where(peer => peer.Location is RemoteTextPresence)
            .Select(peer => RangeFor(peer, (RemoteTextPresence)peer.Location!, paragraphs))
            .OfType<WordPresenceRange>()]);
    }

    public string? DescribePresenceLocation(RemotePresenceLocation location)
    {
        if (location is not RemoteTextPresence text || _displayed is not { } document) return null;
        for (int i = 0; i < document.Paragraphs.Length; i++)
        {
            var paragraph = document.Paragraphs[i];
            if (paragraph.Id == text.CaretParagraph && text.CaretOffset >= 0 &&
                text.CaretOffset <= paragraph.Runs.Sum(run => run.Picture is not null ? 1 : run.Text.Length))
                return $"第 {i + 1} 段 · 字符 {text.CaretOffset + 1}";
        }
        return null;
    }

    /// <summary>Select a resolved body search range using its stable paragraph identifier and UTF-16 offsets.</summary>
    public bool SelectSearchResult(RemoteTextPresence range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (_editor is not { } editor || range.StartParagraph != range.EndParagraph || range.StartOffset >= range.EndOffset)
            return false;
        if (IsPageViewOpen) ClosePageView(restoreFocus: false);
        var paragraphs = ProjectedPresenceParagraphs();
        if (PresencePointer(range.StartParagraph, range.StartOffset, paragraphs) is not { } start ||
            PresencePointer(range.EndParagraph, range.EndOffset, paragraphs) is not { } end) return false;
        editor.Selection.Select(start, end);
        var bounds = start.GetCharacterRect(LogicalDirection.Forward);
        if (!bounds.IsEmpty) editor.BringIntoView(bounds);
        editor.Focus();
        return true;
    }

    public bool LocatePresence(RemotePresenceLocation location)
    {
        if (location is not RemoteTextPresence text || _editor is not { } editor) return false;
        var paragraphs = ProjectedPresenceParagraphs();
        if (PresencePointer(text.CaretParagraph, text.CaretOffset, paragraphs) is not { } caret) return false;
        if (IsPageViewOpen) ClosePageView(restoreFocus: false);
        var bounds = caret.GetCharacterRect(LogicalDirection.Forward);
        if (bounds.IsEmpty) return false;
        editor.BringIntoView(bounds);
        return true;
    }

    public override bool LocateCompatibilityTarget(CompatibilityTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!TryCommitPendingInput() || Session?.Snapshot.Document is not TextDocument document ||
            TextComments.Paragraphs(document).FirstOrDefault(paragraph => paragraph.Id == target.ContainerId) is not { } source)
            return false;

        if (target.ObjectId is { } figureId && document.Figures.Any(figure =>
                figure.Root.Id == figureId && figure.AnchorParagraphId == source.Id))
            return _tools.Figures.Reveal(figureId);
        if (IsPageViewOpen) ClosePageView(restoreFocus: false);
        if (target.ObjectId is not { } objectId) return NavigateTo(source.Id, 0, 0);
        if (!source.Runs.Any(run => run.Picture?.Id == objectId)) return false;
        if (UnfoldForVisibleParagraphs([source.Id])) RefreshFolds();
        return LocatePicture(source.Id, objectId) || NavigateTo(source.Id, 0, 0);
    }

    private Dictionary<Guid, Paragraph> ProjectedPresenceParagraphs()
    {
        var result = new Dictionary<Guid, Paragraph>();
        if (_editor is not { } editor) return result;
        foreach (var paragraph in editor.Document.Blocks.OfType<Paragraph>())
            if (_paragraphMap.TryGetValue(paragraph, out var mapped)) result.TryAdd(mapped.Id, paragraph);
        return result;
    }

    private static TextPointer? PresencePointer(Guid id, int offset, Dictionary<Guid, Paragraph> paragraphs)
    {
        if (!paragraphs.TryGetValue(id, out var paragraph) || offset < 0 ||
            offset > paragraph.ContentStart.GetOffsetToPosition(paragraph.ContentEnd) - ListPrefixLength(paragraph)) return null;
        return GetBodyPosition(paragraph, offset);
    }

    private static WordPresenceRange? RangeFor(RemotePresenceParticipant peer, RemoteTextPresence text, Dictionary<Guid, Paragraph> paragraphs)
    {
        var start = PresencePointer(text.StartParagraph, text.StartOffset, paragraphs);
        var end = PresencePointer(text.EndParagraph, text.EndOffset, paragraphs);
        var caret = PresencePointer(text.CaretParagraph, text.CaretOffset, paragraphs);
        return start is not null && end is not null && caret is not null && start.CompareTo(end) <= 0
            ? new(peer, start, end, caret) : null;
    }
}
