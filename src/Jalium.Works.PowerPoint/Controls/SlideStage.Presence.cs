using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.PowerPoint;

public partial class SlideStage
{
    internal void SetPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers) => _artwork?.SetPresencePeers(peers);
}

public sealed partial class SlideArtwork
{
    private IReadOnlyList<RemotePresenceParticipant> _presencePeers = Array.Empty<RemotePresenceParticipant>();

    internal void SetPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers)
    {
        if (_presencePeers.Count == 0 && peers.Count == 0) return;
        _presencePeers = peers;
        InvalidateVisual();
    }

    private void DrawPresence(DrawingContext context, Slide slide, Rect area, double scale)
    {
        foreach (var peer in _presencePeers)
        {
            if (peer.Location is not RemoteSlidePresence location || location.SlideId != slide.Id) continue;
            Rect first = Rect.Empty;
            foreach (var item in slide.Objects)
            {
                if (!location.ObjectIds.Contains(item.Id)) continue;
                var box = item.Bounds;
                var rect = new Rect(area.X + box.X * scale, area.Y + box.Y * scale, box.Width * scale, box.Height * scale);
                if (!rect.IntersectsWith(area)) continue;
                if (item.Rotation != 0) context.PushTransform(new RotateTransform(item.Rotation, rect.X + rect.Width / 2, rect.Y + rect.Height / 2));
                DocumentDrawing.DrawRectangle(context, PresenceVisual.Fill(peer.Color), new Pen(PresenceVisual.Ink(peer.Color), 1.8), rect);
                if (item.Rotation != 0) context.Pop();
                if (first.IsEmpty) first = rect;
            }
            if (location.ObjectIds.IsDefaultOrEmpty) first = new Rect(area.Left + 6, area.Top + 19, 3, 4);
            if (!first.IsEmpty) PresenceVisual.Tag(context, peer, first, area);
        }
    }
}
