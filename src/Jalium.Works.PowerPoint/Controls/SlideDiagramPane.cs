using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.PowerPoint;

/// <summary>Templateable diagram inspector. The theme owns every visual, including the five layout previews.</summary>
[TemplatePart(Name = "PART_DiagramSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_NodeText", Type = typeof(TextBox))]
public sealed class SlideDiagramPane : Control
{
    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideDiagramPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static SlideDiagramPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideDiagramPane),
        new FrameworkPropertyMetadata(typeof(SlideDiagramPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_DiagramSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal void FocusLabel(bool select)
    {
        ApplyTemplate();
        if (GetTemplateChild("PART_NodeText") is not TextBox field) return;
        field.Focus();
        if (select) field.SelectAll();
    }
}

public partial class PowerPointEditor
{
    private SlideDiagramPane? _diagramPane;

    private void InsertDiagram()
    {
        if (!CanEdit || !TryCommitPendingInput() || _document is not { } deck || CurrentSlide is not { } slide) return;
        var root = new SlideDiagramNode(Guid.NewGuid(), "产品发布");
        var diagram = new SlideDiagram(SlideDiagramLayout.Hierarchy, [root,
            new(Guid.NewGuid(), "需求研究", root.Id), new(Guid.NewGuid(), "设计开发", root.Id),
            new(Guid.NewGuid(), "发布运营", root.Id)]);
        var frame = new LogicalBounds(deck.Width * .08, deck.Height * .22, deck.Width * .84, deck.Height * .64);
        var shape = diagram.ToShape(Guid.NewGuid(), frame, "层级图示");
        var previous = _picked;
        _tableSelection = _tableFocus = _tableAnchor = null;
        _picked = shape.Id;
        if (!ChangeSlide(slide with { Objects = slide.Objects.Add(shape) })) { _picked = previous; return; }
        OpenDiagram();
    }

    private void OpenDiagram()
    {
        if (SelectedObject?.Group?.Diagram is null || !TryCommitPendingInput()) return;
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        _tools.Review.Close();
        _tools.Comments.Close();
        _tools.Animations.Close();
        _tools.Charts.Close();
        _tools.Media.Close();
        _tools.ReadingOrder.Close();
        _tools.RichText.Close();
        _tools.Layout.Close();
        _tools.Equations.Close();
        _tools.CustomShows.Close();
        _tools.ZoomNavigation.Close();
        _tools.Diagrams.Open();
        _tools.NotifyInspectorMode();
        _diagramPane?.FocusLabel(true);
    }

    private bool DiagramKey(KeyEventArgs args)
    {
        var tools = _tools.Diagrams;
        if (args.Key == Key.I && args.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            var command = SelectedObject?.Group?.Diagram is not null ? tools.Edit : tools.Insert;
            if (!command.CanExecute(null)) return false;
            command.Execute(null);
            return true;
        }
        if (!tools.IsOpen || _diagramPane?.IsKeyboardFocusWithin != true) return false;
        if (args.Key == Key.Escape && args.KeyboardModifiers == ModifierKeys.None)
        {
            if (tools.Dirty) tools.Discard();
            else tools.Done.Execute(null);
            return true;
        }
        if (args.KeyboardModifiers == ModifierKeys.Control && args.Key == Key.Enter)
        {
            tools.Apply.Execute(null);
            return true;
        }
        if (args.KeyboardModifiers != ModifierKeys.Alt) return false;
        var action = args.Key switch
        {
            Key.Up => tools.Earlier, Key.Down => tools.Later, Key.Left => tools.Promote, Key.Right => tools.Demote, _ => null
        };
        action?.Execute(null);
        return action is not null;
    }

    private sealed class DiagramTools : Bindable
    {
        private const int PageSize = 6;
        private readonly PowerPointEditor _owner;
        private SlideDiagram? _model;
        private Guid? _shape, _selected;
        private int _index;
        private bool _committing, _loading;
        private string _draft = "", _message = "";
        private string? _original;
        private SlideDiagramNode? Current => _model is not null ? _model.Nodes[_index] : null;
        private bool CanEdit => _owner.CanEdit && IsOpen && _model is not null;
        private bool CanInsert => CanEdit && _model!.Nodes.Length < SlideDiagram.MaximumNodes;

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NodeRow))]
        internal DiagramTools(PowerPointEditor owner)
        {
            _owner = owner;
            Insert = new(owner.InsertDiagram, () => owner.CanEdit && owner.CurrentSlide is not null);
            Edit = new(owner.OpenDiagram, () => owner.SelectedObject?.Group?.Diagram is not null);
            Done = new(Finish);
            Apply = new(() => Commit(), () => CanEdit && Dirty);
            Layout = new(value =>
            {
                if (value is string key && Enum.TryParse<SlideDiagramLayout>(key, out var layout))
                    Commit(d => d.ChangeLayout(layout));
            }, _ => CanEdit);
            AddSibling = new(() => Add(child: false), () => CanInsert);
            AddChild = new(() => Add(child: true), () => CanInsert && _model!.DepthOf(Current!.Id) < SlideDiagram.MaximumLevels - 1);
            Remove = new(Delete, () => CanEdit && _model!.Nodes.Length > 1);
            Earlier = new(() => Shift(-1), () => CanEdit && Sibling(-1) is not null);
            Later = new(() => Shift(1), () => CanEdit && Sibling(1) is not null);
            Promote = new(RaiseLevel, () => CanEdit && Current!.ParentId is not null);
            Demote = new(() => Commit(d => d.Move(Current!.Id, Sibling(-1)!.Id)), () => CanEdit && Sibling(-1) is not null);
            Back = new(() => Choose(_model!.Nodes[PageStart - PageSize].Id), () => IsOpen && PageStart > 0);
            Next = new(() => Choose(_model!.Nodes[PageStart + PageSize].Id), () => IsOpen && PageStart + PageSize < _model!.Nodes.Length);
        }

        public WorksCommand Insert { get; }
        public WorksCommand Edit { get; }
        public WorksCommand Done { get; }
        public WorksCommand Layout { get; }
        public WorksCommand Apply { get; }
        public WorksCommand AddSibling { get; }
        public WorksCommand AddChild { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand Promote { get; }
        public WorksCommand Demote { get; }
        public WorksCommand Back { get; }
        public WorksCommand Next { get; }
        public bool IsOpen => _model is not null;
        public Visibility Visibility => Visible(IsOpen);
        public bool IsReadOnly => !CanEdit;
        public bool Dirty => !_loading && IsOpen && _original is not null && _draft != _original;
        public bool Vertical => _model?.Layout == SlideDiagramLayout.Hierarchy;
        public bool Horizontal => _model?.Layout == SlideDiagramLayout.HorizontalTree;
        public bool Process => _model?.Layout == SlideDiagramLayout.Process;
        public bool Cycle => _model?.Layout == SlideDiagramLayout.Cycle;
        public bool Grid => _model?.Layout == SlideDiagramLayout.Grid;
        public string Summary => _model is null ? "" : $"{_model.Nodes.Length} 个节点  ·  {_model.Nodes.Max(n => _model.DepthOf(n.Id)) + 1} 个层级";
        public Visibility More => Visible(_model?.Nodes.Length > PageSize);
        public string Position => _model is null ? "" : $"{PageStart + 1}–{Math.Min(PageStart + PageSize, _model.Nodes.Length)}";
        public string Label => Current is null ? "" : $"节点文字   /   {_index + 1:00}";
        public string Hint => _message.Length > 0 ? _message : _model?.UsesFallback == true
            ? "原布局暂未识别，现按层级显示。" : Dirty ? "Ctrl+Enter 应用文字，Esc 放弃本次输入。" : "删除后，下级会自动提升。";
        public NodeRow[] Rows { get; private set; } = [];
        private int PageStart => _index / PageSize * PageSize;

        public string Draft
        {
            get => _draft;
            set
            {
                if (_loading || !CanEdit || !Set(ref _draft, value ?? "")) return;
                _message = "";
                Apply.Requery();
                Notify(nameof(Hint));
            }
        }

        internal void Open()
        {
            _shape = _owner.SelectedObject!.Id;
            _selected = null;
            Load(SlideDiagram.FromShape(_owner.SelectedObject));
        }

        internal void Close()
        {
            _model = null;
            _selected = _shape = null;
            _owner._stage?.FocusDiagramNode(null);
            _original = null;
            _draft = _message = "";
            Rows = [];
            Notify(nameof(Rows));
            Notify(nameof(Visibility));
            Notify(nameof(IsOpen));
        }

        internal void Refresh()
        {
            Insert.Requery();
            Edit.Requery();
            if (!IsOpen || _committing) return;
            if (_owner.SelectedObject is not { Group.Diagram: not null } shape || _shape != shape.Id)
            {
                Close();
                _owner._tools.NotifyInspectorMode();
                return;
            }
            if (Dirty)
            {
                if (SlideDiagram.FromShape(shape).Nodes.FirstOrDefault(n => n.Id == _selected)?.Text != _original)
                    Message("当前节点已更改。按 Esc 加载最新文字。");
                return;
            }
            Load(SlideDiagram.FromShape(shape));
        }

        internal bool ApplyDraft() => !Dirty || Commit();

        internal void Discard()
        {
            if (_owner.SelectedObject?.Group?.Diagram is not null)
                Load(SlideDiagram.FromShape(_owner.SelectedObject));
        }

        private void Finish()
        {
            if (!ApplyDraft()) return;
            Close();
            _owner._tools.NotifyInspectorMode();
            _owner.Activate();
        }

        private void Load(SlideDiagram model)
        {
            _loading = true;
            try
            {
                _model = model;
                _index = 0;
                for (int i = 0; i < model.Nodes.Length; i++)
                    if (model.Nodes[i].Id == _selected) { _index = i; break; }
                _selected = model.Nodes[_index].Id;
                _owner._stage?.FocusDiagramNode(_selected);
                _original = _draft = model.Nodes[_index].Text;
                _message = "";
                Rows = [.. model.Nodes.Skip(PageStart).Take(PageSize).Select((n, i) =>
                    new NodeRow(this, n, PageStart + i + 1, model.DepthOf(n.Id)))];
                foreach (string name in new[] { nameof(Visibility), nameof(IsOpen), nameof(IsReadOnly), nameof(Summary), nameof(Position),
                    nameof(Vertical), nameof(Horizontal), nameof(Process), nameof(Cycle), nameof(Grid), nameof(More), nameof(Label),
                    nameof(Rows), nameof(Draft), nameof(Hint) }) Notify(name);
            }
            finally { _loading = false; }
            foreach (var command in new[] { Layout, AddChild, AddSibling, Earlier, Later, Promote, Demote, Remove, Apply, Back, Next })
                command.Requery();
        }

        internal void Choose(Guid id, bool focus = true)
        {
            if (_model is null || !ApplyDraft()) return;
            _selected = id;
            Load(_model);
            if (focus) _owner._diagramPane?.FocusLabel(true);
        }

        private void Add(bool child)
        {
            if (Current is not { } node) return;
            var added = new SlideDiagramNode(Guid.NewGuid(), "新节点", child ? node.Id : node.ParentId);
            if (Commit(d => d.Insert(added, child ? null : node.Id), added.Id))
                _owner._diagramPane?.FocusLabel(true);
        }

        private void Delete()
        {
            if (_model is null || _model.Nodes.Length < 2) return;
            var next = _model.Nodes[_index + 1 < _model.Nodes.Length ? _index + 1 : _index - 1];
            Commit(d => d.Remove(Current!.Id), next.Id);
        }

        private SlideDiagramNode? Sibling(int distance, SlideDiagramNode? relative = null)
        {
            if (_model is null || (relative ?? Current) is not { } node) return null;
            var siblings = _model.Nodes.Where(n => n.ParentId == node.ParentId).ToArray();
            int dest = Array.IndexOf(siblings, node) + distance;
            return (uint)dest < siblings.Length ? siblings[dest] : null;
        }

        private void Shift(int distance)
        {
            if (Current is not { } current) return;
            var before = Sibling(distance < 0 ? -1 : 2);
            Commit(d => d.Move(current.Id, current.ParentId, before?.Id));
        }

        private void RaiseLevel()
        {
            if (_model is null || Current is not { ParentId: { } parentId } node) return;
            var parent = _model.Nodes.Single(n => n.Id == parentId);
            Commit(d => d.Move(node.Id, parent.ParentId, Sibling(1, parent)?.Id));
        }

        private bool Commit(Func<SlideDiagram, SlideDiagram>? transform = null, Guid? select = null)
        {
            if (!CanEdit || _committing || _owner.CurrentSlide is not { } page || _owner.SelectedObject is not { } shape ||
                shape.Id != _shape || Current is not { } node) return false;
            try
            {
                var actual = SlideDiagram.FromShape(shape);
                if (actual.Nodes.FirstOrDefault(n => n.Id == node.Id)?.Text != _original ||
                    transform is not null && !actual.Nodes.SequenceEqual(_model!.Nodes))
                {
                    Message("图示已更改。按 Esc 加载最新内容。");
                    return false;
                }
                var revised = Dirty ? actual.Rename(node.Id, Draft) : actual;
                if (transform is not null) revised = transform(revised);
                _committing = true;
                if ((revised with { Nodes = actual.Nodes } != actual || !actual.Nodes.SequenceEqual(revised.Nodes)) &&
                    !_owner.Execute(new SetSlideDiagram(page.Id, shape.Id, revised)))
                {
                    Message("未能应用修改，请检查图示及其层级。");
                    return false;
                }
                _selected = select ?? node.Id;
                Load(revised);
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException)
            {
                Message(error.Message);
                return false;
            }
            finally { _committing = false; }
        }

        private void Message(string value) { _message = value; Notify(nameof(Hint)); }

        public sealed class NodeRow
        {
            internal NodeRow(DiagramTools owner, SlideDiagramNode node, int number, int depth)
            {
                Number = number.ToString("00");
                Inset = new(Math.Min(depth, 7) * 13, 0, 0, 0);
                Title = string.IsNullOrWhiteSpace(node.Text) ? "空白节点" : node.Text.ReplaceLineEndings(" ");
                Current = node.Id == owner._selected;
                Name = $"第 {number} 个节点，第 {depth + 1} 级，{Title}" + (Current ? "，已选择" : "");
                Pick = new(() => owner.Choose(node.Id));
            }
            public string Number { get; }
            public Thickness Inset { get; }
            public string Title { get; }
            public bool Current { get; }
            public string Name { get; }
            public WorksCommand Pick { get; }
        }
    }
}
