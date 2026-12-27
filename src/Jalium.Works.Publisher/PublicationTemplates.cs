using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

public static partial class PublisherSdk
{
    public static ImmutableArray<PublicationKind> BuiltIns { get; } =
        [PublicationKind.Flyer, PublicationKind.Booklet, PublicationKind.BusinessCard, PublicationKind.Label, PublicationKind.Envelope];

    public static PublicationTemplate CreateTemplate(PublicationKind kind) => kind switch
    {
        PublicationKind.Flyer => Flyer(),
        PublicationKind.Booklet => Booklet(),
        PublicationKind.BusinessCard => BusinessCard(),
        PublicationKind.Label => Label(),
        PublicationKind.Envelope => Envelope(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), "自定义出版物请直接创建 PublicationTemplate。")
    };

    private const string Midnight = "#102F3A", Pine = "#126962", Mist = "#C4E7D9", Parchment = "#FBF8EF",
        Sea = "#258B80", Flame = "#F37950", Ochre = "#F6C667";
    private const ParagraphAlignment Right = ParagraphAlignment.Right;

    private static PublicationFrame Text(string id, string text, double x, double y, double w, double h,
        double size, string color = Midnight, bool bold = false, ParagraphAlignment alignment = ParagraphAlignment.Left) =>
        new(id, PublicationFrameKind.Text, x, y, w, h)
        { Text = text, PointSize = size, Ink = color, Bold = bold, Alignment = alignment };

    private static PublicationFrame Band(string id, double x, double y, double width, double height, string color) =>
        new(id, PublicationFrameKind.Rectangle, x, y, width, height) { Ink = color };

    private static PublicationFrame Disc(string id, double x, double y, double d, string color) =>
        new(id, PublicationFrameKind.Ellipse, x, y, d, d) { Ink = color };

    private static PublicationTemplate Flyer() => new("海岸展讯", PublicationKind.Flyer, 148, 210,
        [new("主办方", "听潮美术馆"), new("展览名称", "潮汐之间"), new("副标题", "沿岸摄影与声音采集展"),
         new("展期", "04.18 — 06.30"), new("地点", "南岸馆  ·  二层展厅"), new("开放时间", "周二至周日   10:00 — 18:00")],
        [new("展讯", [
            Disc("日轮", 79, 18, 59, Flame),
            Disc("日轮内圈", 85, 24, 47, Ochre),
            Band("海平面", -3, 52, 154, 55, Sea),
            Band("远海", -3, 57, 154, 1, Mist),
            Band("波光一", 84, 54, 48, .6, Ochre),
            Band("波光二", 91, 59, 34, 1, Ochre),
            Band("波光三", 98, 63, 24, .6, Ochre),
            Disc("山一", 1, 60, 73, Pine),
            Disc("山二", 47, 75, 75, Pine),
            Disc("山三", 97, 70, 51, Midnight),
            Band("海岸", -3, 92, 154, 121, Midnight),
            Text("馆名", "{{主办方}}", 11, 10, 73, 11, 12, Midnight, true),
            Text("栏目", "COASTAL\nEXHIBITION", 11, 29, 74, 20, 14, Midnight, true),
            Text("展览标题", "{{展览名称}}", 11, 103, 128, 24, 36, Parchment, true),
            Text("说明", "{{副标题}}", 12, 129, 124, 17, 14, Mist),
            Band("日期线", 12, 151, 124, .42, Sea),
            Text("展览日期", "{{展期}}", 12, 156, 124, 17, 25, Ochre, true),
            Text("展馆位置", "{{地点}}", 12, 178, 124, 10, 12, Parchment, true),
            Text("时间", "{{开放时间}}", 12, 191, 124, 10, 10, Mist)
        ])]) { Paper = Mist };

    private static PublicationTemplate BusinessCard() => new("潮间名片", PublicationKind.BusinessCard, 90, 54,
        [new("姓名", "周聿"), new("职务", "视觉设计师"), new("机构", "潮间设计事务所"),
         new("邮箱", "yu@example.com"), new("联系地址", "南岸路 18 号  ·  A 座")],
        [new("正面", [
            Band("品牌栏", 64, -3, 29, 60, Midnight),
            Disc("外环", 68, 6, 18, Mist), Disc("留白", 70, 8, 14, Midnight),
            Disc("橙日", 72, 10, 10, Flame), Band("水平线", 67, 16, 20, 1.5, Midnight),
            Text("姓名", "{{姓名}}", 6, 6, 55, 11, 18, Midnight, true),
            Text("职位", "{{职务}}", 6, 18, 53, 7, 9.5, Pine),
            Band("名片线", 6, 28, 52, .3, Pine),
            Text("机构", "{{机构}}", 6, 31, 53, 6, 9, Midnight, true),
            Text("电子邮件", "{{邮箱}}", 6, 38, 54, 6, 8.5),
            Text("地址", "{{联系地址}}", 6, 44, 54, 7, 8.5),
            Text("英文标", "TIDE\nSTUDIO", 68, 37, 21, 13, 9, Mist, true)
        ])]) { Paper = Parchment };

    private static PublicationTemplate Label() => new("山间茶签", PublicationKind.Label, 76, 50,
        [new("茶名", "春山白茶"), new("产地", "福建  ·  福鼎"), new("净含量", "50 g"), new("批次", "000178")],
        [new("标签", [
            Band("腰封", -3, -3, 14, 56, Pine),
            Disc("茶印", 3, 5, 5, Ochre),
            Text("栏目", "MOUNTAIN   /   TEA", 16, 5, 56, 6, 8.5, Pine, true),
            Text("茶品名", "{{茶名}}", 16, 13, 56, 13, 19, Midnight, true),
            Text("原产地", "{{产地}}", 16, 27, 55, 8, 10),
            Band("批次线", 16, 36, 54, .3, Pine),
            Text("批次号", "LOT   {{批次}}", 16, 39, 33, 8, 8, Pine, true),
            Text("净重", "{{净含量}}", 49, 39, 21, 8, 8.5, Midnight, true, Right)
        ])]) { Paper = "#EFF1DF" };

    private static PublicationTemplate Envelope() => new("展览邀请信封", PublicationKind.Envelope, 220, 110,
        [new("收件人", "周聿"), new("邮编", "200000"), new("收件地址", "南岸路 18 号 A 座\n潮间设计事务所"),
         new("寄件方", "听潮美术馆"), new("寄件地址", "滨海大道 27 号")],
        [new("信封正面", [
            Disc("馆标底", 12, 12, 12, Pine), Disc("馆标日", 15, 15, 6, Ochre),
            Text("寄件人", "{{寄件方}}", 28, 12, 112, 10, 13, Midnight, true),
            Text("寄件地址", "{{寄件地址}}", 28, 23, 116, 12, 9.5, Pine),
            Text("邮编", "{{邮编}}", 83, 39, 110, 9, 12, Pine, true),
            Text("地址", "{{收件地址}}", 83, 51, 122, 26, 14),
            Text("称谓", "{{收件人}}   收", 83, 80, 120, 15, 17, Midnight, true),
            Band("底线", -3, 106, 226, 7, Pine)
        ])]) { Paper = Parchment };

    private static PublicationTemplate Booklet() => new("沿岸导览册", PublicationKind.Booklet, 105, 148,
        [new("机构", "听潮美术馆"), new("册名", "海岸线手记"), new("读者", "周聿"),
         new("导言", "涨潮的清晨，海水把远方的声音送到沙滩。我们带着相机和录音机，从北侧的旧灯塔出发，沿海岸向南行走。\n\n第一间展厅记录岸边的日常。渔网在风里晾干，修船的木槌声和脚步声越来越近。\n\n走进第二间展厅，戴上耳机，听一场雨落在码头。你会听到木船靠岸时，缆绳在湿漉漉的木桩上拉紧的声音。\n\n转过走廊，海岸的另一面藏在小幅照片里。白墙上的盐渍、旧船票上的字迹，都在记录人与大海相处的时间。\n\n最后，在靠窗的长椅上坐一会儿。窗外的江水正流向大海，今天的故事也从这里开始。"),
         new("路线", "南岸馆二层   /   从东侧入口进入"), new("展期", "04.18 — 06.30")],
        [
            new("封面", [
                Band("封面底", -3, 22, 111, 105, Midnight),
                Disc("封面圆", 26, 32, 53, Flame), Band("封面海", -3, 64, 111, 15, Sea),
                Band("封面浪", 32, 69, 41, .45, Ochre),
                Text("主标题", "{{册名}}", 9, 88, 88, 17, 24, Parchment, true),
                Text("读者", "赠予  {{读者}}", 9, 109, 88, 12, 12, Mist)
            ]),
            new("导读", [
                Text("章节一", "01    沿着海岸走", 9, 24, 88, 15, 18, Midnight, true),
                Text("开篇", "{{导言}}", 9, 43, 87, 59, 12) with { NextFrame = "续篇" },
                Text("页二", "02", 9, 112, 15, 8, 10, Parchment, true)
            ]),
            new("续页", [
                Text("续篇", "", 9, 25, 87, 64, 12),
                Text("参观路线", "{{路线}}", 9, 91, 87, 13, 10, Pine, true),
                Text("页三", "03", 81, 112, 15, 8, 10, Parchment, true, Right)
            ]),
            new("封底", [
                Disc("封底标", 35, 37, 35, Sea), Disc("日落", 42, 44, 21, Ochre),
                Band("馆标浪", 33, 54, 39, 2, Parchment),
                Text("展期", "{{展期}}", 9, 87, 87, 16, 18, Midnight, true, ParagraphAlignment.Center),
                Text("引语", "下次潮来，再见。", 9, 108, 87, 12, 12, Pine, false, ParagraphAlignment.Center)
            ])
        ])
    {
        Paper = Parchment,
        Master = [
            Text("刊眉", "{{机构}}", 9, 8, 60, 9, 10, Pine, true),
            Text("编号", "VOL. 01", 71, 8, 25, 9, 9, Pine, true, Right),
            Band("页脚线", 9, 130, 87, .25, Pine),
            Text("刊脚", "COASTAL   /   FIELD NOTES", 9, 134, 87, 8, 8.5, Midnight, true)
        ],
        Spreads = [new(2, Band("跨页海面", -3, 106, 216, 18, Sea)), new(2, Band("跨页波光", 45, 114, 123, .65, Ochre))]
    };
}
