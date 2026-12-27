using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal sealed class CellGridAutomationPeer(CellGrid grid) : FrameworkElementAutomationPeer(grid), ITableProvider, ISelectionProvider
{
    private const int PeerLimit = 2048;
    private readonly Dictionary<(Guid Sheet, CellAddress Address, HeaderKind Header), VirtualCell> _peers = [];

    int IGridProvider.RowCount => grid.RowLimit;
    int IGridProvider.ColumnCount => grid.ColumnLimit;
    bool ISelectionProvider.CanSelectMultiple => true;
    bool ISelectionProvider.IsSelectionRequired => true;
    RowOrColumnMajor ITableProvider.RowOrColumnMajor => RowOrColumnMajor.RowMajor;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataGrid;
    protected override string GetClassNameCore() => nameof(CellGrid);
    protected override string GetNameCore() => "工作表网格";

    protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface switch
    {
        PatternInterface.Grid or PatternInterface.Table or PatternInterface.Selection => this,
        _ => base.GetPatternCore(patternInterface)
    };

    protected override List<AutomationPeer> GetChildrenCore()
    {
        var result = new List<AutomationPeer>();
        if (grid.Sheet is null)
            return result;
        var seen = new HashSet<CellAddress>();
        result.AddRange(Columns().Select(address => Peer(address, HeaderKind.Column)));
        foreach (var row in Rows())
        {
            result.Add(Peer(row, HeaderKind.Row));
            foreach (var column in Columns())
            {
                if (result.Count == PeerLimit)
                    return result;
                var address = grid.MergeAnchor(new CellAddress(row.Row, column.Column));
                if (seen.Add(address)) result.Add(Peer(address));
            }
        }
        return result;
    }

    IRawElementProviderSimple? IGridProvider.GetItem(int row, int column)
    {
        var address = new CellAddress(row, column);
        if (!address.IsValid || row >= grid.RowLimit || column >= grid.ColumnLimit)
            throw new ArgumentOutOfRangeException(nameof(row), "单元格坐标超出范围。");
        return grid.Sheet is null ? null : ProviderFromPeer(Peer(address));
    }

    IRawElementProviderSimple[] ITableProvider.GetColumnHeaders()
        => grid.Sheet is null ? [] : Columns().Select(address => ProviderFromPeer(Peer(address, HeaderKind.Column))).ToArray();

    IRawElementProviderSimple[] ITableProvider.GetRowHeaders()
        => grid.Sheet is null ? [] : Rows().Select(address => ProviderFromPeer(Peer(address, HeaderKind.Row))).ToArray();

    IRawElementProviderSimple[] ISelectionProvider.GetSelection()
    {
        if (grid.Sheet is null)
            return [];
        var selection = grid.SelectionSet;
        var selected = new List<IRawElementProviderSimple>();
        var seen = new HashSet<CellAddress>();
        var addresses = selection.CellCount <= PeerLimit ? selection.Addresses() :
            Rows().SelectMany(row => Columns(), (row, column) => new CellAddress(row.Row, column.Column)).Where(selection.Contains)
                .Prepend(grid.Anchor);
        foreach (var point in addresses)
        {
            var address = grid.MergeAnchor(point);
            if (seen.Add(address)) selected.Add(ProviderFromPeer(Peer(address)));
            if (selected.Count == PeerLimit) break;
        }
        return selected.ToArray();
    }

    private IEnumerable<CellAddress> Columns() =>
        Enumerable.Range(0, grid.RealizedColumns).Select(slot => new CellAddress(0, grid.ColumnAtSlot(slot)));

    private IEnumerable<CellAddress> Rows() =>
        Enumerable.Range(0, grid.RealizedRows).Select(slot => new CellAddress(grid.RowAtSlot(slot), 0));

    private VirtualCell Peer(CellAddress address, HeaderKind header = HeaderKind.None)
    {
        if (header == HeaderKind.None) address = grid.MergeAnchor(address);
        var key = (grid.Sheet?.Id ?? Guid.Empty, address, header);
        if (_peers.TryGetValue(key, out var peer))
            return peer;
        if (_peers.Count >= PeerLimit * 2)
            _peers.Clear();
        return _peers[key] = new VirtualCell(this, grid, key.Item1, address, header);
    }

    private IRawElementProviderSimple ToProvider() => ProviderFromPeer(this);
    private enum HeaderKind { None, Row, Column }

    private sealed class VirtualCell(CellGridAutomationPeer parent, CellGrid owner, Guid sheetId, CellAddress address, HeaderKind header)
        : AutomationPeer, IValueProvider, ISelectionItemProvider, IScrollItemProvider, IVirtualizedItemProvider
    {
        private bool Current => owner.Sheet?.Id == sheetId;
        private bool Header => header != HeaderKind.None;
        public override object? GetPattern(PatternInterface patternInterface) => Header ? null : patternInterface switch
        {
            PatternInterface.Value or PatternInterface.SelectionItem or PatternInterface.ScrollItem or PatternInterface.VirtualizedItem => this,
            _ => null
        };

        protected override AutomationControlType GetAutomationControlTypeCore() => Header ? AutomationControlType.HeaderItem : AutomationControlType.DataItem;
        protected override string GetClassNameCore() => Header ? "SheetHeader" : "SheetCell";
        protected override string GetNameCore() => header switch
        {
            HeaderKind.Row => $"第 {address.Row + 1} 行",
            HeaderKind.Column => $"列 {owner.ColumnCaption(address.Column)}",
            _ => owner.AddressCaption(address)
        };
        protected override string GetAutomationIdCore() => header switch
        {
            HeaderKind.Row => $"row-{address.Row + 1}", HeaderKind.Column => $"column-{address.Column + 1}", _ => address.ToString()
        };
        protected override string GetHelpTextCore()
        {
            if (Header || !Current || owner.Sheet is not { } sheet) return "";
            var merge = sheet.MergeAt(address);
            bool annotated = sheet.Notes.ContainsKey(address);
            var descriptions = new List<string>(3);
            if (merge is not null) descriptions.Add($"合并区域 {merge.Range}");
            if (annotated) descriptions.Add("含备注");
            if (sheet.Cells.GetValueOrDefault(address)?.RichValue is { } data)
                descriptions.Add(data.IsImage ? $"图像，{data.AlternateText}，Ctrl+Shift+F5 查看" :
                    $"{data.TypeName}，{data.Fields.Length} 个字段，Ctrl+Shift+F5 打开数据卡片");
            if (owner.IsValidationMarked(address)) descriptions.Add("未通过数据验证");
            if (owner.TryFilterHeader(address, out bool activeFilter))
                descriptions.Add(activeFilter ? "此列已筛选。Alt+向下键修改筛选" : "Alt+向下键打开此列的筛选");
            if (owner.Calculation?.CalculateSparkline(sheetId, address) is { } chart)
            {
                string kind = chart.Group.Kind switch
                {
                    WorksheetSparklineKind.Column => "柱形", WorksheetSparklineKind.WinLoss => "盈亏", _ => "折线"
                };
                descriptions.Add($"{kind}迷你图，源区域 {chart.Member.Source}，{chart.NumericCount} 个数据点");
                if (chart.Minimum is { } minimum && chart.Maximum is { } maximum)
                    descriptions.Add(string.Create(CultureInfo.InvariantCulture, $"纵轴 {minimum:G} 至 {maximum:G}"));
            }
            return string.Join("，", descriptions);
        }
        protected override string GetAcceleratorKeyCore() => "";
        protected override string GetAccessKeyCore() => "";
        protected override string GetItemStatusCore() => IsSelected ? "已选中" : "";
        protected override string GetItemTypeCore() => Header ? "表头" : "单元格";
        protected override string GetLocalizedControlTypeCore() => GetItemTypeCore();
        protected override Rect GetBoundingRectangleCore() => Current
            ? owner.ScreenCell(address, header == HeaderKind.Row, header == HeaderKind.Column) : Rect.Empty;
        protected override Point GetClickablePointCore()
        {
            var bounds = GetBoundingRectangleCore();
            return bounds.IsEmpty ? new Point(double.NaN, double.NaN) : new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        }
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.None;
        protected override bool IsEnabledCore() => Current && owner.IsEnabled;
        protected override bool IsKeyboardFocusableCore() => !Header && Current;
        protected override bool HasKeyboardFocusCore() => !Header && Current && owner.IsKeyboardFocused && owner.Anchor == address;
        protected override bool IsOffscreenCore() => GetBoundingRectangleCore().IsEmpty;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsPasswordCore() => false;
        protected override bool IsRequiredForFormCore() => false;
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override AutomationPeer GetParentCore() => parent;
        protected override List<AutomationPeer> GetChildrenCore() => [];
        protected override void SetFocusCore() => Dispatch(() => { owner.Select(address, address, scroll: true); owner.Focus(); });

        public string Value => Current ? owner.Display(address) : "";
        public bool IsReadOnly => !Current || !owner.CanEditCell(address);
        public void SetValue(string value) => Dispatch(() => owner.UpdateFromAutomation(address, value));
        public bool IsSelected => !Header && Current && owner.SelectionSet.Contains(address);
        public IRawElementProviderSimple SelectionContainer => parent.ToProvider();
        public void Select() => Dispatch(() => owner.Select(address, address, scroll: true));
        public void AddToSelection() => Dispatch(() => owner.AddSelectionCell(address));
        public void RemoveFromSelection() => Dispatch(() => owner.RemoveSelectionCell(address));
        public void Realize() => ScrollIntoView();
        public void ScrollIntoView() => Dispatch(() => owner.ScrollSelectionCellIntoView(address));

        private void Dispatch(Action operation)
        {
            void Guarded()
            {
                if (!Current) throw new InvalidOperationException("辅助技术操作的工作表已经切换。");
                operation();
            }
            if (owner.Dispatcher.CheckAccess()) Guarded(); else owner.Dispatcher.Invoke(Guarded);
        }
    }
}
