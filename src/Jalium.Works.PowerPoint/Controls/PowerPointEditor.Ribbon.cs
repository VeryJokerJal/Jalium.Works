using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private void ResizeWorkspace()
    {
        _tools.ArrangeRibbon(ActualWidth);
        _tools.Video.Resize(ActualWidth);
    }

    private bool HandleWorkspaceKey(KeyEventArgs e)
    {
        if (_tools.Video.IsOpen)
        {
            if (e.KeyboardModifiers == ModifierKeys.None && e.Key == Key.Escape)
            {
                if (e.OriginalSource is ComboBox { IsDropDownOpen: true }) return false;
                _tools.Video.Back.Execute(null);
                return true;
            }
            return false;
        }
        if (DiagramKey(e) || EffectKey(e)) return true;
        if (e.Key == Key.E && e.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift) && Session is not null)
        {
            _tools.Video.Open.Execute(null);
            return true;
        }
        return false;
    }

    private sealed partial class PresentationTools
    {
        private const double CompactThreshold = 960;
        private const double StackedThreshold = 640;
        private double _surfaceWidth = 1280;
        private string _group = "Home", _side = "";
        private object? _lastInspector;

        public WorksCommand SelectGroup { get; }
        public WorksCommand SelectSide { get; }
        public VideoTools Video { get; }
        public bool Home => _group == "Home";
        public bool Insert => _group == "Insert";
        public bool Design => _group == "Design";
        public bool Show => _group == "Show";
        public bool Check => _group == "Check";
        public Visibility HomeVisibility => UiState.Visible(Home);
        public Visibility InsertVisibility => UiState.Visible(Insert);
        public Visibility DesignVisibility => UiState.Visible(Design);
        public Visibility ShowVisibility => UiState.Visible(Show);
        public Visibility CheckVisibility => UiState.Visible(Check);
        public Visibility ToolRow => UiState.Visible(_surfaceWidth >= StackedThreshold);
        public Visibility StackedRow => UiState.Visible(_surfaceWidth < StackedThreshold);
        public Visibility CompactVisibility => UiState.Visible(Compact);
        public Visibility PagesVisibility => UiState.Visible(!Compact || _side == "Pages");
        public Visibility DetailsVisibility => UiState.Visible(!Compact || _side == "Details");
        public bool PagesActive => Compact && _side == "Pages";
        public bool DetailsActive => Compact && _side == "Details";
        private bool Compact => _surfaceWidth < CompactThreshold;

        internal void ArrangeRibbon(double width)
        {
            if (width <= 0 || _surfaceWidth == width) return;
            bool compact = Compact;
            _surfaceWidth = width;
            if (compact != Compact)
                _side = !Compact ? "" : Search.Visibility == Visibility.Visible ? "Pages" :
                    _lastInspector is not null ? "Details" : "";
            Notify(nameof(ToolRow));
            Notify(nameof(StackedRow));
            Notify(nameof(CompactVisibility));
            NotifySides();
            Notify(nameof(InspectorWidth));
        }

        private void ChooseGroup(object? value)
        {
            if (value is not string name || name is not ("Home" or "Insert" or "Design" or "Show" or "Check") || _group == name) return;
            string old = _group;
            _group = name;
            Notify(old);
            Notify(old + "Visibility");
            Notify(name);
            Notify(name + "Visibility");
        }

        private void ChooseSide(object? value)
        {
            if (value is not ("Pages" or "Details") || !_owner.TryCommitPendingInput()) return;
            SetSide(value.Equals(_side) ? "" : (string)value);
            if (_side == "") _owner._stage?.Focus();
        }

        internal void SetSide(string name)
        {
            if (!Compact || _side == name) return;
            _side = name;
            NotifySides();
        }

        private void NotifySides()
        {
            Notify(nameof(PagesVisibility));
            Notify(nameof(DetailsVisibility));
            Notify(nameof(PagesActive));
            Notify(nameof(DetailsActive));
        }

        private void UpdateInspectorSide()
        {
            object? active = CustomShows.IsOpen ? CustomShows : ZoomNavigation.IsOpen ? ZoomNavigation :
                Equations.IsOpen ? Equations : Layout.IsOpen ? Layout : Transitions.IsOpen ? Transitions :
                Comments.IsOpen ? Comments : Review.IsOpen ? Review : Animations.IsOpen ? Animations :
                Diagrams.IsOpen ? Diagrams : Charts.IsOpen ? Charts : Media.IsOpen ? Media : ReadingOrder.IsOpen ? ReadingOrder :
                RichText.IsOpen ? RichText : null;
            if (ReferenceEquals(_lastInspector, active)) return;
            _lastInspector = active;
            if (active is not null) SetSide("Details");
            else if (DetailsActive) SetSide("");
        }

        internal void ResetRibbon()
        {
            _lastInspector = null;
            ChooseGroup("Home");
            SetSide("");
        }
    }
}
