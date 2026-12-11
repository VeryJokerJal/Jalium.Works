using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly ConditionalWeakTable<DocumentSession, InlineCellDraft> _unsubmittedCellDrafts = new();
    private Canvas? _inlineCellLayer;
    private WordTextCanvas? _inlineCellEditor;
    private Brush? _inlineCellBackground;
    private Brush? _inlineCellCaret;
    private WordInlineTableCell? _selectedBodyCell;
    private InlineCellDraft? _inlineCellDraft;
    private bool _committingInlineCell;

    private void BindInlineCellEditor()
    {
        _inlineCellLayer = GetTemplateChild("PART_CellEditorLayer") as Canvas;
        _inlineCellEditor = GetTemplateChild("PART_CellEditor") as WordTextCanvas;
        if (_inlineCellEditor is not { } editor || _inlineCellLayer is null) return;
        _inlineCellBackground = editor.Background;
        _inlineCellCaret = editor.CaretBrush;
        editor.PreviewKeyDown += InlineCellEditorKey;
        editor.TextChanged += InlineCellEdited;
        editor.LostFocus += InlineCellLostFocus;
        editor.SizeChanged += InlineCellEditorResized;
        if (_inlineCellDraft is { } draft)
        {
            PresentCellDraft(editor, draft);
            UpdateInlineCellPosition();
        }
    }

    private void UnbindInlineCellEditor()
    {
        if (_inlineCellEditor is { } editor)
        {
            editor.PreviewKeyDown -= InlineCellEditorKey;
            editor.TextChanged -= InlineCellEdited;
            editor.LostFocus -= InlineCellLostFocus;
            editor.SizeChanged -= InlineCellEditorResized;
            editor.ClearParagraphTabs();
            editor.SetPictureAssets(null);
            editor.SetInlineTableDocument(null);
            editor.TableParagraphId = null;
            editor.InlineTablePressed = null;
        }
        _inlineCellEditor = null;
        _inlineCellLayer = null;
        _inlineCellBackground = null;
        _inlineCellCaret = null;
    }

    private void SwitchInlineCellSession()
    {
        if (_inlineCellDraft is { } previous && !TryCommitInlineCell())
        {
            _unsubmittedCellDrafts.Remove(previous.Session);
            _unsubmittedCellDrafts.Add(previous.Session, previous);
        }
        CloseInlineCellDraft();
        SelectBodyCell(null);
        if (Session is not { } session || !_unsubmittedCellDrafts.TryGetValue(session, out var draft)) return;
        _unsubmittedCellDrafts.Remove(session);
        _inlineCellDraft = draft;
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_inlineCellDraft, draft) || _inlineCellEditor is not { } editor) return;
            PresentCellDraft(editor, draft);
            SelectBodyCell(draft.Cell);
            PositionInlineCell(draft.LastBounds, draft);
            UpdateInlineCellPosition();
            SetStatus("已恢复未提交的单元格草稿。");
            editor.Focus();
        });
    }

    private bool InlineTablePressed(WordInlineCellPlacement? placement, MouseButtonEventArgs e)
    {
        if (!TryCommitInlineCell()) return true;
        if (placement is not { } hit)
        {
            SelectBodyCell(null);
            return false;
        }
        if (_inlineCellEditor is null || _inlineCellLayer is null || (e.KeyboardModifiers & ModifierKeys.Control) != 0)
        {
            SelectBodyCell(null);
            return OpenInlineTableCell(hit.Cell);
        }

        _tables?.Commit();
        if (ResolveInlineCell(Session?.Snapshot.Document, hit.Cell) is not { } target) return false;
        var selected = hit.Cell with { Address = target.Slot.Range.Start };
        SelectBodyCell(selected);
        if (_tools.TablesVisible) _tables?.SelectInlineCell(selected, focus: false);
        if (e.ClickCount >= 2 && _editor is WordTextCanvas canvas)
            BeginInlineCellEdit(hit, e.GetPosition(canvas));
        else
            _editor?.Focus();
        return true;
    }

    private void SelectBodyCell(WordInlineTableCell? cell)
    {
        if (_selectedBodyCell != cell) _inlineCommentSelection = null;
        _selectedBodyCell = cell;
        if (_editor is WordTextCanvas canvas)
            canvas.SetInlineTableSelection(cell is { } selected ? (selected.TableId, selected.Address) : null);
    }

    private bool HandleSelectedCellKey(KeyEventArgs e)
    {
        if (_selectedBodyCell is not { } selected || _editor is not WordTextCanvas canvas || _inlineCellEditor is null)
            return false;
        if (e.Key == Key.Escape)
            SelectBodyCell(null);
        else if (e.Key is Key.F2 or Key.Enter && e.KeyboardModifiers == ModifierKeys.None)
        {
            if (canvas.LocateInlineCell(selected.TableId, selected.CellId) is { } placement) BeginInlineCellEdit(placement);
        }
        else if (e.Key == Key.Tab)
        {
            if (!MoveInlineCell(selected, e.IsShiftDown, edit: false)) return false;
        }
        else return false;
        e.Handled = true;
        return true;
    }

    private void BeginInlineCellEdit(WordInlineCellPlacement placement, Point? pointer = null,
        TextRangePoint? start = null, TextRangePoint? end = null)
    {
        if (IsPageViewOpen || _inlineCellEditor is not { } editor || _inlineCellLayer is null ||
            _editor is not WordTextCanvas canvas || Session is not { IsReadOnly: false } session ||
            session.Snapshot.Document is not TextDocument document || ResolveInlineCell(document, placement.Cell) is not { } target)
            return;
        if (document.EditingProtection is { IsActive: true })
        {
            SetStatus("当前文档启用了编辑限制，表格正文受保护。");
            return;
        }
        if (_tools.PageBands.IsOpen && !_tools.PageBands.Close() || !_tools.Pictures.Close()) return;

        var table = target.Table;
        var slot = target.Slot;
        var cell = placement.Cell with { Address = slot.Range.Start };
        SelectBodyCell(cell);
        var flow = new FlowDocument
        {
            PagePadding = new Thickness(0), FontFamily = new FontFamily("Segoe UI"),
            Foreground = editor.Foreground, FontSize = 10.75 * DipsPerPoint
        };
        var draft = new InlineCellDraft(session, cell, slot.Cell, flow, document.Assets, ViewStatus);
        editor.SetPictureAssets(document.Assets, document.Assets.IsEmpty && HasUncachedPictures(slot.Cell.Paragraphs));
        var styles = new TextStyleResolver(document.Styles);
        var tableStyle = new TextTableStyleResolver(document.TableStyles).ForTable(table).Resolve(slot);
        draft.Shading = tableStyle.Fill is { } fill && fill != TextTableStyleResolver.AutoFill ? UiState.Brush(fill) : null;
        draft.Caret = tableStyle.Text?.Color is { } color ? UiState.Brush(color) : null;
        var numbering = TextNumbering.Resolve(document);
        var margins = DocumentOutput.ResolveWordCellMargins(document, table, slot);
        var padding = new Thickness(margins.Left!.Value * DipsPerPoint, margins.Top!.Value * DipsPerPoint,
            margins.Right!.Value * DipsPerPoint, margins.Bottom!.Value * DipsPerPoint);
        draft.Padding = padding;
        var fitted = FitCellEditorPadding(padding, placement.Bounds);
        double width = Math.Max(1, placement.Bounds.Width - fitted.Left - fitted.Right - editor.BorderThickness.Left - editor.BorderThickness.Right);
        foreach (var model in slot.Cell.Paragraphs)
        {
            var style = styles.ForParagraph(model, tableStyle.Text);
            var marker = numbering.GetValueOrDefault(model.Id);
            var layout = TextStyleResolver.Layout(model, style, marker);
            var paragraph = new Paragraph { TextAlignment = ToAlignment(TextStyleResolver.Alignment(model, style, marker)) };
            ApplyRole(paragraph, model.Role, marker, style, layout, document.DefaultTabWidth);
            paragraph.FontSize = (style.PointSize ?? 10.75) * DipsPerPoint;
            paragraph.FontWeight = (style.Bold ?? table.Rows[slot.Row].Header) ? FontWeights.Bold : FontWeights.Normal;
            paragraph.Margin = new Thickness(paragraph.Margin.Left, layout.SpaceBefore * DipsPerPoint ?? 0,
                paragraph.Margin.Right, layout.SpaceAfter * DipsPerPoint ?? 0);
            PresentParagraph(paragraph, model, styles, style with { Bold = Equals(paragraph.FontWeight, FontWeights.Bold) }, editor, width);
            if (marker is { Text.Length: > 0 } or { PictureBullet: not null })
                ProjectListMarker(paragraph, marker, layout, document, editor);
            flow.Blocks.Add(paragraph);
            draft.Projected.Add(paragraph, new(model, [.. ReadInlines(paragraph.Inlines)], layout));
        }
        if (document.Tables.Any(child => child.ParentCellId == slot.Cell.Id))
        {
            var hierarchy = new TextTableHierarchy(document.Tables);
            var nested = hierarchy.Children(slot.Cell.Id).SelectMany(child =>
                new[] { child with { ParentCellId = null } }.Concat(hierarchy.Descendants(child))).ToImmutableArray();
            var paragraphs = nested.SelectMany(child => child.Rows).SelectMany(row => row.Cells).SelectMany(owner => owner.Paragraphs)
                .Select(para => para.Id).Concat(slot.Cell.Paragraphs.Select(para => para.Id)).ToHashSet();
            var page = document.GetFirstPageGeometry();
            draft.NestedPreview = document with
            {
                Paragraphs = slot.Cell.Paragraphs,
                Tables = nested,
                Page = new(width / DipsPerPoint, page.Height - page.Top - page.Bottom, 0, 0, 0, 0),
                PageBinding = TextPageBinding.Standard,
                SectionBreaks = [], Columns = null,
                Notes = [.. document.Notes.Where(note => paragraphs.Contains(note.ParagraphId))]
            };
        }
        _inlineCellDraft = draft;
        PresentCellDraft(editor, draft);
        PositionInlineCell(placement.Bounds, draft);
        SetStatus($"正在编辑 {slot.Range.Start} · Ctrl+Enter 提交 · Esc 取消");
        if (pointer is null && !placement.Bounds.IntersectsWith(canvas.VisibleViewport())) canvas.BringIntoView(placement.Bounds);
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_inlineCellDraft, draft) || !ReferenceEquals(_inlineCellEditor, editor)) return;
            editor.Focus();
            var caret = start is { } source ? CellPosition(source, afterPicture: true)
                : pointer is { } point ? editor.GetPositionFromPoint(canvas.TranslatePoint(point, editor), true) : null;
            caret ??= flow.Blocks.OfType<Paragraph>().Last().ContentEnd;
            var selectionEnd = end is { } last && start != end ? CellPosition(last, afterPicture: false) ?? caret : caret;
            editor.CaretPosition = caret;
            editor.Selection.Select(caret, selectionEnd);
        });

        TextPointer? CellPosition(TextRangePoint position, bool afterPicture)
        {
            foreach (var projected in draft.Projected)
                if (projected.Value.Model.Id == position.ParagraphId)
                    return GetBodyPosition(projected.Key, RichTextOffset(projected.Value.Display, position.Offset, afterPicture));
            return null;
        }
    }

    private bool RestorePageTextSelection(TextDocument document, TextRangePoint start, TextRangePoint end, TextRangePoint focus,
        int paragraphCount)
    {
        if (ContainsSelection(document.Paragraphs)) return NavigateTo(start, end);
        if (_editor is WordTextCanvas canvas)
        {
            if (UnfoldForVisibleParagraphs([focus.ParagraphId])) RefreshFolds();
            foreach (var table in document.Tables)
            foreach (var cell in table.Rows.SelectMany(row => row.Cells))
            {
                if (!cell.Paragraphs.Any(paragraph => paragraph.Id == focus.ParagraphId) ||
                    canvas.LocateInlineCell(table.Id, cell.Id) is not { } placement) continue;
                bool sameCell = ContainsSelection(cell.Paragraphs);
                BeginInlineCellEdit(placement, start: sameCell ? start : focus, end: sameCell ? end : focus);
                if (_inlineCellDraft is not null) return true;
                break;
            }
        }
        return NavigateTo(focus, focus);

        bool ContainsSelection(ImmutableArray<TextParagraph> story)
        {
            // A formatted page may include nested rows between two paragraphs of the same editor.
            for (int index = 0; index <= story.Length - paragraphCount; index++)
                if (story[index].Id == start.ParagraphId)
                    return story[index + paragraphCount - 1].Id == end.ParagraphId;
            return false;
        }
    }

    private void PresentCellDraft(WordTextCanvas editor, InlineCellDraft draft)
    {
        // The document session owns undo, including formatting and paragraph identities.
        editor.IsUndoEnabled = false;
        editor.SetCurrentValue(Control.BackgroundProperty, draft.Shading ?? _inlineCellBackground);
        editor.SetCurrentValue(RichTextBox.CaretBrushProperty, draft.Caret ?? _inlineCellCaret);
        editor.SetPictureAssets(draft.Assets, draft.Assets.Count == 0 && HasUncachedPictures(draft.Paragraphs));
        editor.SetEquationPresence(draft.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.Equation is not null)));
        editor.SetControlPresence(draft.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.ContentControl is not null)));
        editor.ClearParagraphTabs();
        if (draft.Session.Snapshot.Document is TextDocument document)
            foreach (var (paragraph, projected) in draft.Projected)
                if (projected.Layout is { } layout)
                    editor.RegisterParagraphTabs(paragraph, layout, projected.Model, document);
        editor.Document = draft.Flow;
        AutomationProperties.SetName(editor, $"正文表格 · {draft.Cell.Address}");
        BindCellNestedTables(editor, draft);
    }

    private void BindCellNestedTables(WordTextCanvas editor, InlineCellDraft draft)
    {
        if (draft.NestedPreview is not { } preview) return;
        editor.TableParagraphId = paragraph => draft.Projected.TryGetValue(paragraph, out var current) ? current.Model.Id : null;
        editor.InlineTablePressed = (hit, e) => hit is { } nested && _editor is WordTextCanvas canvas &&
            canvas.LocateInlineCell(nested.Cell.TableId, nested.Cell.CellId) is { } source && InlineTablePressed(source, e);
        editor.SetInlineTableDocument(preview);
    }

    private static Thickness FitCellEditorPadding(Thickness padding, Rect bounds)
    {
        double horizontal = Math.Min(1, Math.Max(0, bounds.Width - 5) / Math.Max(1, padding.Left + padding.Right));
        double vertical = Math.Min(1, Math.Max(0, bounds.Height - 12) / Math.Max(1, padding.Top + padding.Bottom));
        return new(padding.Left * horizontal, padding.Top * vertical, padding.Right * horizontal, padding.Bottom * vertical);
    }

    private void InlineTableLayoutChanged(object? sender, EventArgs args)
    {
        if (_inlineCellDraft is not null) Dispatcher.BeginInvoke(UpdateInlineCellPosition);
    }

    private void UpdateInlineCellPosition()
    {
        if (_inlineCellDraft is { } draft && _editor is WordTextCanvas canvas &&
            canvas.LocateInlineCell(draft.Cell.TableId, draft.Cell.CellId) is { } placement)
            PositionInlineCell(placement.Bounds, draft);
    }

    private void PositionInlineCell(Rect bounds, InlineCellDraft draft)
    {
        if (_editor is not WordTextCanvas canvas || _inlineCellLayer is null || _inlineCellEditor is not { } editor) return;
        var position = canvas.TranslatePoint(bounds.TopLeft, _inlineCellLayer);
        Canvas.SetLeft(editor, position.X);
        Canvas.SetTop(editor, position.Y);
        double width = Math.Max(1, bounds.Width), height = Math.Max(1, bounds.Height);
        if (editor.Visibility != Visibility.Visible || editor.Width != width || editor.Height != height)
        {
            editor.Padding = FitCellEditorPadding(draft.Padding, bounds);
            editor.Width = width;
            editor.Height = height;
        }
        draft.LastBounds = bounds;
        editor.Visibility = Visibility.Visible;
    }

    private void InlineCellEditorResized(object sender, SizeChangedEventArgs args)
    {
        if (_inlineCellDraft is not { } draft || sender is not WordTextCanvas editor ||
            args.NewSize.Height <= args.PreviousSize.Height || editor.VerticalOffset <= 0 || draft.Flow.Blocks.Count == 0)
            return;
        var last = draft.Flow.Blocks[^1].ContentEnd.GetCharacterRect(LogicalDirection.Backward);
        double spare = args.NewSize.Height - editor.BorderThickness.Bottom - last.Bottom - editor.VerticalOffset;
        if (!last.IsEmpty && spare >= 0)
        {
            var padding = editor.Padding;
            if (padding.Bottom > spare) editor.Padding = new(padding.Left, padding.Top, padding.Right, spare);
            editor.ScrollToVerticalOffset(0);
        }
    }

    private void InlineCellEditorKey(object sender, KeyEventArgs e)
    {
        if (e.Handled || _inlineCellDraft is not { } draft) return;
        if (HandleTrackedParagraphKey(e, inCell: true)) return;
        if (e.Key == Key.Escape)
        {
            CloseInlineCellDraft();
            _editor?.Focus();
        }
        else if (e.IsControlDown && !e.IsAltDown && e.Key is Key.Z or Key.Y)
        {
            if (TryCommitInlineCell())
            {
                if (e.Key == Key.Y || e.IsShiftDown) draft.Session.Redo();
                else draft.Session.Undo();
                _editor?.Focus();
            }
        }
        else if (e.Key == Key.Enter && e.KeyboardModifiers == ModifierKeys.Control || e.Key == Key.Tab)
        {
            if (TryCommitInlineCell() && (e.Key != Key.Tab || !MoveInlineCell(draft.Cell, e.IsShiftDown, edit: true)))
                _editor?.Focus();
        }
        else return;
        e.Handled = true;
    }

    private void InlineCellLostFocus(object sender, RoutedEventArgs args)
    {
        if (_inlineCellEditor?.IsKeyboardFocusWithin == true || _inlineCellDraft is null) return;
        var selected = Session?.Snapshot.Document is TextDocument document ? ReadNavigationSelection(document, includeCells: true) : null;
        if (!TryCommitInlineCell()) return;
        _inlineCommentSelection = null;
        if (selected is { } range && Session?.Snapshot is { Document: TextDocument updated } snapshot)
        {
            var paragraphs = TextComments.Paragraphs(updated).Where(paragraph => paragraph.Id == range.First.Id || paragraph.Id == range.Last.Id)
                .ToDictionary(paragraph => paragraph.Id);
            if (paragraphs.GetValueOrDefault(range.First.Id)?.Text == range.First.Text &&
                paragraphs.GetValueOrDefault(range.Last.Id)?.Text == range.Last.Text)
                _inlineCommentSelection = (snapshot, new(new(range.First.Id, range.Start), new(range.Last.Id, range.End)));
        }
    }

    private void InlineCellEdited(object sender, TextChangedEventArgs args)
    {
        if (_inlineCellDraft is not { } draft || _inlineCellEditor is { UpdatingInlineTableSpacing: true } or { UpdatingTabSpacing: true }) return;
        var previous = draft.Paragraphs;
        ReadInlineCellDraft(draft);
        if (!previous.SequenceEqual(draft.Paragraphs)) RequestInlineCellReflow(draft);
    }

    private void RequestInlineCellReflow(InlineCellDraft draft)
    {
        if (draft.ReflowQueued) return;
        draft.ReflowQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            draft.ReflowQueued = false;
            if (!ReferenceEquals(_inlineCellDraft, draft) || _editor is not WordTextCanvas canvas ||
                draft.Session.Snapshot.Document is not TextDocument document ||
                ResolveInlineCell(document, draft.Cell) is not { } target ||
                !target.Slot.Cell.Paragraphs.SequenceEqual(draft.Original.Paragraphs))
                return;
            var table = WordTableStructure.ReplaceCellParagraphs(target.Table, target.Slot, draft.Paragraphs);
            canvas.SetInlineTableDocument(document with { Tables = WordTableStructure.ReplaceTable(document, target.Table, table) });
        });
    }

    private static void ReadInlineCellDraft(InlineCellDraft draft)
    {
        var current = ImmutableArray.CreateBuilder<TextParagraph>();
        var projected = new Dictionary<Paragraph, InlineCellParagraph>();
        foreach (var paragraph in draft.Flow.Blocks.OfType<Paragraph>())
        {
            ImmutableArray<TextRun> runs = [.. ReadInlines(paragraph.Inlines)];
            if (runs.IsEmpty) runs = [new TextRun("")];
            TextParagraph next;
            if (draft.Projected.TryGetValue(paragraph, out var previous))
            {
                next = previous.Display.SequenceEqual(runs) ? previous.Model :
                    TextNavigation.Preserve([previous.Model], [previous.Model with { Runs = runs }],
                        useSuppliedPictures: true, useSuppliedFields: false, useSuppliedNavigation: false)[0];
            }
            else
                next = new TextParagraph(Guid.NewGuid(), runs, Alignment: FromAlignment(paragraph.TextAlignment));
            projected.Add(paragraph, new(next, runs, previous?.Layout));
            current.Add(next);
        }
        draft.Projected = projected;
        draft.Paragraphs = current.Count == 0 ? [draft.Original.Paragraphs[0] with { Runs = [new TextRun("")] }] : current.ToImmutable();
    }

    private bool TryCommitInlineCell()
    {
        if (_inlineCellDraft is not { } draft || _committingInlineCell) return true;
        ReadInlineCellDraft(draft);
        if (draft.Original.Paragraphs.SequenceEqual(draft.Paragraphs))
        {
            CloseInlineCellDraft();
            return true;
        }
        var snapshot = draft.Session.Snapshot;
        if (snapshot.Document is not TextDocument document || ResolveInlineCell(document, draft.Cell) is not { } target ||
            !target.Slot.Cell.Paragraphs.SequenceEqual(draft.Original.Paragraphs))
            return RejectInlineCellCommit("该单元格已被其他编辑修改。当前输入仍保留在编辑框中。");
        _committingInlineCell = true;
        try
        {
            var table = WordTableStructure.ReplaceCellParagraphs(target.Table, target.Slot, draft.Paragraphs);
            var tables = WordTableStructure.ReplaceTable(document, target.Table, table);
            var edit = new ReplaceParagraphs(document.Paragraphs, tables, RevisionAuthor: CurrentRevisionAuthor, RevisionTime: DateTimeOffset.UtcNow);
            var result = draft.Session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
            CloseInlineCellDraft();
            if (!result.Changed) SetStatus(draft.PreviousStatus);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return RejectInlineCellCommit(error.Message);
        }
        finally { _committingInlineCell = false; }
    }

    private bool RejectInlineCellCommit(string message)
    {
        SetStatus(message);
        Report?.Invoke(message);
        return false;
    }

    private void CloseInlineCellDraft()
    {
        if (_inlineCellDraft is not { } draft) return;
        _inlineCellDraft = null;
        if (_inlineCellEditor is { } editor)
        {
            editor.Visibility = Visibility.Collapsed;
            editor.SetCurrentValue(Control.BackgroundProperty, _inlineCellBackground);
            editor.SetCurrentValue(RichTextBox.CaretBrushProperty, _inlineCellCaret);
            editor.SetPictureAssets(null);
            editor.SetInlineTableDocument(null);
            editor.TableParagraphId = null;
            editor.InlineTablePressed = null;
            editor.SetEquationPresence(false);
            editor.SetControlPresence(false);
            editor.ClearParagraphTabs();
            editor.Document = new FlowDocument();
        }
        if (_editor is WordTextCanvas canvas && Session?.Snapshot.Document is TextDocument document)
            canvas.SetInlineTableDocument(document);
        if (!_committingInlineCell) SetStatus(draft.PreviousStatus);
    }

    private bool MoveInlineCell(WordInlineTableCell cell, bool backward, bool edit)
    {
        if (_editor is not WordTextCanvas canvas || ResolveInlineCell(Session?.Snapshot.Document, cell) is not { } target ||
            WordTableStructure.AdjacentCell(target.Table, target.Slot, backward) is not { } next ||
            canvas.LocateInlineCell(cell.TableId, next.Cell.Id) is not { } placement)
            return false;
        SelectBodyCell(placement.Cell);
        if (_tools.TablesVisible) _tables?.SelectInlineCell(placement.Cell, focus: false);
        if (!placement.Bounds.IntersectsWith(canvas.VisibleViewport())) canvas.BringIntoView(placement.Bounds);
        if (edit) BeginInlineCellEdit(placement);
        return true;
    }

    private static (TextTable Table, TextTableSlot Slot)? ResolveInlineCell(OfficeDocument? document, WordInlineTableCell cell) =>
        document is TextDocument text && text.Tables.FirstOrDefault(table => table.Id == cell.TableId) is { } table &&
        WordTableStructure.LocateCell(table, cell.CellId, cell.Address) is { } slot ? (table, slot) : null;

    private sealed record InlineCellParagraph(TextParagraph Model, ImmutableArray<TextRun> Display, TextParagraphLayout? Layout);

    private sealed class InlineCellDraft(DocumentSession session, WordInlineTableCell cell, TextTableCell original, FlowDocument flow,
        IReadOnlyDictionary<Guid, RasterAsset> assets, string previousStatus)
    {
        internal DocumentSession Session { get; } = session;
        internal WordInlineTableCell Cell { get; } = cell;
        internal TextTableCell Original { get; } = original;
        internal FlowDocument Flow { get; } = flow;
        internal IReadOnlyDictionary<Guid, RasterAsset> Assets { get; } = assets;
        internal string PreviousStatus { get; } = previousStatus;
        internal TextDocument? NestedPreview { get; set; }
        internal Brush? Shading { get; set; }
        internal Brush? Caret { get; set; }
        internal Dictionary<Paragraph, InlineCellParagraph> Projected { get; set; } = [];
        internal ImmutableArray<TextParagraph> Paragraphs { get; set; } = original.Paragraphs;
        internal Thickness Padding { get; set; }
        internal Rect LastBounds { get; set; }
        internal bool ReflowQueued { get; set; }
    }
}
