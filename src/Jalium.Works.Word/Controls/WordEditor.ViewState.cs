using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A body paragraph and its character offset, with an ordinal for formats that recreate paragraph IDs.</summary>
public readonly record struct WordCaretLocation(Guid ParagraphId, int ParagraphNumber, int CharacterOffset);

/// <summary>The zoom, body viewport and optional fixed-page view of one Word editor.</summary>
public sealed record WordViewState(double Zoom, EditorViewport Body, WordCaretLocation? Caret = null,
    FixedPageViewport? Pages = null)
{
    /// <summary>Whether the fixed-page view follows the reading viewport width.</summary>
    public bool FitPageWidth { get; init; }

    /// <summary>The magnification at which the fixed-page scroll offsets were captured.</summary>
    public double? PageViewZoom { get; init; }

    /// <summary>The palette used when displaying the fixed-page view.</summary>
    public DocumentReadingTheme ReadingTheme { get; init; }
}

[TemplatePart(Name = "PART_TextScroll", Type = typeof(ScrollViewer))]
public partial class WordEditor
{
    private ScrollViewer? _bodyScroll;
    private WordViewState? _restoredView;

    /// <summary>Captures the current view after a document has been displayed, or a view pending restoration.</summary>
    public WordViewState? CaptureViewState()
    {
        if (_restoredView is { } pending) return pending;
        if (Session is null || _editor is null || _displayed is not { } text) return null;
        WordCaretLocation? caret = null;
        if (CaptureTextPosition(_editor.CaretPosition) is { } location)
            for (int index = 0; index < text.Paragraphs.Length; index++)
                if (text.Paragraphs[index].Id == location.Paragraph)
                {
                    caret = new(location.Paragraph, index + 1, location.Offset);
                    break;
                }
        var pages = IsPageViewOpen && !_showingMergePreview ? _pageView?.CaptureViewport() : null;
        return new(Zoom, EditorViewport.Capture(_bodyScroll), caret, pages?.View)
        {
            FitPageWidth = FitPageWidth,
            PageViewZoom = pages?.Zoom,
            ReadingTheme = ReadingTheme
        };
    }

    /// <summary>Restores a view of the current session, deferring placement until its template is laid out.</summary>
    public bool RestoreViewState(WordViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (Session is null || !TryCommitPendingInput()) return false;
        Zoom = view.Zoom;
        FitPageWidth = view.FitPageWidth;
        ReadingTheme = view.ReadingTheme;
        _restoredView = view with { Zoom = Zoom, ReadingTheme = ReadingTheme };
        QueueRestoredView();
        return true;
    }

    private void BindViewScroll(ScrollViewer? scroll)
    {
        if (_bodyScroll is not null) _bodyScroll.ScrollChanged -= ViewScrollChanged;
        _bodyScroll = scroll;
        if (_bodyScroll is not null) _bodyScroll.ScrollChanged += ViewScrollChanged;
    }

    private void ViewScrollChanged(object sender, ScrollChangedEventArgs e) => QueueRestoredView();

    private void QueueRestoredView()
    {
        if (_restoredView is not null) _ = Dispatcher.BeginInvoke(ApplyRestoredView);
    }

    private void ApplyRestoredView()
    {
        if (_restoredView is not { } view || Session is not { } session || _editor is null || _displayed is null)
            return;
        if (_bodyScroll is { } viewer)
        {
            viewer.UpdateLayout();
            if (!EditorViewport.CanApply(viewer)) return;
        }
        _restoredView = null;
        RestoreViewCaret(view.Caret);
        if (_bodyScroll is { } scroll) view.Body.Apply(scroll);

        if (view.Pages is { } pages && _pageView is { } pageView)
        {
            CloseProofing();
            _showingMergePreview = false;
            SetPageViewOpen(true);
            pageView.SetSnapshot(session.Snapshot);
            pageView.RestoreViewport(pages, view.PageViewZoom);
            if (_editor.IsKeyboardFocusWithin) pageView.Focus();
            _tools.Refresh();
        }
        else ClosePageView(restoreFocus: false);
    }

    private void RestoreViewCaret(WordCaretLocation? saved)
    {
        if (saved is not { } location || _displayed is not { } text || _editor is not { } editor) return;
        var paragraphs = new Dictionary<Guid, Paragraph>();
        foreach (var paragraph in editor.Document.Blocks.OfType<Paragraph>())
            if (_paragraphMap.TryGetValue(paragraph, out var model))
                paragraphs.TryAdd(model.Id, paragraph);
        Guid paragraphId = paragraphs.ContainsKey(location.ParagraphId) ? location.ParagraphId :
            location.ParagraphNumber >= 1 && location.ParagraphNumber <= text.Paragraphs.Length
                ? text.Paragraphs[location.ParagraphNumber - 1].Id : Guid.Empty;
        if (RestoreTextPosition(new SavedTextPosition(paragraphId, Math.Max(0, location.CharacterOffset)), paragraphs) is not { } position)
            return;
        editor.CaretPosition = position;
        editor.Selection.Select(position, position);
    }

}
