using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

internal sealed record WordPresenceRange(RemotePresenceParticipant Participant, TextPointer Start, TextPointer End, TextPointer Caret);

public sealed partial class WordTextCanvas
{
    private WordPresenceRange[] _presence = [];

    internal void SetPresence(WordPresenceRange[] ranges)
    {
        if (_presence.Length == 0 && ranges.Length == 0) return;
        _presence = ranges;
        InvalidateVisual();
    }

    private void DrawPresence(DrawingContext context)
    {
        if (_presence.Length == 0 || VisibleViewport() is not { IsEmpty: false } viewport) return;
        var firstVisible = GetPositionFromPoint(new Point(0, viewport.Top), snapToText: true);
        context.PushClip(new RectangleGeometry(viewport));
        foreach (var range in _presence)
        {
            if (!range.Start.IsInSameDocument(Document.ContentStart)) continue;
            var peer = range.Participant;
            TextPointer? from = firstVisible is not null && firstVisible.CompareTo(range.Start) > 0
                ? firstVisible.GetLineStartPosition(0) ?? firstVisible : range.Start;
            if (from.CompareTo(range.Start) < 0) from = range.Start;
            for (int line = 0; line < 160 && from is not null && from.CompareTo(range.End) < 0; line++)
            {
                var next = from.GetLineStartPosition(1);
                if (next is not null && next.CompareTo(from) <= 0) next = null;
                var to = next is not null && next.CompareTo(range.End) < 0 ? next : range.End;
                var left = from.GetCharacterRect(LogicalDirection.Forward);
                var right = to.GetCharacterRect(LogicalDirection.Backward);
                if (!left.IsEmpty && left.Top >= viewport.Bottom) break;
                if (!left.IsEmpty && !right.IsEmpty && Math.Abs(left.Top - right.Top) < Math.Max(left.Height, right.Height) / 2)
                {
                    double x = Math.Min(left.Left, right.Left), width = Math.Abs(left.Left - right.Left);
                    if (width > .25) context.DrawRectangle(PresenceVisual.Fill(peer.Color), null, new Rect(x, left.Top, width, left.Height));
                }
                if (to.CompareTo(range.End) >= 0) break;
                from = next;
            }

            var caret = range.Caret.GetCharacterRect(range.Caret.CompareTo(range.End) == 0 && range.Start.CompareTo(range.End) != 0
                ? LogicalDirection.Backward : LogicalDirection.Forward);
            if (caret.IsEmpty || caret.Height <= 0) continue;
            var anchor = new Rect(caret.Left, caret.Top, 2, caret.Height);
            context.DrawRectangle(PresenceVisual.Ink(peer.Color), null, anchor);
            PresenceVisual.Tag(context, peer, anchor, viewport);
        }
        context.Pop();
    }
}
