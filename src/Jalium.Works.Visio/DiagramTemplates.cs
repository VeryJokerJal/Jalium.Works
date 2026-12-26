using System.Collections.Immutable;

namespace Jalium.Works.Visio;

public static partial class VisioSdk
{
    public const string ThemeUri = "/Jalium.Works.Visio;component/Themes/Visio.jalxaml";

#if WORKS_JALIUM_UI
    public static Jalium.UI.ResourceDictionary CreateTheme() =>
        Jalium.Works.Sdk.UI.WorksTheme.Load(typeof(VisioWorkspace), ThemeUri);
#endif

    public static DiagramDocument Create(string name, DiagramTemplate template = DiagramTemplate.Blank)
    {
        var masters = Stencils();
        var doc = new DiagramDocument(Guid.NewGuid(), name, masters, [CreatePage("绘图页 1", masters, template)]);
        Validate(doc);
        return doc;
    }

    public static DiagramPage CreatePage(string name, ImmutableArray<DiagramMaster> masters, DiagramTemplate template = DiagramTemplate.Blank)
    {
        var layer = new DiagramLayer(Guid.NewGuid(), "主要内容");
        var lane = new DiagramLayer(Guid.NewGuid(), "分区", Locked: true);
        List<DiagramShape> nodes = [];
        List<DiagramConnector> lines = [];
        const DiagramPort top = DiagramPort.Top, right = DiagramPort.Right, bottom = DiagramPort.Bottom, left = DiagramPort.Left;
        const DiagramSymbol step = DiagramSymbol.Process, terminal = DiagramSymbol.Terminator, person = DiagramSymbol.Person;
        switch (template)
        {
            case DiagramTemplate.Blank: break;
            case DiagramTemplate.Flowchart:
            {
                var start = Add(terminal, "提交申请", 52, 209);
                var check = Add(step, "核对预算", 225, 209);
                var decide = Add(DiagramSymbol.Decision, "超出预算？", 415, 190);
                var review = Add(step, "财务复核", 604, 93);
                var sign = Add(step, "部门审批", 604, 324);
                var end = Add(terminal, "归档完成", 802, 209);
                var receipt = Add(DiagramSymbol.Document, "采购清单", 225, 351);
                Link(start, check);
                Link(check, decide);
                Link(decide, review, "是", top, left);
                Link(decide, sign, "否", bottom, left);
                Link(review, end, "", right, top);
                Link(sign, end, "", right, bottom);
                Link(receipt, check, "", top, bottom);
                break;
            }
            case DiagramTemplate.Organization:
            {
                var lead = Add(person, "项目负责人", 405, 67);
                foreach (var (x, team, member) in new[] { (135, "产品设计", "交互设计"), (405, "工程研发", "平台开发"), (675, "客户支持", "实施交付") })
                {
                    var teamLead = Add(step, team, x, 218);
                    Link(lead, teamLead, "", bottom, top);
                    Link(teamLead, Add(person, member, x, 370), "", bottom, top);
                }
                break;
            }
            case DiagramTemplate.Swimlane:
            {
                foreach (var (y, title) in new[] { (45, "销售"), (187, "仓储"), (329, "物流") })
                {
                    Add(DiagramSymbol.Rectangle, "", 44, y, 852, 142, true);
                    Add(DiagramSymbol.Rectangle, title, 44, y, 90, 142, true, "#E6F1F8");
                }
                var order = Add(terminal, "收到订单", 183, 89);
                var confirm = Add(step, "确认地址", 390, 89);
                var pick = Add(step, "备货", 390, 231);
                var pack = Add(step, "核对并打包", 655, 231);
                var ship = Add(terminal, "发货", 655, 373);
                Link(order, confirm);
                Link(confirm, pick, "", bottom, top);
                Link(pick, pack);
                Link(pack, ship, "", bottom, top);
                break;
            }
            case DiagramTemplate.ClassDiagram:
            {
                var customer = Add(DiagramSymbol.Package, "客户\n客户编号\n收货地址", 94, 171, 166, 116);
                var order = Add(DiagramSymbol.Package, "订单\n订单编号\n创建日期", 390, 171, 166, 116);
                var line = Add(DiagramSymbol.Package, "订单明细\n商品编号\n数量", 680, 171, 166, 116);
                Link(customer, order, "1 对多");
                Link(order, line, "1 对多");
                break;
            }
            case DiagramTemplate.Network:
            {
                var client = Add(person, "工作站", 92, 220);
                var gateway = Add(DiagramSymbol.Server, "接入网关", 301, 206);
                var servers = new[] { Add(DiagramSymbol.Server, "应用节点 A", 516, 88), Add(DiagramSymbol.Server, "应用节点 B", 516, 323) };
                var store = Add(DiagramSymbol.Database, "业务库", 732, 206);
                Link(client, gateway);
                foreach (var server in servers)
                {
                    Link(gateway, server, "", server == servers[0] ? top : bottom, left);
                    Link(server, store, "", right, server == servers[0] ? top : bottom);
                }
                break;
            }
            case DiagramTemplate.FloorPlan:
                Add(DiagramSymbol.Rectangle, "开放办公区", 110, 78, 428, 253);
                Add(DiagramSymbol.Rectangle, "会议室", 538, 78, 244, 177);
                Add(DiagramSymbol.Rectangle, "资料室", 538, 255, 244, 157);
                Add(DiagramSymbol.Rectangle, "接待区", 110, 331, 428, 81);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(template));
        }

        return new(Guid.NewGuid(), name, 940, 516, template == DiagramTemplate.Swimlane ? [lane, layer] : [layer], [.. nodes], [.. lines])
        {
            LastSheetId = nodes.Count,
            Scale = template == DiagramTemplate.FloorPlan ? 50 : 1
        };

        Guid Add(DiagramSymbol kind, string label, double x, double y, double? width = null,
            double? height = null, bool background = false, string? fill = null)
        {
            var master = masters.FirstOrDefault(item => item.Symbol == kind)
                ?? throw new InvalidOperationException("此模板缺少对应的母形状。");
            var shape = new DiagramShape(Guid.NewGuid(), background ? lane.Id : layer.Id, master.Id, x, y, label)
                { SheetId = nodes.Count + 1, Width = width, Height = height, Fill = fill, IsContainer = background && label.Length == 0 };
            nodes.Add(shape);
            return shape.Id;
        }

        void Link(Guid from, Guid to, string label = "", DiagramPort start = right, DiagramPort end = left) =>
            lines.Add(new(Guid.NewGuid(), layer.Id, new(from, start), new(to, end), label));
    }

    private static ImmutableArray<DiagramMaster> Stencils() =>
    [
        new(Guid.NewGuid(), "处理", DiagramSymbol.Process, 128, 54, "#EAF0FF", "#617BC5", "#273E74", "流程图"),
        new(Guid.NewGuid(), "开始或结束", DiagramSymbol.Terminator, 116, 54, "#DDF4ED", "#40967E", "#165948", "流程图"),
        new(Guid.NewGuid(), "判断", DiagramSymbol.Decision, 128, 92, "#FFF1D6", "#D79637", "#774811", "流程图"),
        new(Guid.NewGuid(), "输入输出", DiagramSymbol.Data, 130, 54, "#F1ECFD", "#9473CB", "#543282", "流程图"),
        new(Guid.NewGuid(), "文档", DiagramSymbol.Document, 128, 66, "#F4F1FC", "#9A86C9", "#503977", "流程图"),
        new(Guid.NewGuid(), "数据存储", DiagramSymbol.Database, 120, 82, "#ECF6FC", "#6097BB", "#225779", "流程图"),
        new(Guid.NewGuid(), "矩形", DiagramSymbol.Rectangle, 128, 64, "#F8FAFD", "#9EAEC1", "#324963"),
        new(Guid.NewGuid(), "椭圆", DiagramSymbol.Ellipse, 122, 68, "#EAF6F5", "#66A9A7", "#185B57"),
        new(Guid.NewGuid(), "批注便笺", DiagramSymbol.Note, 135, 87, "#FFF5D6", "#D7AB52", "#6C5116"),
        new(Guid.NewGuid(), "岗位", DiagramSymbol.Person, 128, 54, "#F1EEFF", "#8D7ADB", "#4A378A", "组织与网络"),
        new(Guid.NewGuid(), "服务器", DiagramSymbol.Server, 122, 82, "#EDF2FC", "#728FC6", "#2E487D", "组织与网络"),
        new(Guid.NewGuid(), "类", DiagramSymbol.Package, 138, 102, "#F4F8FB", "#7092A8", "#264E67", "组织与网络")
    ];
}
