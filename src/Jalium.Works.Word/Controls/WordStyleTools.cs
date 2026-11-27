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
    }

    private void UnbindStyleInspector()
    {
        CloseStyleInspector();
        if (_styles is not { } panel) return;
        panel.Dismissed -= StyleInspectorDismissed;
        panel.SaveRequested -= SaveNamedStyle;
        panel.ApplyRequested -= ApplyNamedStyle;
        _styles = null;
    }

    private void StyleInspectorDismissed(object? sender, EventArgs e) => CloseStyleInspector();

    private void CloseStyleInspector()
    {
        StylesVisibility = Visibility.Collapsed;
        if (_styles is not { } panel) return;
        panel.Styles = null;
        panel.Paragraph = null;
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
        panel.Styles = document.Styles ?? TextStyleResolver.BuiltIn;
        panel.CanModify = CanEdit && document.EditingProtection?.IsActive != true;
        panel.Paragraph = ReadNavigationRange(document) is { } range
            ? document.Paragraphs.FirstOrDefault(item => item.Id == range.ParagraphId) : null;
    }

    private void StyleSelectionChanged(object? sender, EventArgs e)
    {
        if (!_projecting && StylesVisibility == Visibility.Visible && Session?.Snapshot.Document is TextDocument document)
            RefreshStyleInspector(document);
    }

    private void SaveNamedStyle(object? sender, TextParagraphStyle style)
    {
        if (_styles is not { CanModify: true } panel) return;
        CommitPendingInput();
        panel.Status = Execute(new SetTextParagraphStyle(style)) ? $"已保存“{style.Name}”。" : "样式未更改。";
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
