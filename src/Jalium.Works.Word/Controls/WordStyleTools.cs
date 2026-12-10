using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordStyleInspector? _styles;

    public static readonly DependencyProperty StylesVisibilityProperty = DependencyProperty.Register(nameof(StylesVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));

    public Visibility StylesVisibility
    {
        get => (Visibility)GetValue(StylesVisibilityProperty)!;
        private set => SetValue(StylesVisibilityProperty, value);
    }

    private void BindStyleInspector()
    {
        UnbindStyleInspector();
        _styles = GetTemplateChild("PART_Styles") as WordStyleInspector;
        if (_styles is not { } panel) return;
        panel.Dismissed += StyleInspectorDismissed;
        panel.SaveRequested += SaveNamedStyle;
        panel.ApplyRequested += ApplyNamedStyle;
        panel.CharacterSaveRequested += SaveNamedCharacterStyle;
        panel.CharacterApplyRequested += ApplyNamedCharacterStyle;
        panel.ThemeSaveRequested += SaveDocumentStyleTheme;
    }

    private void UnbindStyleInspector()
    {
        CloseStyleInspector();
        if (_styles is not { } panel) return;
        panel.Dismissed -= StyleInspectorDismissed;
        panel.SaveRequested -= SaveNamedStyle;
        panel.ApplyRequested -= ApplyNamedStyle;
        panel.CharacterSaveRequested -= SaveNamedCharacterStyle;
        panel.CharacterApplyRequested -= ApplyNamedCharacterStyle;
        panel.ThemeSaveRequested -= SaveDocumentStyleTheme;
        _styles = null;
    }

    private void StyleInspectorDismissed(object? sender, EventArgs e) => CloseStyleInspector();

    private void CloseStyleInspector()
    {
        StylesVisibility = Visibility.Collapsed;
        if (_styles is not { } panel) return;
        panel.Styles = null;
        panel.Paragraph = null;
        panel.NumberingStyles = null;
        panel.HasTextSelection = false;
        panel.CanModify = false;
    }

    private void ToggleStyleInspector()
    {
        if (StylesVisibility == Visibility.Visible) { CloseStyleInspector(); return; }
        CommitPendingInput();
        if (_styles is not { } panel || Session?.Snapshot.Document is not TextDocument document ||
            !_tools.PageBands.Close() || !_tools.Pictures.Close())
            return;
        _tools.Sections.Close(); _tools.Navigation.Close(); _tools.Figures.Close(); _tools.Protection.Close(); _tools.MailMerge.Close();
        _tools.Mailing.Close();
        CloseComments(); CloseRevisions(); CloseProofing(); CloseDecorations(); CloseNotes(); CloseReferences();
        _tools.TablesVisible = false;
        ClosePageView(restoreFocus: false);
        StylesVisibility = Visibility.Visible;
        RefreshStyleInspector(document);
        panel.SelectParagraphStyle();
    }

    private void RefreshStyleInspector(TextDocument document)
    {
        if (_styles is not { } panel || StylesVisibility != Visibility.Visible) return;
        if (panel.NumberingStyles is not ImmutableArray<TextNamedNumberingStyle> names || names != document.NumberingStyles)
            panel.NumberingStyles = document.NumberingStyles;
        panel.Styles = document.Styles ?? TextStyleResolver.BuiltIn;
        panel.CanModify = CanEdit && document.EditingProtection?.IsActive != true;
        panel.Paragraph = ReadNavigationRange(document) is { } range
            ? document.Paragraphs.FirstOrDefault(item => item.Id == range.ParagraphId) : null;
        panel.HasTextSelection = _editor is { } editor && RichPasteSelection(editor, document) is { } selection && selection.Start != selection.End;
    }

    private void BodySelectionChanged(object? sender, EventArgs e)
    {
        if (_projecting) return;
        StatisticsSelectionChanged();
        _tools.Sections.RefreshPagination();
        _tools.Sections.RefreshParagraphLayout();
        if (StylesVisibility == Visibility.Visible && Session?.Snapshot.Document is TextDocument document)
            RefreshStyleInspector(document);
    }

    private void SaveNamedStyle(object? sender, TextParagraphStyle style)
    {
        SaveStyle(new SetTextParagraphStyle(style), style.Properties, style.Name);
    }

    private void SaveNamedCharacterStyle(object? sender, TextCharacterStyle style) =>
        SaveStyle(new SetTextCharacterStyle(style), style.Properties, style.Name);

    private void SaveStyle(DocumentEdit edit, TextStyleProperties? properties, string name)
    {
        if (_styles is not { CanModify: true } panel || !TryCommitPendingInput() || Session?.Snapshot.Document is not TextDocument text) return;
        if (text.Styles?.Theme is null && (properties?.ThemeColor is not null || properties?.Fonts?.UsesTheme == true))
            edit = new EditBatch([new SetTextTheme(TextTheme.CreateDefault()), edit]);
        panel.Status = Execute(edit) ? $"已保存“{name}”。" : "样式未更改。";
    }

    private void SaveDocumentStyleTheme(object? sender, TextTheme theme)
    {
        if (_styles is not { CanModify: true } panel || !TryCommitPendingInput()) return;
        panel.Status = Execute(new SetTextTheme(theme)) ? "主题已保存。" : "主题未更改。";
    }

    private void ApplyNamedStyle(object? sender, string id)
    {
        if (_styles is not { CanModify: true } panel) return;
        CommitPendingInput();
        if (Session?.Snapshot.Document is not TextDocument document || ReadNavigationRange(document) is not { } range)
        {
            panel.Status = "请将光标放在单个正文段落内。";
            return;
        }
        if (Execute(new SetTextParagraphStyleAssignment(range.ParagraphId, id)))
            panel.Status = "样式已应用，直接格式已保留。";
    }

    private void ApplyNamedCharacterStyle(object? sender, string? id)
    {
        if (_styles is not { CanModify: true } panel || !TryCommitPendingInput() || _editor is not { } editor ||
            Session?.Snapshot.Document is not TextDocument document || RichPasteSelection(editor, document) is not { } range) return;
        var paragraphs = document.Paragraphs;
        int first = DocumentValidation.FindIndex(paragraphs, paragraph => paragraph.Id == range.Start.ParagraphId);
        int last = DocumentValidation.FindIndex(paragraphs, paragraph => paragraph.Id == range.End.ParagraphId);
        if (first < 0 || last < first) return;
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>();
        try
        {
            for (int index = first; index <= last; index++)
            {
                var paragraph = paragraphs[index];
                if (_chapterOwners.ContainsKey(paragraph.Id)) continue;
                int start = index == first ? range.Start.Offset : 0;
                int end = index == last ? range.End.Offset : paragraph.Text.Length;
                if (end > start && WordSdk.CreateCharacterStyleEdit(document, paragraph, start, end - start, id, CurrentRevisionAuthor) is { } edit)
                    edits.Add(edit);
            }
        }
        catch (InvalidDataException error)
        {
            panel.Status = error.Message;
            return;
        }
        if (edits.Count == 0)
        {
            panel.Status = "选区的字符样式未更改。";
            return;
        }
        if (Execute(edits.Count == 1 ? edits[0] : new EditBatch(edits.ToImmutable())))
            panel.Status = id is null ? "已清除选区的字符样式。" : "字符样式已应用，直接格式已保留。";
    }

    private void ApplyRoleStyle(TextStyleSheet sheet, Guid paragraphId, ParagraphRole role)
    {
        string? id = role == ParagraphRole.Body ? null : TextStyleResolver.IdFor(role);
        var assignment = new SetTextParagraphStyleAssignment(paragraphId, id);
        if (id is null || sheet.ParagraphStyles.Any(style => style.Id == id))
        {
            Execute(assignment);
            return;
        }
        var definition = TextStyleResolver.BuiltIn.ParagraphStyles.First(style => style.Id == id) with { BasedOn = sheet.DefaultStyleId };
        Execute(new EditBatch([new SetTextParagraphStyle(definition), assignment]));
    }
}
