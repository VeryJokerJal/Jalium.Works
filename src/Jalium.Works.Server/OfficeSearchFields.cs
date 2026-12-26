using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record OfficeSearchField(RemoteSearchField Field, RemoteSearchLocation Location, string Text);

// Apply display rules before indexing. Counts, snippets, location resolution and excerpts all use the same rows.
internal sealed class OfficeSearchFields(CancellationToken token)
{
    internal bool Incomplete { get; private set; }

    internal IEnumerable<OfficeSearchField> Project(OfficeDocument? document) => document switch
    {
        TextDocument text => Word(text),
        WorkbookDocument book => Workbook(book),
        PresentationDocument deck => Presentation(deck),
        _ => []
    };

    private IEnumerable<OfficeSearchField> Word(TextDocument text)
    {
        var styles = new TextStyleResolver(text.Styles);
        // Count hidden paragraphs in story order so even a multi-paragraph anchor costs one range check.
        Dictionary<Guid, (int Before, int After)>? positions = null;
        if (!text.CommentThreads.IsEmpty || !text.Notes.IsEmpty)
        {
            positions = [];
            int hidden = 0;
            foreach (var paragraph in TextNavigation.Story(text))
            {
                token.ThrowIfCancellationRequested();
                int before = hidden;
                if (styles.ContainsHiddenText(paragraph)) hidden++;
                positions.Add(paragraph.Id, (before, hidden));
            }
            foreach (var thread in text.CommentThreads)
            {
                token.ThrowIfCancellationRequested();
                var anchor = thread.Anchor;
                if (!anchor.CanLocate || !positions.TryGetValue(anchor.ParagraphId, out var start) ||
                    !positions.TryGetValue(anchor.EndPoint.ParagraphId, out var end) || start.Before != end.After) continue;
                foreach (var message in thread.Messages)
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.TextComment, message.Id, thread.Id), message.Body);
            }
        }

        foreach (var paragraph in text.Paragraphs)
            if (Visible(paragraph))
                yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.Paragraph, paragraph.Id), paragraph.Text);
        foreach (var table in text.Tables)
        foreach (var slot in new TextTableGrid(table).Owners())
        foreach (var paragraph in slot.Cell.Paragraphs)
            if (Visible(paragraph))
                yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.TableParagraph, paragraph.Id, table.Id), paragraph.Text);
        foreach (var note in text.Notes)
        {
            token.ThrowIfCancellationRequested();
            if (positions is not null && positions.TryGetValue(note.ParagraphId, out var anchor) && anchor.Before == anchor.After)
                yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.TextNote, note.Id, note.ParagraphId), note.Body);
        }

        bool Visible(TextParagraph paragraph)
        {
            token.ThrowIfCancellationRequested();
            return positions is null ? !styles.ContainsHiddenText(paragraph) :
                positions.TryGetValue(paragraph.Id, out var row) && row.Before == row.After;
        }
    }

    private IEnumerable<OfficeSearchField> Workbook(WorkbookDocument book)
    {
        foreach (var sheet in book.Sheets)
        {
            token.ThrowIfCancellationRequested();
            if (sheet.IsVisible)
                yield return new(RemoteSearchField.Metadata, new(RemoteSearchLocationKind.WorksheetName, sheet.Id), sheet.Name);
        }

        var calculation = new WorkbookCalculation(book, token);
        // Preserve the priority of notes and discussions over cells in large workbooks.
        foreach (var sheet in book.Sheets)
        {
            if (!sheet.IsVisible || sheet.IsChartSheet || sheet.Notes.IsEmpty) continue;
            foreach (var (address, note) in sheet.Notes.OrderBy(item => item.Key))
                if (Visible(sheet, address))
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.WorksheetNote, note.Id,
                        sheet.Id, address.Row, address.Column), note.Text);
        }
        foreach (var sheet in book.Sheets)
        {
            if (!sheet.IsVisible || sheet.IsChartSheet || sheet.CommentThreads.IsEmpty) continue;
            foreach (var (address, thread) in sheet.CommentThreads.OrderBy(item => item.Key))
            {
                if (!Visible(sheet, address)) continue;
                foreach (var message in thread.Replies.Prepend(thread.Root))
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.WorksheetComment, message.Id,
                        sheet.Id, address.Row, address.Column), message.Text);
            }
        }
        foreach (var sheet in book.Sheets)
        {
            if (!sheet.IsVisible || sheet.IsChartSheet) continue;
            foreach (var (address, cell) in sheet.Cells.OrderBy(item => item.Key))
            {
                if (!Visible(sheet, address) || cell.IsFormula && !WorksheetProtectionPolicy.CanShowFormula(sheet, address)) continue;
                yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.WorksheetCell, sheet.Id,
                    Row: address.Row, Column: address.Column), cell.Input);
            }
        }

        bool Visible(Worksheet sheet, CellAddress address)
        {
            token.ThrowIfCancellationRequested();
            var rows = calculation.GetRowVisibility(sheet.Id, token);
            if (!rows.IsComplete) { Incomplete = true; return false; }
            return rows.IsVisible(address.Row) && calculation.GetColumnVisibility(sheet.Id).IsVisible(address.Column);
        }
    }

    private IEnumerable<OfficeSearchField> Presentation(PresentationDocument deck)
    {
        if (!deck.CommentThreads.IsEmpty)
        {
            var visible = new HashSet<(Guid SlideId, Guid? ObjectId)>();
            foreach (var slide in deck.Slides)
            {
                token.ThrowIfCancellationRequested();
                if (slide.Hidden) continue;
                visible.Add((slide.Id, null));
                Collect(slide.Id, slide.Objects);
            }
            foreach (var thread in deck.CommentThreads)
            {
                token.ThrowIfCancellationRequested();
                if (!visible.Contains((thread.Anchor.SlideId, thread.Anchor.ObjectId))) continue;
                foreach (var message in thread.Messages)
                    yield return new(RemoteSearchField.Comment, new(RemoteSearchLocationKind.SlideComment, message.Id, thread.Id), message.Body);
            }

            void Collect(Guid slide, System.Collections.Immutable.ImmutableArray<SlideObject> items)
            {
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Hidden) continue;
                    visible.Add((slide, item.Id));
                    if (item.Group is { } group) Collect(slide, group.Children);
                }
            }
        }
        foreach (var slide in deck.Slides)
        {
            token.ThrowIfCancellationRequested();
            if (slide.Hidden) continue;
            foreach (var item in slide.Objects)
            {
                token.ThrowIfCancellationRequested();
                if (!item.Hidden)
                    yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.SlideObject, item.Id, slide.Id), item.Text);
            }
            yield return new(RemoteSearchField.Content, new(RemoteSearchLocationKind.SlideNotes, slide.Id), slide.Notes);
        }
    }
}
