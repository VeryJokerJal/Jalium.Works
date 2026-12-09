using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class SlideActionTools : Bindable
    {
        private ImmutableArray<Slide> _slides = [];
        private ImmutableArray<PresentationCustomShow> _shows = [];
        private string[] _showNames = [];
        private int _showIndex = -1;
        private bool _returns;
        private string[] _destinationNames = [];
        private bool _visible, _loading;
        private int _kind, _destination = -1;
        private string _address = "", _tip = "";

        public string[] KindNames { get; } = ["无动作", "指定幻灯片", "外部地址", "下一张", "上一张", "第一张", "最后一张", "上次查看的幻灯片", "结束放映", "自定义放映"];
        public string[] DestinationNames => _destinationNames;
        public string[] ShowNames => _showNames;
        public Visibility ShowVisibility => UiState.Visible(KindIndex == (int)SlideActionKind.CustomShow + 1);
        public int ShowIndex
        {
            get => _showIndex;
            set { if (value >= -1 && value < _shows.Length && Set(ref _showIndex, value) && !_loading) Dirty = true; }
        }
        public bool ReturnToCaller
        {
            get => _returns;
            set { if (Set(ref _returns, value) && !_loading) Dirty = true; }
        }
        public Visibility Visibility => UiState.Visible(_visible);
        public Visibility SlideVisibility => UiState.Visible(KindIndex == 1);
        public Visibility AddressVisibility => UiState.Visible(KindIndex == 2);
        public Visibility TipVisibility => UiState.Visible(KindIndex != 0);
        internal bool Dirty { get; set; }

        public int KindIndex
        {
            get => _kind;
            set
            {
                if (value < 0 || value >= KindNames.Length || !Set(ref _kind, value)) return;
                if (!_loading) Dirty = true;
                Notify(nameof(SlideVisibility)); Notify(nameof(ShowVisibility)); Notify(nameof(AddressVisibility)); Notify(nameof(TipVisibility));
            }
        }
        public int DestinationIndex
        {
            get => _destination;
            set { if (value >= -1 && value < _slides.Length && Set(ref _destination, value) && !_loading) Dirty = true; }
        }
        public string Address
        {
            get => _address;
            set { if (Set(ref _address, value) && !_loading) Dirty = true; }
        }
        public string ScreenTip
        {
            get => _tip;
            set { if (Set(ref _tip, value) && !_loading) Dirty = true; }
        }

        internal void Load(PresentationDocument? deck, SlideObject? item)
        {
            _loading = true;
            try
            {
                var slides = deck?.Slides ?? [];
                if (_slides != slides)
                {
                    _slides = slides;
                    _destinationNames = slides.Select((slide, index) => $"{index + 1} · {Caption(slide.Label)}" + (slide.Hidden ? "（隐藏）" : "")).ToArray();
                    Notify(nameof(DestinationNames));
                }
                var shows = deck?.CustomShows ?? [];
                if (_shows != shows)
                {
                    _shows = shows;
                    _showNames = shows.Select(show => show.Name).ToArray();
                    Notify(nameof(ShowNames));
                }
                var action = item?.ClickAction;
                if (Set(ref _visible, item is not null && action?.Zoom is null && !item.IsZoomSummary)) Notify(nameof(Visibility));
                KindIndex = action is null || action.Zoom is not null ? 0 : (int)action.Kind + 1;
                Address = action?.Address ?? "";
                ScreenTip = action?.ScreenTip ?? "";
                int destination = -1;
                if (action?.TargetSlideId is { } id)
                    for (int i = 0; i < slides.Length; i++)
                        if (slides[i].Id == id) { destination = i; break; }
                DestinationIndex = destination;
                ShowIndex = action?.TargetCustomShowId is { } showId
                    ? DocumentValidation.FindIndex(_shows, show => show.Id == showId) : -1;
                ReturnToCaller = action?.ReturnToCaller == true;
                Dirty = false;
            }
            finally { _loading = false; }

            static string Caption(string label) => label.Length > 36 ? label[..36] + "…" : label;
        }

        internal bool TryBuild(out SlideAction? action)
        {
            action = null;
            if (KindIndex == 0) return true;
            string? tip = ScreenTip.Length == 0 ? null : ScreenTip;
            if (tip is { } text && (text.Length > 255 || text.Any(char.IsControl))) return false;
            var kind = (SlideActionKind)(KindIndex - 1);
            if (kind == SlideActionKind.Slide)
            {
                if ((uint)DestinationIndex >= (uint)_slides.Length) return false;
                action = new(kind, _slides[DestinationIndex].Id, ScreenTip: tip);
            }
            else if (kind == SlideActionKind.External)
            {
                string address = Address.Trim();
                if (address.Length is 0 or > 4096 || address.Any(char.IsControl)) return false;
                action = new(kind, Address: address, ScreenTip: tip);
            }
            else if (kind == SlideActionKind.CustomShow)
            {
                if ((uint)ShowIndex >= (uint)_shows.Length) return false;
                action = new(kind, ScreenTip: tip) { TargetCustomShowId = _shows[ShowIndex].Id, ReturnToCaller = ReturnToCaller };
            }
            else action = new(kind, ScreenTip: tip);
            return true;
        }
    }
}
