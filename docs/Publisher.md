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

默认使用 sRGB。通过 `PdfPressOptions` 可指定矢量纯色的 CMYK 配方或专色策略，出血必须与已排版的模板一致。这里没有设备 ICC 转换、印厂认证或 PDF/X 合规声明。

## 旧版 PUB 迁移

Microsoft Publisher 文件仅作为旧版资料来源。打开 `.pub` 或在模板选择器旁点「导入 PUB」，可在保留当前草稿的情况下查看迁移结果。原文件缩略图和重建页会分开显示。缩略图一般只提供封面参考，可能与最后一次编辑不一致。无法恢复正文或绘图时，缩略图也不会被当作整份出版物导出。

1. 对照页面检查文字顺序、字体、裁剪、插图和分栏，用 `Ctrl+PageUp`、`Ctrl+PageDown` 翻页。部分文件没有封面缩略图。
2. 按 `F6` 切换到核对面板。报告按严重程度、未恢复状态和重建页排列，每组六条。「只看未恢复项」筛掉近似转换提示。已有页码的条目可定位到对应页。遇到「看图」时，先查看未能转换对象的内嵌图，再按下方页码旁的按钮返回重建页。取消筛选后请继续核对其余变化。
3. 在预览里按 `Ctrl+S` 另存完整的文本报告。报告不包含用户正文或源文件路径。接受本次迁移损失后才可导出 PDF，或生成可继续编辑的演示文稿副本。检查完按 `Esc` 返回原草稿。再次导入时需要重新确认。
4. 整页版面无法识别时，正文按存储顺序重排。这可能包含源文档里原先不显示的文字，分享前请逐页核对。固定版面可以识别时，未确认归属的文字、隐藏对象和失去引用的图片会被排除。

| 来源 | 迁移预览 | PDF 与可编辑副本 | 已知限制 |
| --- | --- | --- | --- |
| 主流头 `E8 AC 2C 00` | 读取成品尺寸、页序、部分母版和组合坐标 | 生成固定尺寸页面，母版和可识别组合拆成独立对象 | 自定义轮廓、遮罩、复杂变换和母版关系可能丢失 |
| 主流头 `E8 AC 22 00`，有 Quill 文字 | 按存储顺序重排 | 可确认后输出重排页 | 不恢复原页码、位置、图形或原始版式 |
| 正文、双向相互引用的链接框 | 混排文字按区域适配，允许绕开图片和图注 | 独立文字框，放不下的内容移到末尾附页 | 字号和行距会变化，原样式、超链接、动态字段和续排关系不保留 |
| 带明确正文边界和单元格目录的表格 | 验证分隔位置、行列比例、归属和完整覆盖 | 原生可编辑单元格，保留可识别的矩形合并与单元格内换行 | 字体与边线重新设置，部分文字可能放不下。遇到裁切提示请先用副本调整行高 |
| 有引用的 JPEG、PNG、GIF | 在支持的范围内解码，GIF 取首帧 | 位图，按原框定位 | 不保证裁剪、动画、颜色和效果一致 |
| 支持的 WMF 多边形、折线和复合多边形 | 保留矢量轮廓，生成 PNG 兼容预览 | SVG 和静态预览共同保存 | 操作超出可识别集合会跳过整幅插图，不调用系统元文件播放器 |
| 纯色矩形、椭圆、直线、三角形 | 基本轮廓与颜色 | 独立形状或 SVG | 三角形近似为等腰，水平及垂直直线转成分隔条 |
| 不能转换的表格、特殊对象、嵌入程序 | 提供对象号、页码或流位置。可见对象有有效图片引用时，单独提供内嵌预览 | 无法恢复的项不写入副本 | 缺少独立预览的对象不能单独显示，程序不执行宏、访问外链或激活 OLE |
| 不识别的版本、保护文件、关键结构损坏 | 查看原因和可用的原图，保护文件不读取缩略图 | 阻止输出 | 不尝试解除保护，不修改源文件 |

```csharp
var review = await PublisherSdk.PreviewMigrationAsync(sourcePath, token);
Console.WriteLine(review.GetReport());
if (review.PageCount > 0)
    await review.RenderPreviewAsync(previewStream, page: 1, dpi: 120, token);
if (!review.CanExport || !acceptedByUser) return;

var pdf = await review.RenderPdfAsync(acceptLoss: acceptedByUser, token);
await pdf.SaveAsync(newPdfPath, cancellationToken: token);
await using var session = review.CreateEditableCopy(acceptLoss: acceptedByUser);
await session.SaveCopyAsync(pptxStream, Jalium.Works.Engine.DocumentFormat.Pptx, cancellationToken: token);
```

`acceptedByUser` 由宿主在展示这份报告之后取得。建议检查 `pdf.Report` 中的字体和图像诊断后再保存。`OriginalThumbnail` 可为空，`Omitted` 是未恢复项，`PublicationImportIssue.Preview` 提供可用的独立预览，文本报告不嵌入图片。`Issues` 和 `GetReport()` 包含所有提示。`SaveReportAsync` 只写新的 `.txt`。调用 `PublisherWorkspace.ShowMigration` 可直接展示预先分析的结果。要启用文件选择、报告、PDF 与副本，请为控件设置 `OpenMigration`、`SaveMigrationReport`、`ExportMigrationPdf` 和 `CreateMigrationCopy`。不会写回 `.pub`。

单个源文件上限 64 MB，最多 128 个重建页、1,024 个正文片段和 4,096 个源版面对象。嵌入图片、目录层数和文字排版另有限额。报告记录已解析对象和无法读取的区域，不能枚举损坏目录内的未知对象。

格式核对参考 [Apache POI 的 Quill 流说明](https://github.com/apache/poi/blob/trunk/poi-scratchpad/src/main/java/org/apache/poi/hpbf/model/QuillContents.java)、[libmspub 的 PUB 记录定义](https://github.com/LibreOffice/libmspub/tree/master/src/lib)、[Microsoft 的 OfficeArt 元文件说明](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-odraw/ffdcc2b8-98fd-46b2-921e-6bb6693d05e5)和 [Windows 元文件绘图记录](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-wmf/cb1d4bfe-bfeb-4348-9e51-ba7f06096808)。[本地合成测试](../tests/Jalium.Works.Tests/PublicationMigrationTests.cs)不需要下载样本或安装 Office。可使用 [Apache POI 公开测试集](https://github.com/apache/poi/tree/trunk/test-data/publisher)中的 `SampleBrochure.pub` 和 `SampleNewsletter.pub` 复核多栏和插图，用 `Sample.pub` 复核第二页表格。

## 在 Jalium 中嵌入

宿主合并 `PublisherSdk.CreateTheme()`，在显示 `PublisherWorkspace` 前提供 `OpenDraft`、`SaveDraft`、`CreateCopy` 和 `ExportPdf` 回调。未提供的操作不可用。可以调用 `ShowDraft` 展示内置模板草稿。自定义的 `PublicationTemplate` 使用无窗口 API 排版。替换默认 `ControlTemplate` 时保留 `PART_EditorSurface` 数据上下文根和 `PART_PreviewStage` 预览区域，模板可绑定 `TemplateState`。文件选择、确认、覆盖保护和窗口生命周期由宿主负责。

`F6` 切换内容和预览，`Ctrl+PageUp`、`Ctrl+PageDown` 翻页，`Ctrl+S` 保存草稿。切换会放弃旧内容时，`Esc` 取消。预览异步更新，只有最新草稿对应的结果才能启用导出。
