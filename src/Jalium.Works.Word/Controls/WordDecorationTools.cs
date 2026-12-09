using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordPageDecorationsPanel? _decorations;

    public static readonly DependencyProperty DecorationVisibilityProperty = DependencyProperty.Register(nameof(DecorationVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility DecorationVisibility { get => (Visibility)GetValue(DecorationVisibilityProperty)!; private set => SetValue(DecorationVisibilityProperty, value); }

    private void BindDecorations()
    {
        UnbindDecorations();
        _decorations = GetTemplateChild("PART_PageDecorations") as WordPageDecorationsPanel;
        if (_decorations is null) { CloseDecorations(); return; }
        _decorations.ActionRequested += DecorationAction;
        _decorations.Dismissed += DecorationDismissed;
    }

    private void UnbindDecorations()
    {
        if (_decorations is null) return;
        _decorations.ActionRequested -= DecorationAction;
        _decorations.Dismissed -= DecorationDismissed;
        _decorations = null;
    }

    private void ToggleDecorations()
    {
        if (DecorationVisibility == Visibility.Visible) { CloseDecorations(); return; }
        if (_decorations is not { } panel || Session?.Snapshot.Document is not TextDocument document ||
            !_tools.PageBands.Close() || !_tools.Pictures.Close()) return;
        _tools.Sections.Close();
        CloseProofing();
        _tools.Figures.Close();
        _tools.Navigation.Close();
        _tools.TablesVisible = false;
        CloseRevisions();
        CloseComments();
        CloseNotes();
        CloseReferences();
        DecorationVisibility = Visibility.Visible;
        RefreshDecorations(document);
        panel.SectionIndex = CaretSection(document);
    }

    private void CloseDecorations()
    {
        DecorationVisibility = Visibility.Collapsed;
        if (_decorations is { } panel) { panel.Document = null; panel.CanModify = false; panel.Status = ""; }
    }

    private void RefreshDecorations(TextDocument document)
    {
        if (DecorationVisibility != Visibility.Visible || _decorations is not { } panel) return;
        panel.Document = document;
        panel.CanModify = !IsPageViewOpen && Session is { IsReadOnly: false };
    }

    private void DecorationDismissed(object? sender, EventArgs args) => CloseDecorations();

    private void DecorationAction(object? sender, WordDecorationAction action)
    {
        if (_decorations is not { } panel || Session is not { } session || session.Snapshot.Document is not TextDocument document) return;
        if (action.Kind == WordDecorationActionKind.FollowCaret) { panel.SectionIndex = CaretSection(document); return; }
        if (action.Kind == WordDecorationActionKind.Preview) { if (!IsPageViewOpen) OpenPageView(); return; }
        if (!panel.CanModify) return;
        if (action.Kind == WordDecorationActionKind.ChooseImage) { _ = ChooseDecorationImageAsync(document, panel, action.SectionIndex); return; }
        if (action.SectionIndex < 0 || action.SectionIndex > document.SectionBreaks.Length ||
            !ReferenceEquals(panel.Document, document)) { panel.Status = "文档已有变更，请重新选择分节。"; return; }
        var anchor = action.SectionIndex == 0 ? (Guid?)null : document.SectionBreaks[action.SectionIndex - 1].AfterParagraphId;
        try
        {
            var edits = action.Kind == WordDecorationActionKind.Apply
                ? WordSdk.CreateDecorationEdits(document, anchor, action.Decorations, action.Image, action.DifferentFirst, action.DifferentEven)
                    .Add(new SetTextPageBackground(action.Background))
                : [new SetTextPageDecorations(anchor, null)];
            var snapshot = session.Snapshot;
            if (!ReferenceEquals(snapshot.Document, document)) { panel.Status = "文档已有变更，请重新选择分节。"; return; }
            var attributed = edits.Select(edit => edit is TextSectionFormatEdit section ? AttributeSectionEdit(section) : edit).ToImmutableArray();
            session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", new EditBatch(attributed), "Desktop"));
            panel.Status = "页面设置已应用。";
        }
        catch (Exception error) { panel.Status = error.Message; }
    }

    private int CaretSection(TextDocument document)
    {
        if (ReadNavigationRange(document) is not { } range) return 0;
        int section = 0;
        foreach (var paragraph in document.Paragraphs)
        {
            if (paragraph.Id == range.ParagraphId) return section;
            if (section < document.SectionBreaks.Length && document.SectionBreaks[section].AfterParagraphId == paragraph.Id) section++;
        }
        return 0;
    }

    private async Task ChooseDecorationImageAsync(TextDocument document, WordPageDecorationsPanel panel, int section)
    {
        if (Window.GetWindow(this) is not { } window) return;
        var choose = new Microsoft.Win32.OpenFileDialog { Title = "选择水印图片", Filter = "PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg" };
        if (choose.ShowDialog(window) != true) return;
        try
        {
            var asset = await RasterAsset.OpenAsync(choose.FileName);
            if (ReferenceEquals(_decorations, panel) && ReferenceEquals(Session?.Snapshot.Document, document) &&
                panel.SectionIndex == section && DecorationVisibility == Visibility.Visible)
                panel.SetImage(asset, Path.GetFileName(choose.FileName));
        }
        catch (Exception error) { if (ReferenceEquals(_decorations, panel)) panel.Status = error.Message; }
    }
}
