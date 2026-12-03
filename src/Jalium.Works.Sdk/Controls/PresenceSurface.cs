using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.Works.Sdk.UI;

/// <summary>Hosts semantic collaborator locations without changing document content or local selection.</summary>
public interface IWorksPresenceSurface
{
    RemotePresenceLocation? CapturePresenceLocation();
    void ShowPresencePeers(IReadOnlyList<RemotePresenceParticipant> peers);
    string? DescribePresenceLocation(RemotePresenceLocation location);
    bool LocatePresence(RemotePresenceLocation location);
}

internal static class PresenceVisual
{
    private static readonly string[] Colors = ["#5944AD", "#19714F", "#1D62A5", "#9C396B", "#9B4C15", "#27717A"];
    private static readonly Brush[] Inks = [.. Colors.Select(UiState.Brush)];
    private static readonly Brush[] Fills = [.. Colors.Select(color => UiState.Brush("#29" + color[1..]))];
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    internal static Brush Ink(int color) => Inks[(uint)color < Inks.Length ? color : 0];
    internal static Brush Fill(int color) => Fills[(uint)color < Fills.Length ? color : 0];

    internal static void Tag(DrawingContext context, RemotePresenceParticipant peer, Rect anchor, Rect viewport)
    {
        if (!anchor.IntersectsWith(viewport)) return;
        var text = new FormattedText(peer.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelFace,
            10, Brushes.White, 1);
        double width = text.Width + 12, height = text.Height + 5;
        if (viewport.Width < width || viewport.Height < height) return;
        double left = Math.Clamp(anchor.Left, viewport.Left, viewport.Right - width);
        double top = Math.Clamp(anchor.Top - height, viewport.Top, viewport.Bottom - height);
        context.DrawRoundedRectangle(Ink(peer.Color), null, new Rect(left, top, width, height), 3, 3);
        context.DrawText(text, new Point(left + 6, top + 2));
    }
}
