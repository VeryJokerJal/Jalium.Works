using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordReferencesPanel? _references;
    private readonly LatestUiRequest _referenceLocation = new();

    public static readonly DependencyProperty ReferencesVisibilityProperty = DependencyProperty.Register(nameof(ReferencesVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility ReferencesVisibility
    {
        get => (Visibility)GetValue(ReferencesVisibilityProperty)!;
        private set => SetValue(ReferencesVisibilityProperty, value);
    }

    private void BindReferences()
    {
        UnbindReferences();
        _references = GetTemplateChild("PART_References") as WordReferencesPanel;
        if (_references is null) { CloseReferences(); return; }
        _references.ActionRequested += ReferenceAction;
        _references.Dismissed += ReferencesDismissed;
    }

    private void UnbindReferences()
    {
        _referenceLocation.Cancel();
        if (_references is null) return;
        _references.ActionRequested -= ReferenceAction;
        _references.Dismissed -= ReferencesDismissed;
        _references = null;
    }

    private void ToggleReferences()
    {
        if (ReferencesVisibility == Visibility.Visible) { CloseReferences(); return; }
        if (_references is null || Session?.Snapshot.Document is not TextDocument document || !_tools.PageBands.Close() || !_tools.Pictures.Close()) return;
        _tools.Sections.Close();
        CloseProofing();
        _tools.Figures.Close();
        _tools.Navigation.Close();
        _tools.TablesVisible = false;
        CloseComments();
        CloseRevisions();
        CloseDecorations();
        CloseNotes();
        ReferencesVisibility = Visibility.Visible;
        RefreshReferences(document);
    }

    private void CloseReferences()
    {
        if (ReferencesVisibility != Visibility.Visible) return;
        _referenceLocation.Cancel();
        ReferencesVisibility = Visibility.Collapsed;
        if (_references is not { } panel) return;
        panel.Document = null;
        panel.CanModify = false;
        panel.Reset();
    }

    private void RefreshReferences(TextDocument document)
    {
        if (_references is not { } panel || ReferencesVisibility != Visibility.Visible) return;
        panel.Document = document;
        panel.CanModify = CanEdit && !_workingFields;
    }

    private void ReferencesDismissed(object? sender, EventArgs e) => CloseReferences();

    private void ReferenceAction(object? sender, WordReferenceAction action)
    {
        if (_references is not { } panel || Session?.Snapshot.Document is not TextDocument document) return;
        if (action.Kind == WordReferenceActionKind.Locate && action.ParagraphId is { } id)
        {
            _referenceLocation.Cancel();
            if (IsPageViewOpen || !NavigateTo(id, action.Start, action.Length))
                _ = LocateReferencePageAsync(Session.Snapshot, id, action.Start);
            return;
        }
        if (!panel.CanModify || !ReferenceEquals(panel.Document, document)) return;
        _ = RunReferenceEditAsync(panel, action);
    }

    private async Task RunReferenceEditAsync(WordReferencesPanel panel, WordReferenceAction action)
    {
        if (!CanEdit || _workingFields || Session is not { } session) return;
        if (!TryCommitPendingInput() || session.Snapshot is not { Document: TextDocument document } snapshot) return;
        var selection = ReadNavigationRange(document);
        var fixedSelection = IsPageViewOpen ? _pageView?.TextSelection(snapshot) : null;
        Guid? directoryAfter = IsPageViewOpen ? fixedSelection?.End.ParagraphId : selection?.ParagraphId;
        if (action.Kind is WordReferenceActionKind.InsertDirectory or WordReferenceActionKind.InsertBibliography &&
            (directoryAfter is not { } target || !document.Paragraphs.Any(paragraph => paragraph.Id == target)))
        {
            panel.Status = "请先在要插入位置之前的正文段落放置光标。";
            return;
        }
        if (action.Kind is WordReferenceActionKind.InsertReference or WordReferenceActionKind.InsertHeadingReference or WordReferenceActionKind.MoveCaption &&
            selection is not { Length: 0 } ||
            action.Kind == WordReferenceActionKind.InsertBibliographyCitation && !(IsPageViewOpen
                ? fixedSelection?.Start == fixedSelection?.End && fixedSelection is not null : selection is { Length: 0 }))
        {
            panel.Status = "请先在目标正文段落放置光标。";
            return;
        }
        using var request = _fieldRequest.Begin();
        if (request is null) return;
        _workingFields = true;
        _tools.Refresh();
        try
        {
            (DocumentEdit? Edit, Guid? FocusParagraph, int Changed) planned = action.Kind switch
            {
                WordReferenceActionKind.UpdateFields => await PrepareRefreshAsync().ConfigureAwait(false),
                WordReferenceActionKind.SaveDirectoryMark or WordReferenceActionKind.DeleteDirectoryMark => (PrepareDirectoryMark(), (Guid?)null, 0),
                WordReferenceActionKind.InsertDirectory => await WordSdk.PrepareDirectoryCommandAsync(snapshot, action.DirectoryKind,
                    directoryAfter!.Value, request.Token).ConfigureAwait(false),
                WordReferenceActionKind.SaveBibliographySource or WordReferenceActionKind.RemoveBibliographySource or
                WordReferenceActionKind.SetBibliographyStyle or WordReferenceActionKind.InsertBibliographyCitation or
                WordReferenceActionKind.InsertBibliography => await PrepareBibliographyAsync(request.Token).ConfigureAwait(false),
                _ => await WordSdk.PrepareStructureEditAsync(snapshot, Prepare, request.Token).ConfigureAwait(false)
            };
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(session, Session)) return;
                if (planned.Edit is not null)
                    session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", planned.Edit, "Desktop"));
                if (planned.FocusParagraph is { } focus)
                {
                    if (action.Kind is not (WordReferenceActionKind.InsertDirectory or WordReferenceActionKind.InsertBibliography)) panel.FocusCaption(focus);
                    NavigateTo(focus, 0, 0);
                }
                if (action.Kind is WordReferenceActionKind.SaveDirectoryMark or WordReferenceActionKind.DeleteDirectoryMark)
                    panel.FinishDirectoryMark();
                if (action.Kind == WordReferenceActionKind.SaveBibliographySource) panel.FinishBibliographySource();
                panel.Status = action.Kind switch
                {
                    WordReferenceActionKind.AddCaption => "已插入题注。",
                    WordReferenceActionKind.InsertReference or WordReferenceActionKind.InsertHeadingReference => "已在光标处插入交叉引用。",
                    WordReferenceActionKind.MoveCaption => "已移动对象和题注，并更新引用。",
                    WordReferenceActionKind.DeleteCaption => "已移除题注。可在引用问题中定位受影响的引用。",
                    WordReferenceActionKind.SaveDirectoryMark => "已保存标记，可更新目录。",
                    WordReferenceActionKind.DeleteDirectoryMark => "已移除标记，可更新目录。",
                    WordReferenceActionKind.InsertDirectory => action.DirectoryKind == WordDirectoryKind.Index ? "已插入索引。" : "已插入引文目录。",
                    WordReferenceActionKind.SaveBibliographySource => "已保存文献来源。",
                    WordReferenceActionKind.RemoveBibliographySource => "已移除文献来源。",
                    WordReferenceActionKind.SetBibliographyStyle => "已应用文献样式。",
                    WordReferenceActionKind.InsertBibliographyCitation => "已插入引文。",
                    WordReferenceActionKind.InsertBibliography => "已生成参考文献表。",
                    _ => planned.Changed == 0 ? "域结果已是最新。" : $"已更新 {planned.Changed} 个域。"
                };
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => panel.Status = error.Message).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _workingFields = false;
                _tools.Refresh();
            }).ConfigureAwait(false);
        }

        WordSdk.StructureEdit Prepare(DocumentSnapshot source) => action.Kind switch
        {
            WordReferenceActionKind.AddCaption => WordSdk.InsertCaption(source, action.ObjectId!.Value, action.Text ?? ""),
            WordReferenceActionKind.InsertReference => WordSdk.InsertReference(source, selection!.Value.ParagraphId, selection.Value.Start,
                action.CaptionId!.Value, action.ReferenceKind),
            WordReferenceActionKind.InsertHeadingReference => WordSdk.InsertHeadingReference(source, selection!.Value.ParagraphId,
                selection.Value.Start, action.ParagraphId!.Value, action.HeadingKind),
            WordReferenceActionKind.MoveCaption => WordSdk.MoveCaption(source, action.CaptionId!.Value, selection!.Value.ParagraphId),
            WordReferenceActionKind.DeleteCaption => WordSdk.RemoveCaption(source, action.CaptionId!.Value),
            _ => throw new InvalidOperationException("无法处理当前题注操作。")
        };

        DocumentEdit PrepareDirectoryMark()
        {
            var mark = action.DirectoryMark;
            var range = IsPageViewOpen ? null : ReadNavigationSelection(document, includeCells: true);
            var position = mark?.Position ??
                (fixedSelection is { } page && page.Start.ParagraphId == page.End.ParagraphId ? page.End : null) ??
                (range is { } selected && selected.First.Id == selected.Last.Id ? new TextRangePoint(selected.Last.Id, selected.End) : null)
                ?? throw new InvalidOperationException("请在一个正文段落或表格单元格内放置光标或选择文字。");
            string? instruction = action.IndexEntry is { } entry ? WordDirectoryCode.IndexInstruction(entry)
                : action.Citation is { } citation ? WordDirectoryCode.CitationInstruction(citation) : null;
            return WordSdk.PrepareDirectoryMark(document, position, instruction,
                action.IndexEntry?.PageRangeBookmark ?? action.Citation?.PageRangeBookmark, mark?.Id);
        }

        async Task<(DocumentEdit? Edit, Guid? FocusParagraph, int Changed)> PrepareBibliographyAsync(CancellationToken token)
        {
            var prepared = await (action.Kind switch
            {
                WordReferenceActionKind.SaveBibliographySource => WordSdk.PrepareBibliographyStoreAsync(snapshot,
                    store => store.Upsert(action.BibliographySource!), token),
                WordReferenceActionKind.SetBibliographyStyle => WordSdk.PrepareBibliographyStoreAsync(snapshot,
                    store => store.SetStyle(action.BibliographyStyle!.Value), token),
                WordReferenceActionKind.RemoveBibliographySource => WordSdk.PrepareRemoveBibliographySourceAsync(snapshot, action.Text!, token),
                WordReferenceActionKind.InsertBibliographyCitation => WordSdk.PrepareCitationAsync(snapshot,
                    IsPageViewOpen ? fixedSelection!.Value.Start : new(selection!.Value.ParagraphId, selection.Value.Start),
                    [action.BibliographyCitation!], null, token),
                _ => WordSdk.PrepareBibliographyAsync(snapshot, directoryAfter!.Value, "参考文献", [], token)
            }).ConfigureAwait(false);
            return (prepared.Edit, prepared.Focus, prepared.Changed);
        }

        async Task<(DocumentEdit? Edit, Guid? FocusParagraph, int Changed)> PrepareRefreshAsync()
        {
            var planned = await WordSdk.PrepareFieldCommandAsync(snapshot, null, request.Token).ConfigureAwait(false);
            return (planned.Edit, null, planned.Changed);
        }
    }

    private async Task LocateReferencePageAsync(DocumentSnapshot snapshot, Guid paragraph, int offset)
    {
        using var request = _referenceLocation.Begin();
        if (request is null) return;
        try
        {
            WordLayoutAnchor anchor = new(paragraph, offset);
            var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [anchor], request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_references is not { } panel || Session?.Snapshot != snapshot) return;
                if (!layout.Locations.TryGetValue(anchor, out var location)) { panel.Status = "无法在当前版式定位此位置。"; return; }
                if (!IsPageViewOpen) OpenPageView();
                _pageView?.NavigateOutlinePage(location.Page);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => { if (_references is { } panel) panel.Status = error.Message; }).ConfigureAwait(false);
        }
    }
}
