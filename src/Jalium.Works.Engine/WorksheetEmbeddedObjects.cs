using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum WorksheetEmbeddedKind { Ole, LinkedOle, ActiveX, FormControl, Unknown }
public enum WorksheetFormKind { None, CheckBox, Spin, Scroll, Radio, List, Drop, Button, Group, Label, Edit, Other }

/// <summary>Passive content for display and print. Executable data and external addresses stay in the original package.</summary>
public sealed record WorksheetEmbeddedObject(Guid Id, uint ShapeId, WorksheetEmbeddedKind Kind, string Caption,
    WorksheetChartAnchor? Anchor)
{
    public WorksheetFormKind Control { get; init; }
    public CellAddress? LinkedCell { get; init; }
    public string Program { get; init; } = "";
    public RasterAsset? Picture { get; init; }
    public bool PrintWithSheet { get; init; } = true;
    public bool Visible { get; init; } = true;
    public bool HasAction { get; init; }
    public int? CachedValue { get; init; }
    public int Minimum { get; init; }
    public int Maximum { get; init; } = 100;
    public int Increment { get; init; } = 1;
    public int DrawingOrder { get; init; }

    // A JWORK projection can be displayed but must never grant authority to write a cell.
    internal bool VerifiedLink { get; init; }
    [JsonIgnore] public bool CanExecute => false;
    [JsonIgnore] public bool CanDisplay => Visible && Anchor is not null;
    [JsonIgnore] public string TypeName => Kind switch
    {
        WorksheetEmbeddedKind.Ole => "嵌入对象",
        WorksheetEmbeddedKind.LinkedOle => "链接对象",
        WorksheetEmbeddedKind.ActiveX => "ActiveX 控件",
        WorksheetEmbeddedKind.FormControl => Control switch
        {
            WorksheetFormKind.CheckBox => "复选框", WorksheetFormKind.Radio => "单选按钮",
            WorksheetFormKind.Spin => "微调按钮", WorksheetFormKind.Scroll => "滚动条",
            WorksheetFormKind.Drop => "下拉列表", WorksheetFormKind.List => "列表框",
            WorksheetFormKind.Button => "按钮", WorksheetFormKind.Group => "分组框",
            WorksheetFormKind.Label => "标签", WorksheetFormKind.Edit => "编辑框", _ => "表单控件"
        },
        _ => "工作表对象"
    };
}

/// <summary>Current presentation and the result of checking a form control's local link.</summary>
public sealed record WorksheetEmbeddedView(WorksheetEmbeddedObject Object, int? Value, bool CanUpdateCell, string Status)
{
    public string ValueText => Object.Control switch
    {
        WorksheetFormKind.CheckBox or WorksheetFormKind.Radio => Value switch { 1 => "已选中", 0 => "未选中", _ => "未确定" },
        _ => Value?.ToString(CultureInfo.InvariantCulture) ?? ""
    };
}

public static class WorksheetEmbeddedObjects
{
    internal const int MaxPerSheet = 128;
    internal const int MaxPerWorkbook = 512;
    internal const long MaxPreviewBytes = 24L * 1024 * 1024;

    public static ImmutableArray<WorksheetEmbeddedView> Describe(Worksheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        return [.. sheet.EmbeddedObjects.Select(item => Describe(sheet, item))];
    }

    internal static WorksheetEmbeddedView Describe(Worksheet sheet, WorksheetEmbeddedObject item)
    {
        int? current = item.CachedValue;
        WorksheetEmbeddedView Disabled(string reason) => new(item, current, false, reason);
        if (item.Kind == WorksheetEmbeddedKind.LinkedOle) return Disabled("仅显示缓存，不访问链接目标。");
        if (item.Kind == WorksheetEmbeddedKind.ActiveX) return Disabled("仅预览，未加载 ActiveX 组件。");
        if (item.Kind != WorksheetEmbeddedKind.FormControl) return Disabled("仅预览，未激活嵌入对象。");
        if (item.Control is not (WorksheetFormKind.CheckBox or WorksheetFormKind.Spin or WorksheetFormKind.Scroll))
            return Disabled("当前类型只支持预览。");
        if (item.LinkedCell is not { } target) return Disabled("没有可用的本表单元格链接。");
        var cell = sheet.Cells.GetValueOrDefault(target);
        if (cell is not null && (cell.IsFormula || cell.RichValue is not null || cell.RichText is not null))
            return Disabled("目标含公式或复合内容，不能通过控件覆盖。");
        if (cell is { Input.Length: > 0 })
        {
            if (!TryValue(item, cell.Input, out int value) || cell.ValueKind is CellValueKind.Text or CellValueKind.Error)
                return Disabled("目标单元格的值与控件类型不匹配。");
            current = value;
        }
        if (!item.VerifiedLink || !item.Visible || item.HasAction || sheet.IsChartSheet)
            return Disabled("仅支持已核对本表链接且没有附加动作的控件。");
        if (sheet.Protection is not null || !WorksheetProtectionPolicy.CanWriteCell(sheet, target))
            return Disabled("工作表受保护，无法写入关联单元格。");
        if (sheet.MergeAt(target) is not null || sheet.ArrayFormulaAt(target) is not null ||
            sheet.PivotAt(target) is not null || sheet.DataTableAt(target) is not null)
            return Disabled("关联单元格属于合并区域或计算区域。");
        return new(item, current, true, $"确认后仅更新 {target}，不会运行原控件。");
    }

    internal static bool TryValue(WorksheetEmbeddedObject item, string input, out int value)
    {
        if (item.Control == WorksheetFormKind.CheckBox && bool.TryParse(input, out bool selected))
        {
            value = selected ? 1 : 0;
            return true;
        }
        if (!int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
        return item.Control == WorksheetFormKind.CheckBox ? value is 0 or 1 :
            item.Control is WorksheetFormKind.Spin or WorksheetFormKind.Scroll && value >= item.Minimum && value <= item.Maximum;
    }

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        long bytes = 0;
        var ids = new HashSet<Guid>();
        foreach (var sheet in sheets)
        {
            if (sheet.EmbeddedObjects.IsDefault || sheet.EmbeddedObjects.Length > MaxPerSheet)
                throw new InvalidDataException("工作表嵌入对象数量无效。");
            foreach (var item in sheet.EmbeddedObjects)
            {
                if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id) || ids.Count > MaxPerWorkbook ||
                    !Enum.IsDefined(item.Kind) || !Enum.IsDefined(item.Control) || item.ShapeId == 0 ||
                    item.Caption is null or { Length: > 512 } || item.Program is null or { Length: > 128 } ||
                    item.Anchor is not null && !WorkbookCharts.ValidAnchor(item.Anchor) ||
                    item.LinkedCell is { IsValid: false } || item.Minimum > item.Maximum || item.Increment <= 0 ||
                    item.DrawingOrder is < 0 or > 1_000_000)
                    throw new InvalidDataException("工作表嵌入对象的标识、位置或控件设置无效。");
                try { XmlConvert.VerifyXmlChars(item.Caption); XmlConvert.VerifyXmlChars(item.Program); }
                catch (XmlException error) { throw new InvalidDataException("嵌入对象名称含无效字符。", error); }
                if (item.Picture is not { } picture) continue;
                picture.Validate();
                if ((bytes += picture.Bytes.Length) > MaxPreviewBytes)
                    throw new InvalidDataException("嵌入对象预览超过预算。");
            }
        }
    }
}
