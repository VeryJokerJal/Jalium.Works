using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    private sealed partial class View
    {
        private string label = "", left = "", top = "", wide = "", high = "", ratio = "";
        private bool reading;
        private Guid? inspectorShape;
        private bool dataMode;
        private int fieldIndex = -1;
        private string fieldName = "", fieldValue = "", fieldRule = "";
        public string FieldName { get => fieldName; set => Edit(ref fieldName, value); }
        public string FieldValue { get => fieldValue; set => Edit(ref fieldValue, value); }
        public string FieldRule { get => fieldRule; set => Edit(ref fieldRule, value); }
        public Choice[] Fields { get; private set; } = [];
        public bool IsData => dataMode && Figure is not null;
        public bool IsProperties => !IsData;
        public Visibility DataPanel => Visible(IsData);
        public Visibility PropertiesPanel => Visible(!IsData);
        public Visibility Existing => Visible(CurrentField is not null);
        public string SheetName => Figure?.Shape.SheetId is > 0 and var sheet ? $"Sheet.{sheet}" : "形状数据";
        public string FieldHeading => CurrentField is null ? "添加字段" : "编辑字段";
        private DiagramField? CurrentField => Figure is { } f && fieldIndex >= 0 && fieldIndex < f.Shape.Fields.Length
            ? f.Shape.Fields[fieldIndex] : null;
        private bool FieldEdited => FieldName != (CurrentField?.Name ?? "") || FieldValue != (CurrentField?.Value ?? "") ||
            FieldRule != (CurrentField?.Formula ?? "");
        private static string DimensionText(string? formula, double value) => formula is null
            ? Format(value) : formula.TrimStart().StartsWith('=') ? formula : "=" + formula;
        private string ActualWidth => DimensionText(Figure?.Shape.WidthFormula, Figure?.Bounds.Width ?? Page.Width);
        private string ActualHeight => DimensionText(Figure?.Shape.HeightFormula, Figure?.Bounds.Height ?? Page.Height);
        public string Label { get => label; set => Edit(ref label, value); }
        public string Left { get => left; set => Edit(ref left, value); }
        public string Top { get => top; set => Edit(ref top, value); }
        public string Wide { get => wide; set => Edit(ref wide, value); }
        public string High { get => high; set => Edit(ref high, value); }
        public string Ratio { get => ratio; set => Edit(ref ratio, value); }
        public int SizeColumns => Math.Max(Wide.Length, High.Length) > 8 ? 1 : 2;
        public int SizeRows => SizeColumns == 1 ? 2 : 1;
        public string InspectorTitle => Figure?.Master.Name ?? (Route is null ? "绘图页" : "连接线");
        public string LabelHeading => Selected is null ? "页面名称" : "显示文字";
        public string Dimensions => Scene is null ? "" : Figure is { } f
            ? $"{Page.Millimeters(f.Bounds.Width):0.##} × {Page.Millimeters(f.Bounds.Height):0.##} 毫米"
            : Route is { } r ? $"共 {r.Connector.Waypoints.Length} 个固定折点"
            : $"纸张  {Page.Paper.Width:0.#} × {Page.Paper.Height:0.#} 磅";
        public Visibility ShapePanel => Visible(Figure is not null);
        public Visibility PagePanel => Visible(Selected is null);
        public Visibility SizePanel => Visible(Route is null);
        public Visibility LinePanel => Visible(Route is not null);
        public Visibility Actions => Visible(Selected is not null);
        public Visibility DraftActions => Visible(Dirty);
        public Visibility Protected => Visible(Locked);
        private bool Locked => Scene is not null && Page.Layers.Any(l => l.Locked &&
            (l.Id == Figure?.Shape.LayerId || l.Id == Route?.Connector.LayerId));
        public bool CanChange => Ready && !Locked;
        public bool CanApply => CanChange && Dirty;
        public bool CanDelete => Editable && !Locked && Selected is not null;
        public bool ArrowEnabled => Route?.Connector.Arrow == true;
        public bool JumpEnabled => Route?.Connector.Jump == true;
        public string FromPort => "起点 · " + Side(Route?.Connector.From.Port);
        public string ToPort => "终点 · " + Side(Route?.Connector.To.Port);
        public Swatch[] Swatches { get; }

        private static string Side(DiagramPort? port) => port switch
        {
            DiagramPort.Left => "左", DiagramPort.Right => "右", DiagramPort.Top => "上", DiagramPort.Bottom => "下", _ => "自动"
        };

        private void Edit(ref string storage, string? value, [CallerMemberName] string? property = null)
        {
            if (reading || !CanChange || !Set(ref storage, value ?? "", property)) return;
            Dirty = Label != ActualLabel || (Figure is { } f && (Left != Format(f.Bounds.X) || Top != Format(f.Bounds.Y))) ||
                (Route is null && (Wide != ActualWidth || High != ActualHeight)) || (Figure is not null && FieldEdited) ||
                (Selected is null && Ratio != Format(Page.Scale));
            if (property is nameof(Wide) or nameof(High)) Changed(nameof(SizeColumns), nameof(SizeRows));
            Message = Dirty ? "Ctrl + Enter 应用，Esc 取消" : "已恢复当前值";
            StateChanged();
        }

        private string ActualLabel => Figure?.Shape.Label ?? Route?.Connector.Label ?? Page.Name;
        private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        private static double Read(string value)
        {
            if (double.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)) return number;
            throw new InvalidDataException("请输入有效数字，小数点使用句点。");
        }

        internal void ShowProperties(bool data, int? index = null)
        {
            if (!Guard() || (data && Figure is null)) return;
            dataMode = data;
            if (index.HasValue) fieldIndex = index.Value;
            ReadInspector();
        }

        private void ReadFields()
        {
            var shape = Figure?.Shape;
            if (inspectorShape != shape?.Id)
            {
                inspectorShape = shape?.Id;
                fieldIndex = -1;
                dataMode = false;
            }
            if (CurrentField is null) fieldIndex = -1;
            fieldName = CurrentField?.Name ?? "";
            fieldValue = CurrentField?.Value ?? "";
            fieldRule = CurrentField?.Formula ?? "";
            Fields = shape is null ? [] : shape.Fields.Select((field, index) =>
                new Choice(field.Name, new(() => ShowProperties(true, index)), index == fieldIndex,
                    (field.Link is not null ? "↗   " : field.Formula is null ? "" : "ƒ   ") + field.Value)).ToArray();
            Changed(nameof(Unlinked), nameof(Linked), nameof(SourceDescription), nameof(SourceAge), nameof(IndicatorTitle),
                nameof(IndicatorActive), nameof(CanEditField));
            Changed(nameof(IsData), nameof(IsProperties), nameof(DataPanel), nameof(PropertiesPanel), nameof(SheetName),
                nameof(Fields), nameof(FieldName), nameof(FieldValue), nameof(FieldRule), nameof(Existing), nameof(FieldHeading));
        }

        private void DeleteField()
        {
            if (Figure is not { } f || CurrentField is null || Locked) return;
            var item = f.Shape with
            {
                Fields = f.Shape.Fields.RemoveAt(fieldIndex),
                Indicator = string.Equals(f.Shape.Indicator?.Field, CurrentField.Name, StringComparison.OrdinalIgnoreCase)
                    ? null : f.Shape.Indicator
            };
            Commit(() => VisioSdk.WithShape(Document, pageId, item), item.Id, "已删除字段，可撤销");
        }

        private void ReadInspector()
        {
            if (Scene is null) return;
            reading = true;
            try
            {
                var b = Figure?.Bounds;
                label = ActualLabel;
                left = Format(b?.X ?? 0);
                top = Format(b?.Y ?? 0);
                wide = ActualWidth;
                high = ActualHeight;
                ReadFields();
                ratio = Format(Page.Scale);
                Dirty = false;
                Changed(nameof(InspectorTitle), nameof(LabelHeading), nameof(Dimensions), nameof(ShapePanel), nameof(PagePanel),
                    nameof(LinePanel), nameof(SizePanel), nameof(Actions), nameof(Protected), nameof(CanChange), nameof(Label),
                    nameof(Left), nameof(Top), nameof(Wide), nameof(High), nameof(SizeColumns), nameof(SizeRows), nameof(Ratio), nameof(FromPort), nameof(ToPort),
                    nameof(ArrowEnabled), nameof(JumpEnabled));
                StateChanged();
            }
            finally { reading = false; }
        }

        private void ApplyInspector()
        {
            var id = Selected;
            Commit(Build, id, "已应用更改", allowDraft: true);
            DiagramDocument Build()
            {
                if (Figure is { } f)
                {
                    var fields = f.Shape.Fields;
                    if (FieldEdited && CurrentField?.Link is null)
                    {
                        var entry = new DiagramField(FieldName.Trim(), FieldValue,
                            string.IsNullOrWhiteSpace(FieldRule) ? null : FieldRule);
                        fields = CurrentField is null ? fields.Add(entry) : fields.SetItem(fieldIndex, entry);
                    }
                    string? widthRule = Wide == ActualWidth ? f.Shape.WidthFormula : Rule(Wide);
                    string? heightRule = High == ActualHeight ? f.Shape.HeightFormula : Rule(High);
                    var item = f.Shape with
                    {
                        Label = Label, X = Left == Format(f.Bounds.X) ? f.Bounds.X : Read(Left),
                        Y = Top == Format(f.Bounds.Y) ? f.Bounds.Y : Read(Top),
                        Fields = fields,
                        Indicator = f.Shape.Indicator is { } color && CurrentField is { } field &&
                            color.Field.Equals(field.Name, StringComparison.OrdinalIgnoreCase) && FieldEdited
                            ? color with { Field = FieldName.Trim() } : f.Shape.Indicator,
                        WidthFormula = widthRule, HeightFormula = heightRule,
                        Width = Wide == ActualWidth || widthRule is not null ? f.Shape.Width : Read(Wide),
                        Height = High == ActualHeight || heightRule is not null ? f.Shape.Height : Read(High)
                    };
                    return VisioSdk.WithShape(Document, pageId, item);

                    static string? Rule(string value) => value.TrimStart().StartsWith('=') ? value.Trim() : null;
                }
                if (Route is { } line) return VisioSdk.WithConnector(Document, pageId, line.Connector with { Label = Label });
                return VisioSdk.WithPage(Document, Page with
                {
                    Name = Label.Trim(), Width = Wide == Format(Page.Width) ? Page.Width : Read(Wide),
                    Height = High == Format(Page.Height) ? Page.Height : Read(High),
                    Scale = Ratio == Format(Page.Scale) ? Page.Scale : Read(Ratio)
                });
            }
        }

        private Swatch[] CreateSwatches() =>
        [
            Color("钴蓝", "#EAF0FF", "#617BC5", "#273E74"),
            Color("松绿", "#DDF4ED", "#40967E", "#165948"),
            Color("琥珀", "#FFF1D6", "#D79637", "#774811"),
            Color("鸢尾", "#F1ECFD", "#9473CB", "#543282"),
            Color("珊瑚", "#FDE9E5", "#D17A6A", "#873F32"),
            Color("石墨", "#E8EDF3", "#76879D", "#354356")
        ];

        private Swatch Color(string name, string fill, string edge, string ink) =>
            new(name, UiState.Brush(fill), UiState.Brush(edge), new(() =>
            {
                if (Figure is { } f) Commit(() => VisioSdk.WithShape(Document, pageId,
                    f.Shape with { Fill = fill, Stroke = edge, Ink = ink }), Selected, "已更改实例配色");
            }));

        private void RestoreMaster(DiagramFigure f) =>
            Commit(() => VisioSdk.WithShape(Document, pageId,
                f.Shape with { Fill = null, Stroke = null, Ink = null, Width = null, Height = null, WidthFormula = null, HeightFormula = null }), f.Shape.Id, "已重新跟随母形状");

        private void TransferMaster(DiagramFigure f) =>
            Commit(() =>
            {
                var master = f.Master with { Fill = f.Fill, Stroke = f.Stroke, Ink = f.Ink };
                var next = VisioSdk.WithMaster(Document, master);
                return VisioSdk.WithShape(next, pageId, f.Shape with { Fill = null, Stroke = null, Ink = null });
            }, f.Shape.Id, "已更新母形状配色，保留其他实例的独立设置");
    }
}
