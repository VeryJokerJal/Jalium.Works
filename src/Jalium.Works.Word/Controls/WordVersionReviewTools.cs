using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed class WordReviewOpenEventArgs(ImmutableArray<WordReviewVersion> versions, WordReviewFragment? fragment, bool showRevisions) : EventArgs
{
    public ImmutableArray<WordReviewVersion> Versions { get; } = versions;
    public WordReviewFragment? Fragment { get; } = fragment;
    public bool ShowRevisions { get; } = showRevisions;
    public bool Handled { get; set; }
}

public partial class WordEditor
{
    private readonly LatestUiRequest _versionReviewRequest = new();
    private readonly LatestUiRequest _versionReviewLocation = new();
    private WordVersionReviewPane? _versionReview;
    private WordReviewVersion? _versionOriginal, _versionIncoming;
    private WordVersionComparison? _versionComparison;
    private WordVersionMerge? _versionMerge;

    public static readonly DependencyProperty VersionReviewVisibilityProperty = DependencyProperty.Register(nameof(VersionReviewVisibility),
        typeof(Visibility), typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));

    public Visibility VersionReviewVisibility
    {
        get => (Visibility)GetValue(VersionReviewVisibilityProperty)!;
        private set => SetValue(VersionReviewVisibilityProperty, value);
    }

    public event EventHandler<WordReviewOpenEventArgs>? ReviewOpenRequested;

    private void BindVersionReview()
    {
        UnbindVersionReview();
        _versionReview = GetTemplateChild("PART_VersionReview") as WordVersionReviewPane;
        if (_versionReview is { } pane) pane.ActionRequested += VersionReviewAction;
    }

    private void UnbindVersionReview()
    {
        CloseVersionReview();
        _versionReviewLocation.Cancel();
        if (_versionReview is not { } pane) return;
        pane.ActionRequested -= VersionReviewAction;
        _versionReview = null;
    }

    private void ToggleVersionReview()
    {
        if (VersionReviewVisibility == Visibility.Visible) { CloseVersionReview(); return; }
        if (_versionReview is null || Session is null || !_tools.PageBands.Close() || !_tools.Pictures.Close()) return;
        CloseRevisions(); CloseProofing(); CloseComments(); CloseDecorations(); CloseNotes(); CloseReferences();
        _tools.Figures.Close(); _tools.Navigation.Close(); _tools.Sections.Close();
        _tools.TablesVisible = false;
        VersionReviewVisibility = Visibility.Visible;
    }

    private void CloseVersionReview()
    {
        _versionReviewRequest.Cancel();
        VersionReviewVisibility = Visibility.Collapsed;
        _versionOriginal = null;
        _versionIncoming = null;
        _versionComparison = null;
        _versionMerge = null;
        _versionReview?.SetInputs(null, null);
        _versionReview?.SetBusy(false);
    }

    private void VersionReviewAction(object? sender, WordVersionReviewAction request)
    {
        if (_versionReview is not { } pane || sender != pane) return;
        if (request.Command == WordVersionReviewCommand.Close) { CloseVersionReview(); return; }
        _ = HandleVersionReviewAsync(pane, request.Command);
    }

    private async Task HandleVersionReviewAsync(WordVersionReviewPane pane, WordVersionReviewCommand command)
    {
        using var request = _versionReviewRequest.Begin();
        if (request is null || Session is not { } session) return;
        pane.Status = "";
        try
        {
            switch (command)
            {
                case WordVersionReviewCommand.SelectOriginal:
                case WordVersionReviewCommand.SelectIncoming:
                    if (Window.GetWindow(this) is not { } window) return;
                    bool original = command == WordVersionReviewCommand.SelectOriginal;
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = original ? "选择原稿" : "选择另一版审阅稿",
                        Filter = "Word 文档和 JWORK|*.docx;*.docm;*.dotx;*.dotm;*.doc;*.odt;*.rtf;*.html;*.htm;*.jwork"
                    };
                    if (picker.ShowDialog(window) != true) return;
                    pane.SetBusy(true);
                    await using (var selected = await WordSdk.OpenAsync(picker.FileName, request.Token).ConfigureAwait(false))
                    {
                        var snapshot = new WordReviewVersion(Path.GetFileNameWithoutExtension(picker.FileName), WordSdk.GetDocument(selected));
                        await UiState.PublishAsync(Dispatcher, request, () =>
                        {
                            if (original) _versionOriginal = snapshot;
                            else _versionIncoming = snapshot;
                            pane.SetInputs(_versionOriginal?.Name, _versionIncoming?.Name);
                        }).ConfigureAwait(false);
                    }
                    break;
                case WordVersionReviewCommand.Review:
                    if (!TryCommitPendingInput() || session.Snapshot.Document is not TextDocument body || _versionOriginal is not { } basis) return;
                    var current = new WordReviewVersion("当前文档 · 审阅快照", body);
                    pane.SetBusy(true);
                    pane.Status = "正在对齐文档版本…";
                    if (pane.IsMerge && _versionIncoming is { } incoming)
                    {
                        string author = CurrentRevisionAuthor;
                        var merge = await Task.Run(() => WordSdk.MergeReviewVersions(basis, current, incoming,
                            new(CurrentAuthor: author), request.Token), request.Token).ConfigureAwait(false);
                        await UiState.PublishAsync(Dispatcher, request, () =>
                        {
                            _versionMerge = merge;
                            pane.SetMerge(merge);
                        }).ConfigureAwait(false);
                    }
                    else
                    {
                        var comparison = await Task.Run(() => WordSdk.CompareReviewVersions(basis, current,
                            new(IncomingAuthor: "版本比较"), request.Token), request.Token).ConfigureAwait(false);
                        await UiState.PublishAsync(Dispatcher, request, () =>
                        {
                            _versionComparison = comparison;
                            pane.SetComparison(comparison);
                        }).ConfigureAwait(false);
                    }
                    break;
                case WordVersionReviewCommand.OpenResult:
                    if (!pane.IsMerge && _versionComparison is { } compared)
                        OpenReviewVersions([compared.Review], pane.IncomingLocation, showRevisions: true);
                    else if (pane.IsMerge && _versionMerge is { } plan)
                    {
                        var decisions = pane.Decisions;
                        pane.SetBusy(true);
                        var result = await Task.Run(() => plan.Resolve(decisions, request.Token), request.Token).ConfigureAwait(false);
                        await UiState.PublishAsync(Dispatcher, request, () =>
                            OpenReviewVersions([result.Merged, .. result.RetainedVersions], null, showRevisions: true)).ConfigureAwait(false);
                    }
                    break;
                case WordVersionReviewCommand.OpenOriginal:
                    if ((pane.IsMerge ? _versionMerge?.Baseline : _versionComparison?.Original) is { } first)
                        OpenReviewVersions([first], pane.OriginalLocation, showRevisions: false);
                    break;
                case WordVersionReviewCommand.OpenCurrent:
                    if (_versionMerge?.Current is { } own) OpenReviewVersions([own], pane.CurrentLocation, showRevisions: false);
                    break;
                case WordVersionReviewCommand.OpenIncoming:
                    if ((pane.IsMerge ? _versionMerge?.Incoming : _versionComparison?.Revised) is { } second)
                        OpenReviewVersions([second], pane.IncomingLocation, showRevisions: false);
                    break;
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.Status = error.Message).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.SetBusy(false)).ConfigureAwait(false);
        }
    }

    private void OpenReviewVersions(ImmutableArray<WordReviewVersion> versions, WordReviewFragment? fragment, bool showRevisions)
    {
        var args = new WordReviewOpenEventArgs(versions, fragment, showRevisions);
        ReviewOpenRequested?.Invoke(this, args);
        if (args.Handled) return;
        foreach (var version in versions)
        {
            var session = version.Open();
            var editor = new WordEditor { SdkSession = session };
            var window = new Window { Title = version.Name, Content = editor, Width = 1050, Height = 760 };
            window.Closed += async (_, _) => { editor.Dispose(); await session.DisposeAsync(); };
            window.Show();
            editor.ShowReviewPosition(version == versions[0] ? fragment : null, showRevisions && version == versions[0]);
        }
    }

    internal void ShowReviewPosition(WordReviewFragment? fragment, bool showRevisions)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (showRevisions && RevisionVisibility != Visibility.Visible && _revisions is not null) ToggleRevisions();
            if (fragment?.Position is { } point && (IsPageViewOpen || !NavigateTo(point.ParagraphId, point.Offset, fragment.Length)))
                _ = LocateReviewPositionAsync(point);
        });
    }

    private async Task LocateReviewPositionAsync(TextRangePoint point)
    {
        if (Session?.Snapshot is not { } snapshot) return;
        using var request = _versionReviewLocation.Begin();
        if (request is null) return;
        try
        {
            WordLayoutAnchor anchor = new(point.ParagraphId, point.Offset);
            var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [anchor], request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (Session?.Snapshot != snapshot || !layout.Locations.TryGetValue(anchor, out var page)) return;
                if (!IsPageViewOpen) OpenPageView();
                _pageView?.NavigateOutlinePage(page.Page);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) { await UiState.PublishAsync(Dispatcher, request, () => Report?.Invoke(error.Message)).ConfigureAwait(false); }
    }
}
