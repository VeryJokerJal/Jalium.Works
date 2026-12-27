using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

public partial class CellGrid
{
    internal IReadOnlyList<RemotePresenceParticipant> PresencePeers { get; private set; } = Array.Empty<RemotePresenceParticipant>();

    internal void SetPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers)
    {
        if (PresencePeers.Count == 0 && peers.Count == 0) return;
        PresencePeers = peers;
        _surface?.InvalidateVisual();
    }

    internal void ScrollPresenceIntoView(CellAddress address) => EnsureVisible(address);
}

public sealed partial class CellSurface
{
    private void DrawPresence(DrawingContext context, CellGrid grid, Worksheet sheet, int rows, int columns, Rect area)
    {
        foreach (var peer in grid.PresencePeers)
        {
            if (peer.Location is not RemoteCellPresence cells || cells.SheetId != sheet.Id || !cells.HasValidBounds()) continue;
            var range = new CellRange(new(cells.Top, cells.Left), new(cells.Bottom, cells.Right));
            var bounds = grid.VisibleBounds(range, rows, columns);
            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) continue;
            var border = new Rect(bounds.Left + 1, bounds.Top + 1, Math.Max(0, bounds.Width - 2), Math.Max(0, bounds.Height - 2));
            var ink = PresenceVisual.Ink(peer.Color);
            DocumentDrawing.DrawRectangle(context, PresenceVisual.Fill(peer.Color), new Pen(ink, 1.4), border);
            var focus = grid.BoundsFor(new(cells.CaretRow, cells.CaretColumn));
            if (!focus.IsEmpty)
                DocumentDrawing.DrawRectangle(context, null, new Pen(ink, 2), focus);
            if (!grid.SelectionSet.Areas.Any(selection => selection.Intersects(range)))
                PresenceVisual.Tag(context, peer, bounds, area);
        }
    }
}
