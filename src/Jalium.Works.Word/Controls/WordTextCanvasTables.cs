using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal readonly record struct WordInlineCellPlacement(WordInlineTableCell Cell, Rect Bounds);

public sealed partial class WordTextCanvas
{
    private const double InlineTableGap = 9;
    private readonly LatestUiRequest _inlineTableRequest = new();
    private readonly WordTableDrawingCache _inlineTableDrawings = new();
    /// <summary>Reports continuous editing's inline table drawings, decoded pictures and glyph paths.</summary>
    public (RenderCacheStatistics Bands, RenderCacheStatistics Images, RenderCacheStatistics Glyphs) GetTableCacheStatistics() =>
        _inlineTableDrawings.Statistics;

    public void ConfigureTableCache(RenderCacheBudget bands, RenderCacheBudget images, RenderCacheBudget glyphs) =>
        _inlineTableDrawings.Configure(bands, images, glyphs);

    public void ClearTableCache() => _inlineTableDrawings.Clear();

    private readonly List<InlineTableSlot> _inlineTableSlots = [];
    private readonly Dictionary<int, double> _inlineTableTops = [];
    private Dictionary<Paragraph, ReservedMargin> _inlineTableMargins = [];
    private ImmutableArray<WordInlineTableLayout> _inlineTables = [];
    private TextDocument? _inlineTableDocument;
    private TextDocument? _requestedTableDocument;
    private double _requestedTableWidth;
    private (Guid Table, CellAddress Address)? _selectedInlineCell;

    internal Func<Paragraph, Guid?>? TableParagraphId { private get; set; }
    internal Func<WordInlineCellPlacement?, MouseButtonEventArgs, bool>? InlineTablePressed { private get; set; }
    internal Action<string>? InlineTableError { private get; set; }
    internal event EventHandler? InlineTableLayoutChanged;
    internal bool UpdatingInlineTableSpacing { get; private set; }

    internal void SetInlineTableDocument(TextDocument? document)
    {
        if (_inlineTableDocument?.Id != document?.Id || document is null || document.Tables.IsEmpty)
        {
            ReleaseInlineTables();
            _selectedInlineCell = null;
        }
        _inlineTableDocument = document;
        RequestInlineTableLayout();
        ReserveInlineTableSpace();
    }

    internal void SetInlineTableSelection((Guid Table, CellAddress Address)? cell)
    {
        if (_selectedInlineCell == cell) return;
        _selectedInlineCell = cell;
        InvalidateVisual();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!e.Handled && InlineTablePressed is { } pressed && pressed(InlineCellAt(e.GetPosition(this)), e))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    internal WordInlineCellPlacement? InlineCellAt(Point point)
    {
        if (_inlineTableSlots.Count == 0) return null;
        int index = FindInlineTable(point.Y);
        if (index >= _inlineTableSlots.Count || InlineTableTop(index) is not { } y || point.Y < y) return null;
        var table = _inlineTableSlots[index].Layout;
        double localY = (point.Y - y) / DipsPerPoint;
        return table.CellAt((point.X - InlineTableLeft) / DipsPerPoint, localY) is { } cell
            ? PlaceInlineCell(cell, y, table.Bands[table.FirstBand(localY)].Top) : null;
    }

    internal WordInlineCellPlacement? LocateInlineCell(Guid table, Guid cell)
    {
        for (int slot = 0; slot < _inlineTableSlots.Count; slot++)
        {
            var layout = _inlineTableSlots[slot].Layout;
            foreach (var band in layout.Bands)
                foreach (var owner in band.Cells)
                    if (owner.TableId == table && owner.CellId == cell && InlineTableTop(slot) is { } top)
                        return PlaceInlineCell(owner, top, band.Top);
        }
        return null;
    }

    private WordInlineCellPlacement PlaceInlineCell(WordInlineTableCell cell, double tableTop, float bandTop)
    {
        var bounds = cell.Bounds;
        return new(cell, new(InlineTableLeft + bounds.Left * DipsPerPoint, tableTop + (bandTop + bounds.Top) * DipsPerPoint,
            bounds.Width * DipsPerPoint, bounds.Height * DipsPerPoint));
    }

    private void RequestInlineTableLayout()
    {
        if (!IsLoaded || _inlineTableDocument is not { Tables.IsEmpty: false } document) return;
        var page = document.GetFirstPageGeometry();
        double available = page.Width - page.Left - page.Right;
        if (RenderSize.Width > 0)
            available = Math.Min(available, (RenderSize.Width - InlineTableLeft - BorderThickness.Right - Padding.Right) / DipsPerPoint);
        double width = Math.Max(1, Math.Floor(available * 4) / 4);
        if (_requestedTableDocument is { } previous && width == _requestedTableWidth && SameInlineTables(previous, document)) return;
        _requestedTableDocument = document;
        _requestedTableWidth = width;
        _ = LoadInlineTablesAsync(document, width);
    }

    private async Task LoadInlineTablesAsync(TextDocument document, double width)
    {
        using var request = _inlineTableRequest.Begin();
        if (request is null) return;
        try
        {
            var tables = await Task.Run(() => DocumentOutput.LayoutWordInlineTables(document, width, request.Token), request.Token)
                .ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _inlineTableDrawings.Clear(invalidated: true);
                _inlineTables = tables;
                ReserveInlineTableSpace();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or InvalidOperationException or ManagedWordFontUnavailableException)
        {
            string message = error is ManagedWordFontUnavailableException ? "当前字体无法绘制表格内容。" : error.Message;
            await UiState.PublishAsync(Dispatcher, request, () =>
                InlineTableError?.Invoke($"无法更新正文表格预览。{message}")).ConfigureAwait(false);
        }
    }

    private void ReleaseInlineTables()
    {
        _inlineTableRequest.Cancel();
        _requestedTableDocument = null;
        _inlineTables = [];
        _inlineTableDrawings.Clear();
        ReserveInlineTableSpace();
    }

    private static bool SameInlineTables(TextDocument previous, TextDocument current) =>
        previous.Tables == current.Tables && previous.Page == current.Page && previous.PageBinding == current.PageBinding &&
        previous.SectionBreaks == current.SectionBreaks &&
        previous.Columns == current.Columns && previous.Styles == current.Styles && previous.Assets == current.Assets &&
        previous.Lists == current.Lists && previous.ListStyles == current.ListStyles && previous.NumberingStyles == current.NumberingStyles &&
        previous.DefaultTabWidth == current.DefaultTabWidth && previous.Proofing?.DefaultLanguage == current.Proofing?.DefaultLanguage &&
        previous.IgnoreHangingIndentForNumberingTab == current.IgnoreHangingIndentForNumberingTab &&
        previous.Notes == current.Notes &&
        previous.NoteSettings == current.NoteSettings && previous.PunctuationCompression == current.PunctuationCompression &&
        (previous.Paragraphs == current.Paragraphs || previous.Lists.IsEmpty && previous.Notes.IsEmpty ||
            previous.Paragraphs.Select(paragraph => (paragraph.Id, paragraph.Numbering))
                .SequenceEqual(current.Paragraphs.Select(paragraph => (paragraph.Id, paragraph.Numbering))));

    private void ReserveInlineTableSpace()
    {
        if (_inlineTables.IsEmpty && _inlineTableMargins.Count == 0) return;
        _inlineTableSlots.Clear();
        _inlineTableTops.Clear();
        UpdatingInlineTableSpacing = true;
        try
        {
            var reservations = new Dictionary<Paragraph, ReservedMargin>();
            if (!_inlineTables.IsEmpty && _inlineTableDocument is { } document && TableParagraphId is { } identity)
            {
                var anchors = document.Tables.Where(table => table.ParentCellId is null)
                    .ToDictionary(table => table.Id, table => table.AfterParagraphId ?? Guid.Empty);
                var tables = _inlineTables.Where(table => anchors.ContainsKey(table.Id)).ToLookup(table => anchors[table.Id]);
                bool first = true;
                foreach (var paragraph in Document.Blocks.OfType<Paragraph>())
                {
                    if (identity(paragraph) is not { } id) continue;
                    var original = _inlineTableMargins.TryGetValue(paragraph, out var old) && paragraph.Margin == old.Expanded
                        ? old.Original : paragraph.Margin;
                    double before = first ? AddSlots(tables[Guid.Empty], paragraph, before: true, 0) : 0;
                    double after = AddSlots(tables[id], paragraph, before: false, original.Bottom);
                    first = false;
                    if (before == 0 && after == 0) continue;
                    var expanded = new Thickness(original.Left, original.Top + before, original.Right, original.Bottom + after);
                    reservations.Add(paragraph, new(original, expanded));
                    if (paragraph.Margin != expanded) paragraph.Margin = expanded;
                }
            }
            foreach (var (paragraph, margin) in _inlineTableMargins)
                if (!reservations.ContainsKey(paragraph) && paragraph.Margin == margin.Expanded) paragraph.Margin = margin.Original;
            _inlineTableMargins = reservations;
        }
        finally { UpdatingInlineTableSpacing = false; }
        InvalidateVisual();
        InlineTableLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private double AddSlots(IEnumerable<WordInlineTableLayout> tables, Paragraph paragraph, bool before, double spacing)
    {
        double height = 0;
        foreach (var table in tables)
        {
            _inlineTableSlots.Add(new(table, paragraph, before, spacing + height));
            height += table.Height * DipsPerPoint + InlineTableGap;
        }
        return height;
    }

    private double InlineTableLeft => BorderThickness.Left + Padding.Left;

    private double? InlineTableTop(int index)
    {
        if (_inlineTableTops.TryGetValue(index, out double y)) return y;
        var slot = _inlineTableSlots[index];
        var rect = slot.Before
            ? slot.Paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward)
            : slot.Paragraph.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
        if (rect.IsEmpty || rect.Height <= 0) return null;
        y = (slot.Before ? rect.Top - slot.Paragraph.Margin.Top : rect.Bottom) + slot.Offset;
        _inlineTableTops.Add(index, y);
        return y;
    }

    private int FindInlineTable(double y)
    {
        int first = 0, last = _inlineTableSlots.Count;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            if (InlineTableTop(middle) is { } top && top + _inlineTableSlots[middle].Layout.Height * DipsPerPoint <= y)
                first = middle + 1;
            else last = middle;
        }
        return first;
    }

    private void DrawInlineTables(DrawingContext context, Rect viewport)
    {
        if (_inlineTableSlots.Count == 0) return;
        context.PushClip(new RectangleGeometry(viewport));
        try
        {
            for (int index = FindInlineTable(viewport.Top); index < _inlineTableSlots.Count; index++)
            {
                if (InlineTableTop(index) is not { } tableTop) continue;
                if (tableTop >= viewport.Bottom) break;
                var table = _inlineTableSlots[index].Layout;
                int first = table.FirstBand(Math.Max(0, viewport.Top - tableTop) / DipsPerPoint);
                for (int row = first; row < table.Bands.Length; row++)
                {
                    var band = table.Bands[row];
                    double top = tableTop + band.Top * DipsPerPoint;
                    if (top >= viewport.Bottom) break;
                    context.PushTransform(new MatrixTransform(new Matrix(DipsPerPoint, 0, 0, DipsPerPoint, InlineTableLeft, top)));
                    try
                    {
                        context.DrawDrawing(_inlineTableDrawings.Get(band, table.Width));
                        if (_selectedInlineCell is { } selected)
                            foreach (var cell in band.Cells)
                                if (cell.TableId == selected.Table && cell.Address == selected.Address)
                                    DrawActiveCell(context, cell.Bounds);
                    }
                    finally { context.Pop(); }
                }
            }
        }
        finally { context.Pop(); }
    }

    private void DrawActiveCell(DrawingContext context, FixedPageRect bounds)
        => DocumentDrawing.DrawRectangle(context, null, new Pen(PictureAccent(), 1), new Rect(bounds.Left + .5, bounds.Top + .5,
            Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1)));

    private sealed record InlineTableSlot(WordInlineTableLayout Layout, Paragraph Paragraph, bool Before, double Offset);
    private readonly record struct ReservedMargin(Thickness Original, Thickness Expanded);
}
