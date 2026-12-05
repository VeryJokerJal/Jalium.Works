using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTextCanvas
{
    private readonly List<(Run Run, int Index, int Offset, TextContentControl Model)> _controlPositions = [];
    private bool _hasControls;

    internal void SetControlPresence(bool present)
    {
        if (_hasControls == present) return;
        _hasControls = present;
        InvalidatePictures();
    }

    internal double ControlSlotSize(TextContentControl control, double available)
    {
        var sample = new FormattedText(TextContentControl.Anchor.ToString(), ObjectFontFamily, 32) { FontStretch = 9 };
        double advance = TextMeasurement.MeasureText(sample) && sample.Width > 8 ? sample.Width / 32 : ObjectFont.AdvancePerEm;
        var text = new FormattedText(ControlCaption(control), "Segoe UI", 14);
        if (!TextMeasurement.MeasureText(text)) return 16;
        return Math.Clamp(Math.Min(available, text.Width + 12) / advance, 15, 44);
    }

    private void DrawControlMarkers(DrawingContext drawing, Rect viewport)
    {
        if (_controlPositions.Count == 0 || viewport.IsEmpty) return;
        int from = LineOffset(viewport.Top, last: false) ?? 0, to = LineOffset(viewport.Bottom, last: true) ?? int.MaxValue;
        if (from > to) (from, to) = (to, from);
        var muted = TryFindResource("Works.Muted") as Brush ?? UiState.Brush("#546B60");
        var accent = TryFindResource("Works.Accent") as Brush ?? UiState.Brush("#226349");
        var surface = TryFindResource("Works.Selection") as Brush ?? UiState.Brush("#E1EEE6");
        drawing.PushClip(new RectangleGeometry(viewport));
        try
        {
            foreach (var entry in _controlPositions)
            {
                if (entry.Offset < from) continue;
                if (entry.Offset > to) break;
                var pointer = entry.Index == 0 ? entry.Run.ContentStart : entry.Run.ContentStart.GetPositionAtOffset(entry.Index);
                if (pointer is null) continue;
                var slot = pointer.GetCharacterRect(LogicalDirection.Forward);
                if (!slot.IntersectsWith(viewport) || slot.Width < 4 || slot.Height < 10) continue;
                var label = new FormattedText(ControlCaption(entry.Model), "Segoe UI", 14)
                {
                    Foreground = entry.Model.HasValue ? accent : muted,
                    MaxTextWidth = Math.Max(1, slot.Width - 10),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                TextMeasurement.MeasureText(label);
                double top = slot.Top + Math.Max(0, (slot.Height - 21) / 2);
                var tag = new Rect(slot.Left + 1, top, slot.Width - 2, Math.Min(21, slot.Height));
                drawing.DrawRoundedRectangle(surface, null, tag, 4, 4);
                drawing.PushClip(new RectangleGeometry(tag));
                try { drawing.DrawText(label, new Point(tag.Left + 4, tag.Top + 1)); }
                finally { drawing.Pop(); }
            }
        }
        finally { drawing.Pop(); }
    }

    private static string ControlCaption(TextContentControl control)
    {
        string value = control.DisplayText().ReplaceLineEndings(" ");
        if (value.Length > 56)
        {
            int end = char.IsHighSurrogate(value[54]) ? 54 : 55;
            value = value[..end] + "…";
        }
        return value.Length == 0 ? "填写内容" : value;
    }
}
