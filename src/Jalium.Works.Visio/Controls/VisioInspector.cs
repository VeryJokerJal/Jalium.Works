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
        public string Label { get => label; set => Edit(ref label, value); }
        public string Left { get => left; set => Edit(ref left, value); }
        public string Top { get => top; set => Edit(ref top, value); }
        public string Wide { get => wide; set => Edit(ref wide, value); }
        public string High { get => high; set => Edit(ref high, value); }
        public string Ratio { get => ratio; set => Edit(ref ratio, value); }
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
                (Route is null && (Wide != Format(Figure?.Bounds.Width ?? Page.Width) || High != Format(Figure?.Bounds.Height ?? Page.Height))) ||
                (Selected is null && Ratio != Format(Page.Scale));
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
                wide = Format(b?.Width ?? Page.Width);
                high = Format(b?.Height ?? Page.Height);
                ratio = Format(Page.Scale);
                Dirty = false;
                Changed(nameof(InspectorTitle), nameof(LabelHeading), nameof(Dimensions), nameof(ShapePanel), nameof(PagePanel),
                    nameof(LinePanel), nameof(SizePanel), nameof(Actions), nameof(Protected), nameof(CanChange), nameof(Label),
                    nameof(Left), nameof(Top), nameof(Wide), nameof(High), nameof(Ratio), nameof(FromPort), nameof(ToPort),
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
                    var item = f.Shape with
                    {
                        Label = Label, X = Left == Format(f.Bounds.X) ? f.Bounds.X : Read(Left),
                        Y = Top == Format(f.Bounds.Y) ? f.Bounds.Y : Read(Top),
                        Width = Wide == Format(f.Bounds.Width) ? f.Shape.Width : Read(Wide),
                        Height = High == Format(f.Bounds.Height) ? f.Shape.Height : Read(High)
                    };
                    return VisioSdk.WithShape(Document, pageId, item);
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
                f.Shape with { Fill = null, Stroke = null, Ink = null, Width = null, Height = null }), f.Shape.Id, "已重新跟随母形状");

        private void TransferMaster(DiagramFigure f) =>
            Commit(() =>
            {
                var master = f.Master with { Fill = f.Fill, Stroke = f.Stroke, Ink = f.Ink };
                var next = VisioSdk.WithMaster(Document, master);
                return VisioSdk.WithShape(next, pageId, f.Shape with { Fill = null, Stroke = null, Ink = null });
            }, f.Shape.Id, "已更新母形状配色，保留其他实例的独立设置");
    }
}
