using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor : IWorksPresenceSurface
{
    public RemotePresenceLocation? CapturePresenceLocation()
    {
        if (_grid is not { } grid || ActiveSheet is not { IsVisible: true } sheet) return null;
        var range = grid.Selection;
        return new RemoteCellPresence(sheet.Id, range.Top, range.Left, range.Bottom, range.Right, grid.Anchor.Row, grid.Anchor.Column);
    }

    public void ShowPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers)
    {
        foreach (var pane in _panes) pane.Grid.SetPresencePeers(peers);
    }

    public string? DescribePresenceLocation(RemotePresenceLocation location)
    {
        if (location is not RemoteCellPresence cells || !cells.HasValidBounds() || PresenceSheet(cells.SheetId) is not { } sheet) return null;
        var first = new CellAddress(cells.Top, cells.Left);
        var last = new CellAddress(cells.Bottom, cells.Right);
        return first == last ? $"{sheet.Name} · {first}" : $"{sheet.Name} · {first}:{last}";
    }

    public bool LocatePresence(RemotePresenceLocation location)
    {
        if (location is not RemoteCellPresence cells || !cells.HasValidBounds() || PresenceSheet(cells.SheetId) is null)
            return false;
        if (ActiveSheet?.Id != cells.SheetId)
        {
            if (!TryCommitPendingInput()) return false;
            SelectSheet(cells.SheetId, fromSearch: true);
        }
        if (ActiveSheet?.Id != cells.SheetId || _grid is not { } grid) return false;
        grid.ScrollPresenceIntoView(new(cells.CaretRow, cells.CaretColumn));
        return true;
    }

    /// <summary>Select the cell of a resolved search result in a visible worksheet.</summary>
    public bool SelectSearchResult(RemoteCellPresence result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.HasValidBounds() || PresenceSheet(result.SheetId) is null || !TryCommitPendingInput()) return false;
        if (ActiveSheet?.Id != result.SheetId) SelectSheet(result.SheetId, fromSearch: true);
        if (ActiveSheet?.Id != result.SheetId || _grid is not { } grid) return false;
        var address = new CellAddress(result.CaretRow, result.CaretColumn);
        grid.Select(address, address, scroll: true);
        grid.Focus();
        return true;
    }

    /// <summary>Select the cell and reveal the matching message without displacing a draft on another cell.</summary>
    public bool SelectCommentSearchResult(RemoteSearchNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        if (Session?.Snapshot is not { Document: WorkbookDocument book } snapshot ||
            navigation.ResolveComment(book) is not { } hit || navigation.ToEditorLocation() is not RemoteCellPresence cell ||
            PresenceSheet(cell.SheetId) is null || _grid is null) return false;
        var address = new CellAddress(cell.CaretRow, cell.CaretColumn);
        if (!_tools.Comments.CanReveal(cell.SheetId, address) || !TryCommitPendingInput() ||
            !ReferenceEquals(Session?.Snapshot, snapshot)) return false;
        if (ActiveSheet?.Id != cell.SheetId) SelectSheet(cell.SheetId, fromSearch: true);
        return ActiveSheet?.Id == cell.SheetId && _tools.Comments.Reveal(address,
            new(hit.ThreadId, hit.MessageId, hit.Author), snapshot.Revision);
    }

    public override bool LocateCompatibilityTarget(CompatibilityTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (PresenceSheet(target.ContainerId) is not { } sheet) return false;
        var cell = new CellAddress(0, 0);
        if (target.ObjectId is { } id)
        {
            var drawing = sheet.DrawingPassthrough.FirstOrDefault(item => item.Id == id);
            if ((drawing?.Anchor ?? sheet.EmbeddedObjects.FirstOrDefault(item => item.Id == id)?.Anchor) is not { } anchor) return false;
            cell = anchor.From.Cell;
        }
        return SelectSearchResult(new(sheet.Id, cell.Row, cell.Column, cell.Row, cell.Column, cell.Row, cell.Column));
    }

    private Worksheet? PresenceSheet(Guid id) =>
        _workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == id && sheet.IsVisible && !sheet.IsChartSheet);
}
