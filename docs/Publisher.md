# 出版物与可变数据输出

`Jalium.Works.Publisher` 的无窗口入口为 `PublisherSdk`。模板、名单和排版结果是独立的不可变对象。同一份 `PublicationProof` 提供页码映射、文字续排位置和校对提示，也能生成可编辑文档及带报告的 PDF。打印前务必检查成品尺寸和字体。

## 从名单生成标签

```csharp
using Jalium.Works.Publisher;

var draft = PublicationDraft.Create(PublicationKind.Label) with
{
    Mode = PublicationDataMode.CommaSeparated,
    CropMarks = true,
    List = "批次,茶名,净含量,产地\n00051,春茶,120 g,杭州\n00052,秋茶,80 g,武夷山"
};
var proof = draft.Compose(token);
foreach (var item in proof.Issues)
    Console.WriteLine($"{item.Code}   {item.Message}");
if (!proof.CanExport) return;

var press = await proof.RenderPressPdfAsync(token: token);
foreach (var page in press.Report.Pages)
    Console.WriteLine($"{page.Number}   {page.TrimWidth * 25.4 / 72:F1} mm");
foreach (var item in press.Report.Notices)
    Console.WriteLine(item.Message);
// 在宿主确认报告和目标路径后保存已经检查过的字节。默认不覆盖已有文件。
await press.SaveAsync(outputPath, cancellationToken: token);

await using var copy = proof.CreateEditableCopy();
await copy.SaveCopyAsync(pptxStream, Jalium.Works.Engine.DocumentFormat.Pptx, cancellationToken: token);
```

`token` 由宿主传入，`outputPath` 指向 PDF，`pptxStream` 是可写流。[可运行示例](../samples/Jalium.Works.Sdk.Headless/PublisherExample.cs)也会重开可编辑副本。原始模板始终保留占位符。

| 模板 | 成品，毫米 | 每份页数 | 字段 |
| --- | --- | --- | --- |
| `Flyer` | 148 × 210 | 1 | 主办方、展览名称、副标题、展期、地点、开放时间 |
| `Booklet` | 105 × 148 | 4 | 机构、册名、读者、导言、路线、展期 |
| `BusinessCard` | 90 × 54 | 1 | 姓名、职务、机构、邮箱、联系地址 |
| `Label` | 76 × 50 | 1 | 茶名、产地、净含量、批次 |
| `Envelope` | 220 × 110 | 1 | 收件人、邮编、收件地址、寄件方、寄件地址 |

使用 `PublisherSdk.ReadRecords` 读取逗号、制表符或分号分隔的文本。第一行按列名精确匹配，修剪列名首尾空白，保留字段值的前导零、引号内换行和公式样式文本。数据中的 `{{姓名}}` 保持原文，不会再次替换。重复或空列名、缺列、多列、空记录和未闭合引号会报错。每批最多 500 份、500 页、64 列、30,000 个版面对象，名单最多 1,048,576 个字符。批量模式缺少必填字段时不会借用示例或上一行的值。

`PublicationDraft` 适用于内置模板。用 `SerializeDraft`、`ReadDraft` 处理内存数据，用 `SaveDraftAsync`、`OpenDraftAsync` 处理 `.jpub` 文件。只在可信目录保存草稿，未用于排版的列也会保存在明文名单里。文件最大 8 MB。导出 PDF 和可编辑副本仅采用排版结果。

## 自定义模板与链接正文

```csharp
using Jalium.Works.Publisher;

var first = new PublicationFrame("正文甲", PublicationFrameKind.Text, 12, 24, 81, 45)
    { Text = "{{导言}}", PointSize = 12, NextFrame = "正文乙" };
var rest = new PublicationFrame("正文乙", PublicationFrameKind.Text, 12, 24, 81, 85)
    { PointSize = 12 };
var title = new PublicationFrame("刊眉", PublicationFrameKind.Text, 12, 8, 81, 10)
    { Text = "沿岸导读", PointSize = 11, Ink = "#126962", Bold = true };

var layout = new PublicationTemplate("沿岸导读", PublicationKind.Custom, 105, 148,
    [new("导言", "从北岸的旧灯塔出发，沿海岸向南行走。")],
    [new("导读", [first]), new("续页", [rest])])
{
    Master = [title],
    Spreads = [new(1, new("跨页色带", PublicationFrameKind.Rectangle, -3, 128, 216, 10)
        { Ink = "#126962" })]
};
var proof = PublisherSdk.Compose(layout, [PublisherSdk.SampleRecord(layout)], token);
foreach (var run in proof.TextRuns)
    Console.WriteLine($"{run.PageNumber}   {run.FrameId}   {run.Start} + {run.Length}");
```

- 坐标原点是成品左上角，横纵向单位为毫米，字号为磅。负坐标允许图形伸进出血区域。文字框进入出血区会提示。各页共享相同成品尺寸。
- 母版先绘制，再绘制跨页对象，最后按各页声明顺序放置正文与图形。跨页矩形或图片要求横跨两个相邻页面，输出时在两侧分别裁切并保留出血。图片须通过 `RasterAsset.Read` 或 `OpenAsync` 显式提供，放进 `Images` 并用 `AssetId` 引用。缺图、无法解码和替代文字缺失分别报告。
- 续排框须按顺序声明，后续框留空，不能环接或让两段正文汇入同一框。续排位置按 UTF-16 偏移记录，换框避开组合字符内部。末框溢出时保留完整内容供核对，阻止生成成品。只有 `CanExport` 为真才可继续。
- `Pages` 的页码、记录号、模板页码从 1 开始。每条记录的所有页面排完后再开始下一条。缺少必填字段时，`PUB-FIELD` 会标出该列在该份中首次出现的页码和框名，未放置的字段只给出记录号。作品按阅读顺序生成，暂不负责骑马订拼版或标签纸多联拼版。编辑副本中的母版、跨页与链接框成为可独立编辑的静态对象，修改名单后须重新合并。

## 印前检查

每边默认 3 毫米出血，开启裁切标记至少需要 3 毫米。页面背景覆盖出血，图形需自行延伸。成品框与纸张尺寸会写入报告。图片按放置尺寸估算分辨率，低于 300 ppi 提示。检查 `press.Report.Fonts`、`MissingCodePoints`、`LowestImageDpi`、`Notices` 和 `FontManifestComplete` 了解真实输出。桌面遇到缺字会拦截保存。

默认使用 sRGB。通过 `PdfPressOptions` 可指定矢量纯色的 CMYK 配方或专色策略，出血必须与已排版的模板一致。这里没有设备 ICC 转换、印厂认证或 PDF/X 合规声明。当前不支持 Microsoft Publisher 二进制 `.pub` 的打开、转换与回写。

## 在 Jalium 中嵌入

宿主合并 `PublisherSdk.CreateTheme()`，在显示 `PublisherWorkspace` 前提供 `OpenDraft`、`SaveDraft`、`CreateCopy` 和 `ExportPdf` 回调。未提供的操作不可用。可以调用 `ShowDraft` 展示内置模板草稿。自定义的 `PublicationTemplate` 使用无窗口 API 排版。替换默认 `ControlTemplate` 时保留 `PART_EditorSurface` 数据上下文根和 `PART_PreviewStage` 预览区域，模板可绑定 `TemplateState`。文件选择、确认、覆盖保护和窗口生命周期由宿主负责。

`F6` 切换内容和预览，`Ctrl+PageUp`、`Ctrl+PageDown` 翻页，`Ctrl+S` 保存草稿。切换会放弃旧内容时，`Esc` 取消。预览异步更新，只有最新草稿对应的结果才能启用导出。
