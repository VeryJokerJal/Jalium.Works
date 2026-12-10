using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public partial class SlideStage
{
    private StagePeer? _stagePeer;

    protected override AutomationPeer OnCreateAutomationPeer() => _stagePeer ??= new StagePeer(this);

    private void UpdateAutomation(Slide? previousSlide, Guid? previousSelection, ImmutableHashSet<Guid> previousSet)
    {
        if (_stagePeer is null) return;
        if (!ReferenceEquals(previousSlide, _slide)) _stagePeer.SetSlide(_slide);
        foreach (Guid id in previousSet.Except(_selection))
            _stagePeer.ObjectEvent(id, AutomationEvents.SelectionItemPatternOnElementRemovedFromSelection);
        foreach (Guid id in _selection.Except(previousSet))
            _stagePeer.ObjectEvent(id, _selection.Count == 1 ? AutomationEvents.SelectionItemPatternOnElementSelected
                : AutomationEvents.SelectionItemPatternOnElementAddedToSelection);
        if (previousSelection != _selected && _selected is { } selected && IsKeyboardFocused)
            _stagePeer.ObjectEvent(selected, AutomationEvents.AutomationFocusChanged);
    }

    private bool NavigateReadingOrder(int delta)
    {
        if (_slide is not { } slide) return false;
        var order = SlideReadingOrder.Resolve(slide).Where(item => !item.Hidden && !item.IsDecorative).ToArray();
        if (order.Length == 0) return false;
        int current = Array.FindIndex(order, item => item.Id == _selected);
        int target = current < 0 ? delta < 0 ? order.Length - 1 : 0 : Math.Clamp(current + delta, 0, order.Length - 1);
        if (target != current) SelectionChanged?.Invoke(this, new SlidePick(order[target].Id));
        return true;
    }

    private Rect ObjectScreenBounds(SlideObject item)
    {
        if (_artwork is not { } artwork || Visibility != Visibility.Visible) return Rect.Empty;
        var frame = artwork.Frame();
        if (frame.Scale <= 0) return Rect.Empty;
        var bounds = SlideObjectLayout.Outline(DocumentOutput.FitSlideTextFrame(item));
        double inset = item.Connector is null ? 0 : 3;
        var clipped = Rect.Intersect(new Rect(frame.Bounds.X + bounds.X * frame.Scale - inset,
            frame.Bounds.Y + bounds.Y * frame.Scale - inset, bounds.Width * frame.Scale + inset * 2,
            bounds.Height * frame.Scale + inset * 2), new Rect(0, 0, artwork.ActualWidth, artwork.ActualHeight));
        if (clipped.IsEmpty || clipped.Width <= 0 || clipped.Height <= 0) return Rect.Empty;
        return new Rect(artwork.PointToScreen(new Point(clipped.Left, clipped.Top)),
            artwork.PointToScreen(new Point(clipped.Right, clipped.Bottom)));
    }

    private sealed class StagePeer : FrameworkElementAutomationPeer, ISelectionProvider
    {
        private readonly SlideStage _stage;
        private readonly Dictionary<Guid, ObjectPeer> _objects = [];
        private Guid[] _order = [];

        internal StagePeer(SlideStage stage) : base(stage)
        {
            _stage = stage;
            SetSlide(stage._slide);
        }

        internal void SetSlide(Slide? slide)
        {
            var next = slide is null ? [] : SlideReadingOrder.Resolve(slide).Where(item => !item.Hidden && !item.IsDecorative).ToArray();
            var active = next.Select(item => item.Id).ToHashSet();
            foreach (Guid absent in _objects.Keys.Where(id => !active.Contains(id)).ToArray()) _objects.Remove(absent);
            _order = next.Select(item => item.Id).ToArray();
            for (int index = 0; index < next.Length; index++)
            {
                var item = next[index];
                if (!_objects.TryGetValue(item.Id, out var peer)) _objects[item.Id] = peer = new ObjectPeer(this, _stage, item.Id);
                peer.Update(item, index + 1);
            }
            ResetChildrenCache();
        }

        internal void ObjectEvent(Guid id, AutomationEvents change)
        { if (_objects.TryGetValue(id, out var child)) child.RaiseAutomationEvent(change); }

        internal bool Current(ObjectPeer child) => ReferenceEquals(_objects.GetValueOrDefault(child.Id), child);
        internal int ObjectCount => _order.Length;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetHelpTextCore() => _stage.ActiveGuide() is null ? "按 Alt 加左右方向键，按阅读顺序选择对象。"
            : "按方向键微调参考线，按 Delete 移除，按 Esc 结束选择。";
        protected override string GetItemStatusCore() => _stage.ActiveGuide() is { } guide ? GuideLabel(guide) : base.GetItemStatusCore();
        protected override List<AutomationPeer> GetChildrenCore() => _order.Select(id => (AutomationPeer)_objects[id]).ToList();
        protected override object? GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Selection ? this : base.GetPatternCore(patternInterface);
        public bool CanSelectMultiple => true;
        public bool IsSelectionRequired => false;
        internal IRawElementProviderSimple Provider() => ProviderFromPeer(this);
        public IRawElementProviderSimple[] GetSelection() => _order.Where(_stage._selection.Contains)
            .Select(id => ProviderFromPeer(_objects[id])).ToArray();
    }

    private sealed class ObjectPeer(StagePeer parent, SlideStage owner, Guid id) : AutomationPeer, ISelectionItemProvider
    {
        private SlideObject? _item;
        private int _position;
        internal Guid Id { get; } = id;

        internal void Update(SlideObject item, int position)
        {
            _item = item;
            _position = position;
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.SelectionItem ? this : null;
        protected override AutomationControlType GetAutomationControlTypeCore() => _item?.Kind switch
        {
            SlideObjectKind.Image or SlideObjectKind.Media => AutomationControlType.Image,
            SlideObjectKind.Table => AutomationControlType.Table,
            SlideObjectKind.Text => AutomationControlType.Text,
            SlideObjectKind.Group => AutomationControlType.Group,
            _ => AutomationControlType.Custom
        };
        protected override string GetClassNameCore() => nameof(SlideObject);
        protected override string GetNameCore() => _item is { } item ? SlideReadingOrder.GetName(item) : "";
        protected override string GetAutomationIdCore() => Id.ToString("N");
        protected override string GetHelpTextCore() => "";
        protected override string GetAcceleratorKeyCore() => "";
        protected override string GetAccessKeyCore() => "";
        protected override string GetItemStatusCore() => IsSelected ? "已选中" : "";
        protected override string GetItemTypeCore() => _item switch
        {
            { Connector: not null } => "连接线",
            { Kind: SlideObjectKind.Chart } => "图表",
            { Kind: SlideObjectKind.Media } media => media.Media?.Kind == SlideMediaKind.Audio ? "音频" : "视频",
            _ => ""
        };
        protected override string GetLocalizedControlTypeCore() => GetItemTypeCore() is { Length: > 0 } kind
            ? kind : GetAutomationControlTypeCore().ToString();
        protected override Rect GetBoundingRectangleCore() => parent.Current(this) && _item is { } item ? owner.ObjectScreenBounds(item) : Rect.Empty;
        protected override Point GetClickablePointCore()
        {
            if (_item is { Connector: not null } connector && parent.Current(this))
                return owner.ConnectorClickablePoint(connector);
            var bounds = _item is { Group: not null } group && parent.Current(this)
                ? SlideObjectTree.Project(group).Reverse().Select(owner.ObjectScreenBounds).FirstOrDefault(rect => !rect.IsEmpty, Rect.Empty)
                : GetBoundingRectangleCore();
            return bounds.IsEmpty ? new Point(double.NaN, double.NaN) : new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        }
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.None;
        protected override bool IsEnabledCore() => parent.Current(this) && owner.IsEnabled;
        protected override bool IsKeyboardFocusableCore() => IsEnabledCore() && owner.Focusable;
        protected override bool HasKeyboardFocusCore() => owner.IsKeyboardFocused && owner._selected == Id;
        protected override bool IsOffscreenCore() => GetBoundingRectangleCore().IsEmpty;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsPasswordCore() => false;
        protected override bool IsRequiredForFormCore() => false;
        protected override int GetPositionInSetCore() => _position;
        protected override int GetSizeOfSetCore() => parent.ObjectCount;
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override AutomationPeer GetParentCore() => parent;
        protected override List<AutomationPeer> GetChildrenCore() => [];
        protected override void SetFocusCore() => Select();
        public bool IsSelected => parent.Current(this) && owner._selection.Contains(Id);
        public IRawElementProviderSimple SelectionContainer => parent.Provider();
        public void Select() => Select(SlidePickMode.Replace);
        public void AddToSelection() => Select(SlidePickMode.Add);
        public void RemoveFromSelection() => Select(SlidePickMode.Remove);

        private void Select(SlidePickMode mode)
        {
            void Apply()
            {
                if (!parent.Current(this) || !owner.IsEnabled) throw new InvalidOperationException("当前幻灯片对象不可选中。");
                if (mode != SlidePickMode.Remove) owner.Focus();
                owner.SelectionChanged?.Invoke(owner, new SlidePick(Id, Mode: mode));
            }
            if (owner.Dispatcher.CheckAccess()) Apply();
            else owner.Dispatcher.Invoke(Apply);
        }
    }
}
