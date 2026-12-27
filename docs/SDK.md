# Jalium Works SDK 接入指南

## 包与版本

| 产品包 | 无界面入口 | Windows 控件 | 默认主题 |
| --- | --- | --- | --- |
| `Jalium.Works.Word` | `WordSdk` | `WordEditor` | `Themes/Word.jalxaml` |
| `Jalium.Works.Excel` | `ExcelSdk` | `ExcelEditor` | `Themes/Excel.jalxaml` |
| `Jalium.Works.PowerPoint` | `PowerPointSdk` | `PowerPointEditor` | `Themes/PowerPoint.jalxaml` |
| `Jalium.Works.Pdf` | `PdfSdk` | `PdfReader` | `Themes/Pdf.jalxaml` |
| `Jalium.Works.Notes` | `NotesSdk` | `NotesWorkspace` | `Themes/Notes.jalxaml` |
| `Jalium.Works.Project` | `ProjectSdk` | `ProjectWorkspace` | `Themes/Project.jalxaml` |
| `Jalium.Works.Visio` | `VisioSdk` | `VisioWorkspace` | `Themes/Visio.jalxaml` |
| `Jalium.Works.Publisher` | `PublisherSdk` | `PublisherWorkspace` | `Themes/Publisher.jalxaml` |
| `Jalium.Works.Mail` | `MailSdk`、`CalendarSdk`、`ContactsSdk`、`TasksSdk` | `MailWorkspace`、`CalendarWorkspace`、`CalendarMeetingPlanner`、`CalendarReminderCenter`、`ContactsWorkspace`、`TasksWorkspace`、`TaskReminderCenter` | `Themes/Mail.jalxaml`、`Themes/Calendar.jalxaml`、`Themes/Contacts.jalxaml`、`Themes/Tasks.jalxaml` |

各产品包都提供 `net10.0` 和 `net10.0-windows10.0.19041.0` 目标。Windows 目标内嵌该产品的 Jalium 控件和默认模板。宿主按需添加单个产品包，NuGet 解析所选目标用到的依赖。`Jalium.Works.Sdk`、`Jalium.Works.Engine` 和 `Jalium.Works.Output` 分别提供会话和通用宿主基础设施、办公文档模型及输出。Word 表格和 Excel 共用网格基元。跨格式工具可直接使用 `WorksSdk`。

SDK 包版本为 `0.39.0`，文档接口契约号为 `WorksSdk.ProtocolVersion == 1`。桌面控件使用 Jalium.UI `26.11.1`。Word、Excel、PowerPoint 和 PDF 的会话入口检查对应的文档类型，类型不匹配时返回 `DOCUMENT_KIND_MISMATCH`。

## Native AOT 宿主

无窗口宿主可通过 `PublishAot` 发布。命令摘要、JWORK、恢复记录与 HTTP 契约使用生成的 JSON 元数据。桌面宿主可同时设置 `UseJaliumNativeAot`，链接 Jalium 原生归档。替换控件模板时，如果宿主添加了自己的字符串路径绑定，应保留这些路径访问的公开属性。[发布配置和示例](Aot.md)

## 文件格式与会话来源

用 `WorksSdk.OpenAsync` 或 `OpenProtectedAsync` 打开输入流时，`WorksOpenOptions.MaximumBytes` 限制从当前位置开始读取的源文件字节数，可设为 1 至 96 MiB。恰好达到上限的文件仍可打开。为了区分文件结束和超限，读取器最多再读取 1 字节。超限后以 `RESOURCE_LIMIT` 结束。取消读取会抛出 `OperationCanceledException`。输入流由调用方管理，SDK 不会关闭或回绕它。

如果多个文档共用一条网络流，宿主应先按协议把每份文档切成独立的有界流，防止预读下一个文档的内容。这个参数只约束输入大小，解包、字体和页面渲染各有自己的预算。

`WorksSession.SourceInfo` 返回当前文件名、本机路径、识别到的格式与会话的只读状态。流式打开时，文件名来自 `WorksOpenOptions.FileNameHint`，本机路径为空。工作区会在会话信息之外显示组织空间、共享链接和离线来源。SDK 宿主可为自己的远程来源提供相应说明。

```csharp
await using var session = await WorksSdk.OpenAsync(input, new WorksOpenOptions("预算.xlsx", ReadOnly: true), token);
var source = session.SourceInfo;
if (source.ExtensionMismatch)
    Console.WriteLine($"文件扩展名与实际格式 {source.Format} 不一致。");
```

Office 包、JWORK、RTF 和 PDF 使用内容识别。纯文本以及 CSV、TSV 按名称区分。保存到绑定路径或另存后，来源信息反映当前会话绑定的文件。仅写出流式副本时，会话绑定保持原样。可在 [跨格式与只读示例](../samples/Jalium.Works.Sdk.Headless/FileSourceExample.cs) 中重现后缀与实际格式不一致的情况。

## 文档模板库

`WorksTemplateLibrary` 可在无窗口宿主中列举系统、个人和组织模板。每个 `WorksTemplateId` 包含来源、标题、文档类型及正整数版本。个人和组织目录都使用 JWORK 文件，名称遵循 `标题.word.v1.jwork`、`标题.excel.v2.jwork` 或 `标题.powerpoint.v3.jwork`。同组版本由新到旧排列。只枚举目录顶层的规范文件名，打开时按文件签名、原生模式、文档结构与声明类型复核内容。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

var library = new WorksTemplateLibrary(personalFolder, organizationFolder);
var versions = await library.ListAsync(WorksTemplateScope.Organization, token);
var id = versions.First(v => v.Title == "项目周报" && v.Kind == DocumentKind.Text);
var template = await library.OpenAsync(id, token);
var values = new Dictionary<string, string> { ["客户"] = "北岸" };
using var preview = new MemoryStream();
await template.RenderCoverAsync(preview, values, token);
await using var copy = template.Create(values);
```

`OpenAsync` 固定所选版本的内容。后续 `Create` 无需再次读取源文件，每次均返回新的文档标识、空的撤销记录以及无保存路径的第 0 版会话。缺少必填字段、存在未知字段或值超出限制时，创建会抛出 `ArgumentException`。`RenderCoverAsync` 把首页写成 72 DPI PNG，预览中未填写的字段使用默认值或字段名。可通过 `Fields` 查看字段名、默认值和出现次数，通过 `Resources` 查看显式字体、嵌入字形文件及图片、媒体、图形和外部工作簿数量。预览不安装字体，也不主动更新外部工作簿。

### 字段规则

用 `{{客户}}` 标记必填位置，用 `{{客户|北岸}}` 指定同名字段的默认值。名称区分大小写，可含字母、汉字、数字、点、空格、下划线和短横线，最长 64 个字符。一个模板最多包含 32 个字段和 4096 个位置，每段文字最多 64 处。值为 1 至 1024 个字符的单行文本。重复字段共用同一值，冲突的默认值会阻止发布。填入的值按字面使用，不递归展开。

| 编辑器 | 字段位置 |
| --- | --- |
| Word | 正文段落、表格单元格。允许字段跨同段内的不同格式片段，依照引擎规则检查受保护的锚点 |
| Excel | 工作表的非公式单元格。输入以等号开头时仍写成文本。现有公式保持不变 |
| PowerPoint | 幻灯片对象文字、表格单元格和备注 |

### 发布和部署

调用 `await library.PublishAsync(source, "项目周报", 1, token)` 将当前 `WorksSession` 的内容存为个人版本。调用者传入目标版本号，桌面使用同名同类型最大版本号加一。旧版本保留，目标文件已存在时不会覆盖。源会话的路径和保存状态保持原样。受打开密码保护、只读、含 VBA 或限制编辑的文字和演示文档无法直接发布。若转为 JWORK 需要确认损失，先审阅差异并保存兼容副本。

管理员可将审核过的版本文件从发布目录复制到共享目录，并通过文件系统权限限制写入。桌面可在「模板 → 组织」连接本地或已挂载的完整路径。设置 `JALIUM_WORKS_ORGANIZATION_TEMPLATES` 后优先使用该目录，用户无法在模板页更改它。SDK 的 `organizationFolder` 参数独立于桌面设置。组织目录没有自动同步或在线审批功能。

[可运行示例](../samples/Jalium.Works.Sdk.Headless/DocumentTemplateExample.cs) 发布周报，填写两份不同的客户名称，修改第一份后再次从目录创建第三份以核对隔离。

## Office 文件打开密码

`WordSdk`、`ExcelSdk`、`PowerPointSdk` 和通用 `WorksSdk` 都提供 `OpenProtectedAsync` 的路径和流重载。支持采用 AES-CBC 和 SHA-1、SHA-256、SHA-384 或 SHA-512 的 Office Agile 密码文件。会话用 `IsPasswordProtected` 表示文件保护状态。

```csharp
await using var workbook = await ExcelSdk.OpenProtectedAsync(path, openingPassword, cancellationToken);
await workbook.SaveAsync(path, cancellationToken: cancellationToken);
await workbook.SaveProtectedAsync(path, replacementPassword, cancellationToken: cancellationToken);
```

普通保存沿用当前打开密码。用 `SaveProtectedAsync` 首次设置或更改密码，新写的加密封装使用 AES-256 和 SHA-512。`SaveProtectedCopyAsync` 为流生成独立的加密副本。模板会话可以交给各产品的 `CreateFromTemplate`，新文档继承模板的保护。

缺少密码、密码错误和密文完整性检查失败分别返回 `OFFICE_PASSWORD_REQUIRED`、`OFFICE_PASSWORD_INCORRECT` 和 `OFFICE_ENCRYPTION_INTEGRITY`。明文输出需要确认 `OFFICE-ENCRYPTION-REMOVED`。当前支持范围为 Office Open XML 的 Agile 密码加密，旧版二进制 Office、Standard 加密和证书加密仍待支持。 [Microsoft Office 加密规范](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-offcrypto/)

## 编辑器视图

图形宿主可以调用编辑器的 `CaptureViewState()`，将返回的产品视图对象保存到自己的设置。在新编辑器绑定 `SdkSession` 后调用 `RestoreViewState(state)`。缩放以 1 表示 100%，页码和幻灯片序号从 1 开始。滚动位置使用捕获时缩放比例下的设备无关像素。

| 控件 | 视图对象 | 可恢复的位置 |
| --- | --- | --- |
| `WordEditor` | `WordViewState` | 正文滚动位置、段落内光标、分页模式、当前页、适应宽度和阅读主题 |
| `ExcelEditor` | `ExcelViewState` | 活动工作表、工作表组、单元格选区、滚动位置和阅读主题 |
| `PowerPointEditor` | `PowerPointViewState` | 编辑中的幻灯片和阅读主题，优先按幻灯片标识恢复 |
| `PdfReader` | `PdfViewState` | 当前页、页内位置及手动、适宽或整页模式，受保护文件在授权后定位 |

Word 默认模板通过 `PART_TextScroll` 恢复正文滚动位置，`PART_PageView` 提供分页位置。PDF 使用 `PART_PdfScroll`。宿主采用 Native AOT 时，可在自己的 JSON 源生成上下文中登记用到的视图类型。桌面应用把这些数据写进本机工作区设置，重启时按文件或恢复副本加载。

嵌入宿主可将 `WordEditor`、`ExcelEditor` 或 `PowerPointEditor` 的 `IsReadingView` 设为 `true`。默认 Lookless Control 模板会收起主要编辑命令并保留阅读导航。宿主控制窗口全屏、退出快捷键和偏好的保存时机。

在 Word 分页视图中，`WordEditor.FitPageWidth` 让页面适应阅读区域，`Zoom` 保存手动缩放倍率。`DisplayedZoom` 返回当前显示的倍率，`DisplayedZoomChanged` 在倍率变化时触发。`WordViewState.PageViewZoom` 记录页内滚动位置的捕获倍率，恢复时可按新视口重新定位。分页控件使用 `PART_PageScroll` 的可见宽度，如果模板提供 `PART_PagePaper` 边框，还会计入它的外边距、边框及内边距。

嵌入宿主可设置 `WordEditor.ReadingTheme`、`ExcelEditor.ReadingTheme` 和 `PowerPointEditor.ReadingTheme`，接受 `DocumentReadingTheme.Original`、`Dark` 和 `HighContrast`。默认模板在连续正文、分页、工作表及幻灯片画布提供对应选择器。三个视图状态通过 `ReadingTheme` 一同保存主题，旧版数据按原色恢复。正式放映、页面渲染、打印和导出接口读取文档原色。

无窗口宿主可用 `WordPagePreview.GetFitWidthZoom(pageNumber, availableWidth)` 计算适应宽度的倍率。可用宽度采用设备无关像素，传给该方法前先扣除宿主保留的留白。用返回值调用 `RenderPageAsync` 可获得对应的位图与逐页文字坐标。

`PdfReader.ZoomMode` 接受 `Manual`、`FitWidth` 和 `FitPage`。适宽使用 `PART_PdfScroll` 的可见宽度，整页同时计入可见高度。模板可通过 `PART_PdfPaper` 边框预留页边距。读取 `DisplayedZoom` 或订阅 `DisplayedZoomChanged` 可显示实际倍率，`Zoom` 保留手动倍率。恢复 `PdfViewState` 时会结合 `PageViewZoom` 在新视口定位，旧版视图数据按手动倍率恢复。阅读倍率仅作用于阅读位图，打印和导出使用 PDF 的实际裁剪尺寸。

宿主可将 `PdfReader.ReadingTheme` 设置为 `PdfReadingTheme.Original`、`Dark` 或 `HighContrast`。`PdfViewState.ReadingTheme` 与页码和视图位置一并恢复，旧版状态按原色读取。暗色调整预览的亮度并保留彩色内容的色相，高对比增强页面灰阶的明暗差异。打印、打印预览与导出沿用 PDF 原色，主题切换也保留会话修订和原始 PDF 数据。

## 窗口绘制与恢复

图形版 `Jalium.Works.Sdk` 提供 `Jalium.Works.Sdk.UI.WorksDisplayMonitor`。在窗口所属的 UI 线程上为每个窗口创建一个实例。窗口关闭时它自动解除订阅。如果提前移除宿主内容，调用 `Dispose()`。无窗口版可使用事件数据类型 `WorksDisplayIncident`。

```csharp
using Jalium.UI;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

static WorksDisplayMonitor Watch(Window window, Action queueDraftSave)
{
    var monitor = new WorksDisplayMonitor(window);
    monitor.Changed += change =>
    {
        if (change.NeedsCheckpoint) queueDraftSave();
    };
    return monitor;
}
```

从 `Backend`、`Scale` 读取当前状态，调用 `Refresh()` 请求重新布局和绘制。事件在窗口线程上送达。宿主可以将该窗口的草稿保存请求放进自己的异步队列，执行时复核文档归属、只读状态和保存策略。保留原有会话与控件实例，原生绘制资源的释放与重建由 Jalium 负责。

| 事件 | 建议处理 |
| --- | --- |
| `Started`、`ScaleChanged`、`ManualRefresh` | 更新缩放和绘制方式。保持文档逻辑尺寸。 |
| `TargetRecreated`、`BackendChanged` | 刷新宿主缓存，请求保存草稿。仅凭绘制目标变化无法确定故障原因。 |
| `DeviceRecovered`、`SoftwareFallback` | 显示重建或降级提示，读取 `Before` 和 `After` 确认绘制方式。用 `DeviceLossReported` 区分框架明确报告的设备丢失。 |
| `Unavailable`、`Restored` | 在持续不可用时记录故障和保存草稿，恢复时重新绘制。 |

窗口最小化时暂停检查。显示恢复记录由桌面宿主保管，嵌入应用自行决定保留策略。事件中只有时间、状态、绘制方式、缩放和设备丢失标志。

## 出版物与批量合并

`PublisherSdk` 支持内置的宣传页、四页册、名片、标签与信封，也可以用 `PublicationTemplate` 定义纸张、母版、正文框与跨页图形。`PublicationDraft.Compose` 生成可以按页、按记录核对的快照，解决 `Issues` 中的错误后，调用 `CreateEditableCopy()` 或 `RenderPressPdfAsync()`。`.jpub` 草稿包含完整明文名单，分享时请选用核对过的导出文件。

对于已有 `.pub`，调用 `PublisherSdk.PreviewMigration(bytes)` 或 `PreviewMigrationAsync(path, token)`。`OriginalThumbnail` 为原文件中的缩略图，`RenderPreviewAsync` 展示重建页。请在 `CanExport` 为真并核对 `Issues` 后，显式传递接受损失的决定给 `CreateEditableCopy` 或 `RenderPdfAsync`。顺序重排可能包含隐藏文字，无法写回 `.pub`。参见[迁移能力表与示例](Publisher.md#旧版-pub-迁移)。

在 Jalium 中合并 `PublisherSdk.CreateTheme()`，为 `PublisherWorkspace` 提供打开、保存、导出和创建副本回调。参见[版面定义、字段替换、容量限制和印前检查](Publisher.md)。

## 图示与连接布局

`Jalium.Works.Visio` 提供不可变图示模型、路由、自动布局、检查、数值计算和矢量输出。在图形宿主合并 `VisioSdk.CreateTheme()`，为 `VisioWorkspace` 指定 `StoragePath` 即可使用默认编辑器。模板内的 `PART_EditorSurface` 使用控件的 `TemplateState`，宿主仍可设置外部数据上下文。`PART_DrawingViewport`、`PART_DrawingPage` 和 `PART_Label` 分别承担视口、坐标转换和文字编辑。`SelectionId`、`CurrentPageId`、`IsSaving` 和 `HasUnappliedChanges` 可用于协调宿主导航。

```csharp
using Jalium.Works.Visio;

var session = VisioSdk.FromDocument(VisioSdk.Create("采购", DiagramTemplate.Flowchart));
var draft = session.Current;
var page = draft.Pages[0];
var step = page.Shapes.Single(shape => shape.Label == "核对预算");
var update = step with
{
    Fields = [new("数量", "6")],
    WidthFormula = "=Prop.数量 * 20"
};
var edited = await session.ApplyAsync(VisioSdk.WithShape(draft, page.Id, update));
var scene = VisioSdk.GetScene(edited, page.Id);
var warnings = VisioSdk.Inspect(edited, page.Id);
var svg = VisioSdk.RenderSvg(edited, page.Id);
var pdf = await VisioSdk.RenderPdfAsync(edited);
```

`OpenOrCreateAsync` 在首次更改时写入本地文件，`OpenAsync` 只打开已有文件。每次 `ApplyAsync` 提交一个草稿，自动重算后检查图层锁和修订。磁盘内容不符时停止写入。`UndoAsync` 和 `RedoAsync` 接收预期修订号。`SaveCopyAsync`、`ExportSvgAsync`、`ExportPdfAsync` 默认拒绝覆盖现有文件。[无窗口完整示例](../samples/Jalium.Works.Sdk.Headless/VisioDrawingExample.cs)

- 图形坐标从纸面左上角起算，单位为磅。`Scale` 是实际尺寸与绘图尺寸的比值，`Paper` 控制打印纸张和边距。实例仅覆盖显式指定的母形状属性。修改母形状或公式将影响锁定图层时，整个编辑会被拒绝。
- 连接保存起终点、方向和用户指定的折点。`GetScene` 为可见对象生成正交路径和跳线。密集路径耗尽搜索预算时返回问题编号。`PlanLayout` 在布局失败时返回原文档及原因，在 `CanApply` 为真时可提交 `Draft`。`Align` 按选择顺序使用首个形状作参照。
- `Recalculate` 返回发生变化的单元格、引用关系、诊断和草稿。支持 `Width`、`Height`、`Prop.字段`、`Prop.字段.Value` 和页内 `Sheet.编号!Prop.字段`，可用加减乘除、幂、括号、`ABS`、`MIN`、`MAX`、`SQRT`、`ROUND` 和 `pt`、`mm`、`cm`、`in` 单位。字段值按固定区域格式解析。未知函数、循环引用、除零、越界及失效引用保留原公式和缓存。此子集参考 [ShapeSheet 单元格引用](https://learn.microsoft.com/en-us/office/client-developer/visio/about-cell-references) 和 [形状数据值](https://learn.microsoft.com/en-us/office/client-developer/visio/value-cell-shape-data-section)。
- `.jdiagram` 是原生可编辑格式，上限 16 MiB。SVG 和 PDF 复用印刷场景，输出可见且允许打印的对象，保留图形和文字。母形状、公式、图层与编辑历史不会随静态输出迁移。VSD、VSDX、VSDM 的原格式回写尚未支持。

### 绑定数据与更新配色

`DiagramTable.ReadAsync` 从 UTF-8 CSV 或 TSV 读取快照，默认用首列作行标识。也可用 `FromRows` 绑定宿主传入的记录。列名不能重复，行标识需唯一。下例接着上面的图示会话，为第一个形状关联一个新的字段。

```csharp
var data = DiagramTable.Parse("采购.csv", "单号,达标率\n采购-001,71\n采购-002,92");
var item = session.Current.Pages[0].Shapes[0];
var linked = VisioSdk.BindField(session.Current, page.Id, item.Id, "达标率",
    data, "采购-002", "达标率", DateTimeOffset.UtcNow);
var colored = linked.Pages[0].Shapes[0] with { Indicator = new DiagramIndicator("达标率", 60, 90) };
await session.ApplyAsync(VisioSdk.WithShape(linked, page.Id, colored));

var fresh = DiagramTable.Parse("采购.csv", "单号,达标率\n采购-002,88");
var refresh = VisioSdk.RefreshData(session.Current, data.Source, fresh, DateTimeOffset.UtcNow);
await session.ApplyAsync(refresh.Draft);
```

`RefreshData` 按来源名称、标识列、行标识和值列匹配。刷新作用于所有页面上的同源字段，调用方应确认数据源身份。文件名相同的两个来源需要在宿主中分别命名。文件路径不会写入图示，打开图示不会自动访问源表格。缺失行、列或不可用的来源会保留上次的值与 UTC 时间。在 `Issues` 查看失败原因和跳过的锁定对象。`UnlinkField` 解除关联并保留缓存。配色规则只影响显示与输出，原有填充色仍可恢复。

### 离线单页评审

`CreateReviewCopy(document, pageId)` 生成单页评审件，只包含允许打印的可见形状和连接。对象文字和实际配色会提供给评审人。批注、字段、数据源、公式和其他页面均省略。请在本地保留一份未改动的发出件，并将另一份副本提供给评审人。需要保密时，先核对可见文字和图形。

- 调用 `AddComment`、`SetCommentResolved` 管理页面、形状或连线上的批注线程。`ComparePage` 可按对象标识比较两个版本。
- `PlanReview(issued, current, submitted)` 使用发出件、当前本地文档和返回件进行三方比较。默认只接收新批注。显式授权对象移动后，不同端点的移动可以合并，同一对象的位置冲突会阻止整批提交。通过 `CanApply` 检查后可用 `ApplyAsync` 一次提交整个草稿。
- 由宿主保管可信发出件、核对返回件来源并决定权限。离线作者名用于显示。图形宿主可用 `PreviewReview` 查看高亮差异，用 `PreviewTable` 打开上面的数据关联预览。

### 预览 Visio 文件

```csharp
var preview = await VisioSdk.PreviewMigrationAsync("审批流程.vsdx");
await preview.SaveReportAsync("审批流程-兼容性.txt");
if (preview.CanSave && !preview.RequiresConfirmation)
    await preview.SaveCopyAsync("审批流程.jdiagram");
```

有兼容性损失时先向用户展示 `Issues`，仅在确认后调用 `SaveCopyAsync(path, acceptLoss: true)`。图形宿主可直接调用 `VisioWorkspace.PreviewMigrationAsync(path)`，或向 `PreviewMigration(preview, sourceName)` 传入预先解析的报告。预览不会替换当前绘图，超过 500 个对象的页面省略缩略图。报告和副本都要求新的文件名。

VSDX 和 VSDM 以包内关系确定页面顺序、母形状和内容部件。导入最多 32 MiB、128 页，支持部分图层、比例、文字、形状属性与两端胶合的连接。读取到的形状公式和缓存保存在 `SourceFormulas`，不会按本地表达式执行。复杂几何、分组、富文本与嵌入资源可能简化或省略。外部链接不会被访问，宏不会执行或复制。VSD 只返回阻止报告。请保留原件。格式依据见 [Visio 包结构](https://learn.microsoft.com/en-us/office/client-developer/visio/introduction-to-the-visio-file-formatvsdx)、[文档关系](https://learn.microsoft.com/en-us/openspecs/sharepoint_protocols/ms-vsdx/7ec3d7b0-0de2-4711-a7b6-92daa2020d71)、[坐标系](https://learn.microsoft.com/en-us/openspecs/sharepoint_protocols/ms-vsdx/99f006f5-c67e-4e29-8a19-134ae611fd8f)和[连接起点](https://learn.microsoft.com/en-us/office/vba/api/visio.connect.fromcell)。

## 项目计划与资源排程

`Jalium.Works.Project` 提供可独立使用的排程模型和本地 `.jplan` 会话。Windows 图形包和 Linux 图形源码构建还提供 `ProjectWorkspace`。合并 `ProjectSdk.CreateTheme()` 后可直接设置控件的 `StoragePath`。默认模板的 `PART_EditorSurface` 接收控件内部的 `TemplateState`，`PART_TimeAxis` 提供日期轴宽度。宿主可以替换整个模板并保留外部数据上下文。

```csharp
using Jalium.Works.Project;

var engineer = new ProjectResource(Guid.NewGuid(), "工程组", Capacity: 1, Rate: 150);
var test = new ProjectTask(Guid.NewGuid(), "验收", 2, Progress: 50)
    { Assignments = [new(engineer.Id)] };
var ship = new ProjectTask(Guid.NewGuid(), "发布", 0);
var plan = ProjectSdk.Create("交付", new DateOnly(2026, 11, 2)) with
{
    Tasks = [test, ship],
    Resources = [engineer],
    Links = [new(test.Id, ship.Id, LinkType.FinishStart)]
};
var schedule = ProjectSdk.Schedule(plan);
var signed = ProjectSdk.CaptureBaseline(schedule, "批准计划");
await ProjectSdk.SaveCopyAsync(signed, "delivery.jplan");
var session = await ProjectSdk.OpenAsync("delivery.jplan");
var current = session.Current.Plan;
var edited = await session.ApplyAsync(current with
{
    Links = [new(test.Id, ship.Id, LinkType.FinishStart, Lag: 1)]
});
Console.WriteLine(edited.Rows[1].FinishVariance); // 1
await session.UndoAsync(edited.Plan.Revision);
```

### 日期、依赖与时差

默认工作周为周一至周五，每天 8 小时。`WorkCalendar.Exceptions` 中的日期覆盖该日历的工作周，可将假日设为 0，或为周末增加工时。排程取项目、任务和所有已分配资源的共同可用日期及最短日工时。正工时日占一个工期日。当前以项目本地日期为单位，尚不换算时区、夜班和小时级依赖。

每个任务都有稳定的 ID。界面中的层级编号由 `ParentId` 和同级顺序生成。摘要由下级任务的最早开始边界和最晚结束边界推导，成本和工时仅累计一次。请在叶子任务间建立依赖。工期为零的里程碑不消耗工作日。界面显示包含最后工作日的完成日期。排程计算使用最后工作日之后的边界，所以 FS 的零延迟后续任务从下个可用工作日开始。

| 关系 | 排程下界 |
| --- | --- |
| FS | 后项开始不早于前项结束加延迟 |
| SS | 后项开始不早于前项开始加延迟 |
| FF | 后项结束不早于前项结束加延迟 |
| SF | 后项结束不早于前项开始加延迟 |

`Lag` 为有符号的项目工作日数。正向排程校验固定开始和固定完成约束，存在环路时返回任务链。反向排程分别从后项最迟和实际边界计算总时差和自由时差。总时差为零的叶子任务标为关键。截止日期是软约束，超期通过 `MissedDeadline` 标明。可保存 11 个具名基线，`Schedule(plan, baseline)` 可指定比较对象，默认选最新基线。起止偏差单位为自然日，成本偏差等于当前预算减基线预算。

### 分配、调平与挣值

人员和设备按分配单位、共同日工时和小时费率计费。材料按每日用量和单价计费。`WorkProfile` 支持均匀、前重和后重分配。界面输入 `设计组@0.5, 工程组` 分别表示半个和一个单位。新资源默认容量 1、费率 0。在“资源负荷”中点选一行可编辑类型、容量和费率。任务面板可调整优先级及分配曲线，资源独立日历通过 SDK 配置。`Usage` 保留每日明细，`Conflicts` 列出用量超过容量的资源和相关任务。

`SuggestLeveling` 尝试按优先级从低到高推迟尚未开始的整项任务。遇到固定日期或会加重的延期就跳过。建议使用“开始不早于”保存，可能保留部分冲突。调用方应检查重排后的冲突、完工日和成本，再调用 `ApplyAsync` 提交。桌面按钮直接应用可撤销的结果。

计划值按状态日期当天及此前的分配成本和按工期分摊的固定成本计算。挣值为各任务当前预算乘填报完成比例之和。实际成本和工时优先读取填报值，缺省按完成比例估算。剩余工期按未完成比例向上取整。进度绩效指数为挣值除以计划值，成本绩效指数为挣值除以实际成本，分母为零时返回空值。

`OpenOrCreateAsync` 在首次提交时创建文件。`SaveCopyAsync` 只写入新路径。会话检查项目 ID、修订号和磁盘内容摘要，同目录暂存校验通过后原子替换。撤销和重做最多保存 50 次会话内操作，重新打开文件后从最新修订继续。单计划限制为 16 MiB、3,000 个任务、32 层、1,000 项资源、15,000 条依赖和 25 万个任务或分配工作日。

### 外部计划迁移

预览只读取本地文件，源数据和目标计划均限 16 MiB。也可以将字节交给 `ProjectSdk.PreviewMigration(bytes, ProjectImportFormat.ProjectXml)`。桌面宿主可调用 `ProjectWorkspace.PreviewMigrationAsync`，从 `PendingMigration` 获取同一份报告。

```csharp
using Jalium.Works.Project;

var review = await ProjectSdk.PreviewMigrationAsync("release.xml");
foreach (var issue in review.Issues)
    Console.WriteLine($"{issue.Location} · {issue.Field}  {issue.Message}");
await review.SaveReportAsync("review.txt");
if (review.CanSave && review.Issues.All(i => i.Severity != MigrationSeverity.Loss))
    await review.SaveCopyAsync("release.jplan");
```

示例只自动保存没有已知损失的计划。宿主可以让用户确认 `Loss` 明细后另存。`Notice` 说明排程差异和采用的默认值。`Blocked` 表示无法生成计划，此时 `Schedule` 为空。两个保存方法都要求新路径，文本报告包含任务或资源标识，分享前请检查。

**Project XML** 使用 [Project 数据交换命名空间](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/saveversion-element?view=project-client-2016)。根据 UID 和大纲级别重建任务层级，每次导入创建独立计划及资源。保留里程碑、进度、说明、固定成本、实际工时与成本、资源及单位分配。按每天工作分钟数向上取整工期，默认每天 480 分钟。按[依赖类型](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/type-element-multiple-parents?view=project-client-2016)转换四种前置关系，将 [LinkLag](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/predecessorlink-element?view=project-client-2016) 换算为工作日后四舍五入。

保留任务基线 0 至 10 的起止日期和成本，以及[固定开始、固定完成和最早开始约束](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/constrainttype-element?view=project-client-2016)。项目、任务和资源可引用[日历及基础日历](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/calendar-element?view=project-client-2016)。按[星期编号](https://learn.microsoft.com/en-us/office-project/xml-data-interchange/daytype-element?view=project-client-2016)映射工作周，合计日内班次时长，保留明确日期范围内的连续例外。每日工时不统一、跨夜班次、重复例外和分时段工作周无法完整表达，按上级日历排程并报告。缺省项目工作周为周一至周五。

报告逐项列出无法保留的基线、约束和资源日历，标出显式宏或 VBA 节点。未随 XML 导出的内容无法检测。禁止 DTD，忽略外部链接和活动内容。暂不读取二进制 MPP，选择 MPP 只返回阻止原因及无法检查的项目。暂不写回原格式。

**Planner JSON** 支持已合并全部分页的 [Microsoft Graph 任务集合](https://learn.microsoft.com/en-us/graph/api/resources/plannertask?view=graph-rest-1.0) `{"value":[...]}`，也接受下列 Works 本地快照。宿主可以把[任务详情](https://learn.microsoft.com/en-us/graph/api/resources/plannertaskdetails?view=graph-rest-1.0)放入对应任务的 `details`。分组和任务列表可用数组或 `value` 包装。

```json
{
  "plan": { "id": "launch", "title": "春季发布" },
  "startDate": "2026-11-02",
  "buckets": [{ "id": "design", "name": "设计" }],
  "users": { "user-1": "小乔" },
  "categoryDescriptions": { "category1": "体验" },
  "tasks": [{
    "id": "test", "planId": "launch", "title": "交互验收", "bucketId": "design",
    "percentComplete": 50, "dueDateTime": "2026-11-06T10:00:00Z",
    "assignments": { "user-1": {} }, "appliedCategories": { "category1": true },
    "details": { "checklist": { "a": { "title": "试运行", "isChecked": true } } }
  }]
}
```

按 `orderHint` 的序数顺序排列分组、任务和检查项。计划、任务和指派按源编号稳定映射，同一用户编号在不同导入计划中共享容量。未提供显示名时使用原用户编号。优先级 0 至 10 对应本地 1000 至 0。每项任务先排 1 个工作日，开始时间取原偏移下的当地日期作为最早开始日，到期时间作为截止日期。项目开始日依次取快照指定日期、最早任务开始日和本机当天。未合并的分页、跨计划混用和重复编号会阻止转换。外部附件、讨论和服务端历史不会迁移。

### 看板与冲刺

`ProjectSdk.Board(schedule)` 返回“未分组”和各个 `ProjectBucket` 的卡片。每张卡片保留原 `TaskSchedule`，用任务 ID 关联分配、进度和截止日期。摘要由下级任务汇总，只有叶子任务出现在看板中。未指定顺序时沿用工作分解结构的顺序。分组与任务进度相互独立，移动到名为“已完成”的分组仍保留原有进度。

```csharp
using Jalium.Works.Project;

var start = new DateOnly(2026, 11, 2);
var sprint = new ProjectSprint(Guid.NewGuid(), "首轮", start, start.AddDays(11));
var review = new ProjectBucket(Guid.NewGuid(), "评审");
var designer = new ProjectResource(Guid.NewGuid(), "设计组");
var task = new ProjectTask(Guid.NewGuid(), "交互验收", 2)
{
    Assignments = [new(designer.Id)],
    Card = new()
    {
        SprintId = sprint.Id, Labels = ["设计", "发布"],
        Checklist = [new(Guid.NewGuid(), "核对键盘操作")],
        Attachments = [ProjectAttachment.Create("readme.txt", "验收说明"u8)]
    }
};
var session = ProjectSdk.FromPlan(ProjectSdk.Create("发布", start) with
{
    Tasks = [task], Resources = [designer], Buckets = [review], Sprints = [sprint]
});
var moved = ProjectSdk.MoveCard(session.Current, task.Id, review.Id, 0);
await session.ApplyAsAsync(moved, "张敏");
var entry = session.Current.Plan.BoardHistory[^1];
Console.WriteLine($"{entry.From} → {entry.To}");
```

调用 `MoveCard` 时，目标位置按移除源卡片后的目标列计算，从 0 开始。返回的草稿仍需通过会话提交，过期修订会被拒绝。`RemoveBucket` 将卡片追加到“未分组”。`RemoveSprint` 只清除冲刺归属。冲刺日期是计划目标，`BoardItem.OutsideSprint` 标记越界，排程日期保持原值。

会话保留最近 2,048 条任务活动，桌面显示最近 100 条。记录包括修订号、UTC 时刻、操作人、变更类型、原分组和新分组、位置及指派 ID。同列重排会记录相对次序改变的卡片。撤销和重做追加活动，提交草稿不能回滚历史。操作人来自宿主，默认显示“本机用户”。本地活动记录不提供服务端身份校验或防篡改签名。

每份计划最多 64 个自定义分组、128 个冲刺，每张卡片最多 12 个标签、100 个检查项、12 个附件。单附件限制 2 MiB，全部附件合计 6 MiB，同时遵守计划文件的 16 MiB 总上限。附件保留原始字节和 SHA-256，读取时校验。宿主通过 `SaveCopyAsync` 显式写到新路径。看板不自动执行附件或访问外部资源。`.jplan` 格式 1 在读取时迁移到内存格式 2，成功提交修改前保持原文件内容。

### 组合模拟与数据范围

`ProjectSdk.AvailableViews(false)` 返回基础看板视图，传入 `true` 后同时提供甘特图、依赖、负荷、冲刺、基线和组合。此查询用于宿主选择功能入口。访问控制由宿主提供。

```csharp
using Jalium.Works.Project;

var day = new DateOnly(2026, 11, 2);
var prepare = new ProjectTask(Guid.NewGuid(), "准备", 2);
var publish = new ProjectTask(Guid.NewGuid(), "发布");
var a = ProjectSdk.Create("制作", day) with { Tasks = [prepare] };
var b = ProjectSdk.Create("上线", day) with { Tasks = [publish] };
var plans = new Dictionary<Guid, ProjectPlan> { [a.Id] = a, [b.Id] = b };
var report = ProjectSdk.Portfolio([new(a.Id, 700), new(b.Id, 500)],
    [new(a.Id, prepare.Id, b.Id, publish.Id, LinkType.FinishStart)],
    id => id == a.Id ? PortfolioAccess.Dates : PortfolioAccess.Full,
    id => plans[id]);
Console.WriteLine(report.Projects.Single(p => p.ProjectId == b.Id).Start);
```

组合先对每个项目调用宿主的授权函数，再按项目依赖顺序加载。传入的授权函数和计划加载器必须由可信宿主控制。

| 范围 | 报告与加载行为 |
| --- | --- |
| `None` | 跳过该项目，不调用加载器。指向缺失或不可见项目的依赖会阻止计算。 |
| `Dates` | 返回项目 ID、名称、优先级及起止日期。成本字段为空。资源、成本与人员不参与组合汇总，排程错误以通用消息返回。 |
| `Full` | 允许返回成本、挣值、资源用量与缺口。只有此范围贡献 `VisibleBudget` 和 `VisibleActualCost`。 |

跨项目关系使用后续项目的工作日历计算延迟，支持 FS、SS、FF、SF。组合必须在项目层面无环。各项目共享的资源使用相同的资源 ID。当天各项目容量声明不同时，取最小值。按优先级降序分配，优先级相同时按项目 ID 排序。可用量用于比较缺口，不会修改工期、写回计划或自动挪动任务。

桌面组合仅比较用户打开的本地计划快照，最多 12 份。组合依赖和优先级只在该工作区会话内保留。SDK 最多比较 100 份计划、5,000 条跨项目依赖和 50 万个可见资源分配工作日。当前不连接 Microsoft Planner 服务。

## 本地笔记和邮件

`NotesSdk.OpenOrCreateAsync` 接受一个宿主指定的 `.jnotes` 文件路径。`NotesSession` 读写修订快照。`NotesSdk.CreateLink` 和 `ResolveLink` 使用稳定的页面及对象 ID。`NotesSdk.Search` 返回页面、对象及匹配来源，`ExportPageText` 返回可编辑的文本表示。桌面宿主在创建 `NotesWorkspace` 时设置 `StoragePath`，可在结束时调用 `FlushAsync` 再释放控件。

`MailSdk.OpenWorkspaceAsync` 接受一个本地邮箱目录。`MailWorkspaceSession` 可导入 EML 流，按文件夹、日期、发件人和文本查找，获取会话，并把原始 EML 或指定附件写入宿主流。`SaveDraftAsync` 使用预期修订避免覆盖较新的草稿。预览只呈现本地解析得到的文字，邮件中的外链、远程图片和脚本不会执行。Windows 宿主为 `MailWorkspace.StoragePath` 设置邮箱目录，可直接调用 `ImportFileAsync` 与 `FlushAsync`。

`AddNotesInkStroke` 和 `TransformNotesStrokes` 接受按页面坐标表达的笔画。`EraseNotesStrokes` 按笔画 ID 操作。宿主可以实现 `INotesInkRecognizer`，通过 `NotesSdk.RecognizeInkAsync` 接收指定修订和范围内的墨迹、压力及识别语言，也可将识别器绑定到 `NotesWorkspace.InkRecognizer`。默认模板提供手写、套索、移动、缩放和整笔擦除。

`CalendarSdk.OpenAsync` 接受绝对存储目录。日历以 `calendar.json` 存储，可与本地 Mail 工作区使用同一目录。`CalendarTiming` 保存原时区、墙上时间、绝对时刻与重叠时间选择。`GetOccurrencesAsync` 按显示时区投影。`SetOccurrenceAsync` 支持单次变更或删除，`SplitFutureAsync` 从指定实例更新后续分支。`ImportIcsAsync` 接受常见规则和系列级邀请，`ClaimDueRemindersAsync` 为宿主提供持久的提醒去重。Windows 宿主可用 `CalendarSdk.CreateTheme()` 和 `CalendarWorkspace.StoragePath` 嵌入日历。

`GetEventAsync` 同时读取指定实例和其系列修订。`DeleteLocalEventAsync` 支持单次、本次及以后、整个系列三种范围，并拒绝旧修订。`RefreshReminderInboxAsync` 在保存领取记录的同一次事务中写入待查看提醒，`DismissReminderAsync` 清除提醒并保留去重记录。`CalendarReminderCenter` 使用同一主题，宿主将它放到窗口覆盖层并为 `OpenCommand` 提供日历定位动作。日历从模式 v1 加载旧数据，首次实际写入时升级为 v2。

`ContactsSdk.OpenAsync` 接受本地绝对目录。`AddressBookSession` 用 `SnapshotAsync` 输出不可变快照，各写入操作接受预期通讯录修订。`ContactsSdk.Search` 按个人、组织和分组筛选，`FindDuplicates` 按相同邮箱列出候选。`MergeAsync` 返回持久的合并凭据，`UndoMergeAsync` 将两位联系人恢复，主记录有后续改动时拒绝撤销。`ReplaceDirectoryAsync` 供宿主更新只读组织快照，`SetDirectoryNoteAsync` 按稳定目录记录标识保存个人备注。`ImportVCardAsync` 接受 UTF-8 vCard 3.0 和 4.0，`ExportVCardAsync` 写 vCard 4.0 的个人联系人和分组。Windows 宿主可加载 `ContactsSdk.CreateTheme()`，并以共享 Mail 目录设置 `ContactsWorkspace.StoragePath`。[无窗口通讯录样例](../samples/Jalium.Works.Sdk.Headless/ContactsExample.cs)

`TasksSdk.OpenAsync` 在邮箱目录加载本地待办。`TaskWorkspaceSession.EnsureMailTaskAsync` 以已导入邮件的标识建立一对一关联。`FindByMailAsync` 查询同一记录，原始 EML 与待办状态分别持久保存。`SetCompletedAsync` 要求待办修订和实例标识，在同一次写入中保存完成历史、重置下一次的子任务状态并按原时区推进截止时间。`SetMyDayAsync` 记录查看者选定的日期。宿主通过 `RefreshRemindersAsync` 获取待确认提醒，使用 `DismissReminderAsync` 持久清除提示。[无窗口待办样例](../samples/Jalium.Works.Sdk.Headless/TasksWorkspaceExample.cs)

Windows 宿主使用 `TasksSdk.CreateTheme()` 加载待办工作区和提醒模板。`TasksWorkspace.OpenMailCommand` 接收原邮件标识，`MailWorkspace.OpenTaskCommand` 接收待办 ID。将 `TaskReminderCenter` 放在窗口覆盖层并绑定同一存储目录即可显示提示，其 `OpenTaskCommand` 接收 `TaskOccurrenceKey`。直接定位可调用 `TasksWorkspace.OpenTaskAsync` 或 `MailWorkspace.OpenMessageAsync`。

### 笔记段落与剪贴板

在画布上点击文字卡，底部工具栏会切换到当前段落。点击卡头的展开按钮可在大视图中编辑，同一份正文、待办和撤销记录在两个视图间共用。窄窗中新建文字卡或定位长卡片里的搜索结果时，会自动展开。按 Esc 回到画布。

| 操作 | 结果 |
| --- | --- |
| Ctrl+Alt+0 至 Ctrl+Alt+5 | 按顺序设置正文、标题、项目符号、编号、待办或代码块 |
| Enter | 拆分段落、继续清单。在空清单项中结束清单 |
| Shift+Enter | 在同一段内换行 |
| Ctrl+Enter | 勾选当前待办，或在代码块末尾新建正文段落 |
| Ctrl+K | 为当前段落设置、修改或移除链接 |
| Ctrl+Z / Ctrl+Y | 撤销或恢复当前文字卡的编辑，最多 64 步 |
| Ctrl+Shift+C | 复制整张文字卡的富文本和纯文本 |
| Ctrl+Shift+E | 切换展开编辑与画布 |

点击某一段右侧的链接图标可定位到笔记页面或对象。网页和邮件地址交给 `NotesWorkspace.ExternalLinkRequested`，桌面版打开前会显示地址并要求确认。链接保存在各自的段落中，显示文字相同也可指向不同位置。

```csharp
var before = session.Snapshot;
var card = before.Objects.Single(o => o.Id == cardId);
var text = (NotesText)card.Content;
var updated = text.FormatBlock(0, NotesBlockKind.Task).ToggleTask(0);
var after = session.Apply(before.Revision, new SetNotesObject(card with { Content = updated }));
var copy = NotesSdk.ExportTextFragment(after, card.Id);
```

`NotesText.SplitBlock` 和 `PasteBlocks` 使用从 0 开始的 UTF-16 偏移。选择不能拆开组合字符，`JoinBlocks` 会拒绝合并含不同链接的非空段落。`NotesSdk.ParseTextFragment` 可识别常见纯文本清单、标题、整段链接和围栏代码。每张文字卡最多 1024 段，每段最多 60,000 个 UTF-16 代码单元。

`ExportTextFragment` 仅导出指定的文字卡或表格，返回 `Text` 和 `Html`。表格的纯文本以制表符分列，单元格中的引号、换行和制表符按带引号字段处理，可交给 `PasteNotesTable`。接收程序决定保留的样式。剪贴板上的内容不再受分区密码保护。

### 录音、时间标记与片段转录

在笔记工具栏选择「录音」。点击「开始录音」才会使用系统默认麦克风。输入第一个字时记下当前时间，按 Enter 添加标记。停止后可回听、改名，选择「插入此页」才将录音和标记写入工作区。关闭未插入的预览需要确认，按 Esc 可以返回编辑。

- **回听**。点击录音卡打开波形，拖动进度条或前后跳 5 秒。点击标记的时间播放该段，点击文字可修改。未设终点的标记默认播放到下一个较晚的标记或录音末尾。暂停后继续播放会保留该段的终点。
- **转录**。在进度条上依次「设起点」「设终点」，选择「转录」输入原话。搜索笔记或转录文字会定位到那一段，等待你点击播放。修改、删除已经插入的标记前会保存页面版本。
- **设备与文件**。Windows 使用 [WinMM](https://learn.microsoft.com/en-us/windows/win32/api/mmeapi/nf-mmeapi-waveinopen)，Linux 通过系统的 [ALSA](https://www.alsa-project.org/alsa-doc/alsa-lib/group___p_c_m.html) 访问默认设备。录音为 16 kHz、16 位单声道，最长 4 分钟。也可以导入最大 8 MiB、采样率为 8 至 48 kHz、单声道或双声道的 16 位 PCM [WAV 文件](https://learn.microsoft.com/en-us/windows/win32/xaudio2/resource-interchange-file-format--riff-)。每个录音最多 128 个标记。
- **宿主扩展**。`NotesWorkspace.AudioDevice` 可替换录放设备。默认未接入语音识别服务。宿主提供 `INotesTranscriber` 并设置 `NotesWorkspace.Transcriber` 后，普通分区可点击「转录选中片段」。服务只收到按采样帧截取的独立 WAV，不含原文件名、其他标记或笔记页面。结果先填入输入框，确认后再添加。

```csharp
// 用搜索结果中的源条目索引定位区间。请勿使用按时间排序后的行号。
var hit = NotesSdk.Search(snapshot, "验收时间")
    .First(h => h.Kind == NotesSearchKind.TimeNote);
var recording = NotesSdk.OpenRecording(snapshot, hit.Target.ObjectId!.Value);
var excerpt = recording.Excerpt(hit.ItemIndex!.Value);
ReadOnlyMemory<byte> pcm = excerpt.Samples;
```

用 `NotesSdk.CreateRecording` 构造对象，将 `SetNotesAsset` 与 `SetNotesObject` 放在同一次 `Apply` 中。用 `SetNotesCue` 追加或替换标记，`DeleteNotesCue` 删除指定标记。仅需预览文本时调用 `NotesSdk.TranscribeExcerptAsync`。需要将结果直接写回时调用 `NotesSession.TranscribeAsync` 并传入当前修订号。期间发生编辑时会拒绝写入。已解锁的受保护分区默认禁止调用转录服务，宿主需先获得内容所有人的许可，再显式传入 `allowProtectedContent: true`。仅文字分享不包含音频和标记。完整页面包包含原录音，分享前请核对范围。

### 笔记版本、回收站和分区保护

在目录中选择页面，进入「管理所选项目」可重命名、移动页面或将它和子页一起移入回收站。「历史版本」可给当前内容命名、预览摘要并原位恢复。恢复前会为不同的当前内容自动留一份备份。每页最多 16 个版本，每个工作区最多 128 个。容量不足时保留已有内容并提示先整理旧版本。

| 键盘操作 | 在笔记中执行的动作 |
| --- | --- |
| Ctrl+F | 聚焦搜索，可输入 `#标签` |
| Ctrl+N | 新建笔记本、分区组、分区、页面或子页 |
| Ctrl+H | 查看当前页面的历史版本 |
| Ctrl+S | 提交编辑并写入本地工作区 |
| Esc | 关闭面板、清空搜索或退出窄屏目录 |

```csharp
using var notes = await NotesSdk.OpenOrCreateAsync(path, cancellationToken);
var start = notes.Snapshot;
var checkpoint = notes.Apply(start.Revision, new SaveNotesPageVersion(pageId, "提交前"));
var version = NotesSdk.PageVersions(checkpoint, pageId)[0];

var closed = await notes.ProtectSectionAsync(sectionId, checkpoint.Revision, password, cancellationToken);
var opened = await notes.UnlockSectionAsync(sectionId, closed.Revision, password, cancellationToken);
var next = notes.Apply(opened.Revision, new RestoreNotesPageVersion(version.Id));
await notes.LockSectionAsync(sectionId, next.Revision, cancellationToken);
```

上述示例假定 `pageId` 属于当前未受保护的 `sectionId`。传入当前修订号可拒绝过时写入。使用 `TrashNotesPage`、`NotesSdk.RecycleBin` 和 `RestoreNotesPage` 管理回收站。执行 `PurgeNotesPage` 前需要解锁其他分区并处理残留的内部引用，永久删除会同时释放失去所有引用的附件。可读取 v1、v2 和 v3。历史版本、回收站和分区保护至少需要 v2。可见页面或其历史版本包含录音时间笔记或显式终点时，保存为 v3。

分区密码长度为 8 至 1024 个字符，丢失后无法找回。文件中的分区名称、对象和页面标识、容量计数等元数据仍可见。页面标题、正文、墨迹、附件、回收站页面与版本内容一起加密。保护操作会先写入关联文件，独立的内存会话需由宿主保存。解锁只改变当前会话，自动保存仍会加密已解锁的分区。移除密码时需要再次输入密码，此后分区将以明文写入文件。已生成的导出副本、调用方保留的快照或剪贴板内容不会被追溯清除。

实现使用 .NET 的 [PBKDF2](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.rfc2898derivebytes.pbkdf2?view=net-10.0) 和 [AES-GCM](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.aesgcm.encrypt?view=net-10.0)。每个分区使用独立随机盐，PBKDF2-HMAC-SHA256 迭代 600,000 次，生成 256 位密钥。每次加密生成新的 12 字节随机 nonce，并校验工作区、分区和索引元数据。请在会话结束时释放 `NotesSession`。跨分区共用的附件需要先拆为独立副本。分区密码仅保护本地文件，尚无在线用户权限管理。[可运行示例](../samples/Jalium.Works.Sdk.Headless/NotesWorkspaceExample.cs)

### 笔记离线同步与冲突副本

同一份 `.jnotes` 在两个窗口或设备上分别编辑后，可以核对版本再合并。桌面版从笔记目录进入「检查文件更改」。自动保存遇到冲突时，也可以用状态栏的「核对版本」。预览按页列出来源和处理方式，关闭预览会保留未提交的本机改动。

| 同一底稿上的操作 | 确认后的结果 |
| --- | --- |
| 两边分别编辑不同对象 | 同一页面保留双方的编辑。 |
| 同一对象出现不同的编辑 | 文件中的页面保留原标识。本机版本存成独立的冲突副本，副本内的链接指向复制后的对象。 |
| 一方删除页面，另一方编辑 | 保持删除状态，把编辑过的内容放到可见副本。移入回收站的原页仍能恢复。 |
| 预览后继续编辑，或其他人再次保存 | 旧预览失效，需要重新检查。 |
| 受保护分区发生变化，或笔记本层级无法合并 | 暂停写入，可用「另存本机副本」保存当前版本再分别核对。已解锁的分区在副本中仍加密。 |

```csharp
using var local = await NotesSdk.OpenAsync(path, cancellationToken);
// 这里的 local 可以带有尚未保存的本机编辑。
var review = await local.ReviewSyncAsync(cancellationToken);
foreach (var page in review.Pages)
    Console.WriteLine($"{page.Title}  {page.Origin}  {page.CopyTitle}");

if (review.HasIncomingChanges && await confirmAsync(review))
    await local.AcceptSyncAsync(review, cancellationToken);
```

`confirmAsync` 由宿主实现。确认操作会检查会话和底稿版本，并在写入前再次比对文件摘要。需要保留原始本机版本时，在确认前调用 `await local.SaveRecoveryCopyAsync(newPath, cancellationToken)`，目标必须是新文件。另存副本不会切换当前工作区。遇到保存冲突时，桌面可在备份后选择「保留副本并载入原文件」。宿主可把 `SaveRecoveryCopyAsync` 返回的凭据传入 `ReopenAfterRecoveryAsync`。它会检查备份文件与本机修订，返回新的原文件会话，由宿主决定何时切换并释放旧会话。

离线传递时，发送方使用「制作更改包」选择双方都持有的较早底稿，接收方通过「载入更改包」预览。SDK 对应操作如下。

```csharp
var data = NotesSdk.ExportChanges(basis, edited);
var review = await receiver.ReviewChangesAsync(data, cancellationToken);
if (await confirmAsync(review))
    await receiver.AcceptSyncAsync(review, cancellationToken);
```

`NotesSdk.ApplyChanges(basis, data)` 可只在内存中重建快照。更改包 `.jnotesdiff` 携带变化的对象、节点、历史、附件与必要的顺序信息。未改动的附件和密封分区不会重复打包。**更改包包含明文数据**，请通过可信渠道传递给有权查看笔记的人。底稿与结果摘要用于发现版本不匹配和损坏，不能验证发送者身份。存在打开的受保护分区时须先锁定，受保护分区本身的变更不支持增量合并。当前支持本地文件核对与手动传递，尚未提供在线后台同步。

### 笔记格式迁移与单页分享

在「新建 → 从文件导入页面」选择文件，先查看迁移报告，再确认添加到已解锁的分区。导入会分配新的页面、卡片和附件标识，原始文件不变。选择「分享与导出」可复制页面链接或文字，也可另存为新文件。受保护页面生成的副本不继承分区密码。

| 格式 | 读取和导入 | 写出 | 保留范围 |
| --- | --- | --- | --- |
| JNOTES | 打开工作区 | 保存工作区 | 页面、子页、画布、附件、历史、回收站及分区保护 |
| ONE、ONEPKG、ONETOC2 | 显示迁移报告 | 暂不支持 | 需要在原应用导出 PDF、HTML 或图片 |
| HTML | 阅读顺序、段落、简单表格、内嵌图片 | 单页静态网页 | 不执行脚本，不下载远程图片，网页样式、布局与墨迹压力可能丢失 |
| PDF | 原件和可选打印稿 | 单页固定版式 | 桌面生成至多前 24 页的独立预览，共用一份原始 PDF。无法预览时告知仅保留文件 |
| PNG、JPEG | 图片卡片 | 整页 PNG | 保留可见外观，文字不再可编辑 |
| Works 页面包 ZIP | 独立副本 | 单页清单和原附件 | 文字、表格、位置、页内链接、笔迹压力、标签、来源文字与原附件。跨页链接只保留文字 |

页面包不会附带其他页、回收站或历史。接收端在内存中验证清单、每份附件的长度和摘要，不把压缩包路径展开到磁盘。普通 ZIP 文件不属于这种格式。每份附件最多 8 MiB，每个工作区最多 32 MiB 附件，包含预览。PNG 与 PDF 按卡片边框裁切，超大画布等比缩小。需要可编辑的完整正文时使用页面包或 HTML。

```csharp
using var grant = notes.SharePage(notes.Snapshot.Revision, pageId,
    NotesShareRights.Text | NotesShareRights.Presentation);
var plan = grant.Describe(NotesFormat.Pdf);
if (plan.CanProceed)
    await grant.SaveAsync(NotesFormat.Pdf, newPdfPath, token: cancellationToken);

var reviewedRevision = notes.Snapshot.Revision;
var preview = await NotesSdk.ReviewImportAsync(sourceName, data, cancellationToken);
if (preview.Report.CanProceed && userAccepted)
    notes.ImportPage(reviewedRevision, sectionId, preview);
```

`NotesSdk.Formats` 列出格式能力，`IdentifyFormat` 根据扩展名选择候选读取器。宿主可调用 `NotesSdk.AddPdfPrintout` 关联由宿主渲染的 PNG 和原始 PDF。`NotesWorkspace.ReviewImportAsync` 用默认面板展示导入预览。记录所预览的修订号，用同一个修订号提交可避免覆盖后续编辑。

`NotesSession.SharePage` 生成可撤销的进程内单页授权，只将授权对象交给接收方。页面链接需要 `PageLink`，纯文字需要 `Text`，PNG 需要 `Presentation`。PDF 和 HTML 同时需要 `Text` 与 `Presentation`。页面包还需要 `OriginalFiles`。分享已解锁分区中的内容须显式指定 `allowProtectedContent: true`。工作区修订变化、重新加锁或释放授权后，旧授权不能再生成副本。已交付的字节无法收回。

笔记表格可逐格编辑。选中单元格后，在卡片标题栏插入或删除行列，粘贴多格内容时以当前单元格为起点。`PasteNotesTable` 支持带引号的制表符和换行，`ChangeNotesTable` 的行列位置从 0 开始。删除非空行列、覆盖有内容的单元格会先保存可恢复的版本。每张表最多 64 行、16 列，每格最多 8192 个字符。

### 邮箱连接和发件箱

`MailWorkspaceSession.AddAccountAsync` 注册邮箱地址、登录名、IMAP 和 SMTP 服务器及其 TLS 方式。连接支持直接 TLS 和强制 STARTTLS。发起操作时由宿主按账户传入密码、应用专用密码或现有 OAuth2 访问令牌。桌面端在运行期间按账户记住凭证，持久索引只保存连接设置。

`RefreshInboxAsync` 每次读取收件箱的一页。返回的 `HasMore` 可决定是否继续。邮箱索引为每个账户保存 UIDVALIDITY 和增量游标，断开后可以接续。服务器移除的邮件若仍位于本地收件箱，则移到本地回收站。应用保留已归档的本地副本。导入和搜索在断网时仍可使用，`MailSearchQuery.AccountId` 可将结果限定在指定账户。

`QueueDraftAsync` 按草稿 ID 和修订冻结邮件和附件。附件由宿主以流传入，最多 20 个且合计不超过 20 MiB。相同草稿修订复用同一个提交记录和 Message-ID。`SubmitNextAsync` 提交所选账户的一封到期邮件，服务器明确返回暂时错误时安排重试。调用方可从 `GetDeliverySnapshotAsync` 查看计划时间、状态和服务器接受时间。

SMTP 回执缺失时发件箱进入 `DeliveryUnknown`。服务器支持发现已发送文件夹时，`CheckSubmissionAsync` 按 Message-ID 核查。暂时查不到回执会保留未知状态。`StopCheckingSubmissionAsync` 可结束核查并保留结果未确认的记录。队列、收件游标和可重放的草稿修订均能随本地邮箱重新打开。

Exchange、Microsoft Graph、OAuth2 授权及令牌刷新流程、服务器文件夹的双向同步待扩展。 [交付范围](DeliveryProfile.md)

### 会议排期与会议室

在「日历 → 会议排期 → 工作时间与会议室」给本地日历设置邮箱和时区，再按需添加人员或会议室日历。每个工作日可以填写多段时间，如 `09:00-12:00, 13:00-18:00`。休息日留空，跨午夜的班次按两天填写。选中目标日历后可手动导入 ICS。参与者的忙闲取决于本地日程和最近一次导入的数据。

排期时选择必选或可选人员，勾选一间或多间候选会议室，输入日期、范围、时长和可选的座位下限，按 `Ctrl+Enter` 查找。上方刻度使用当前日历显示时区，行内时间使用各自时区。选定时间后，会议室一次只预订一间。提交前会复查参与者和资源。离线运行 [CalendarSchedulingExample](../samples/Jalium.Works.Sdk.Headless/CalendarSchedulingExample.cs) 可以检查冲突和拒绝后的释放行为。

| SDK 接口 | 行为 |
| --- | --- |
| `SetAvailabilityAsync`、`CreateAvailabilityCalendarAsync` | 按快照修订设置已有日历的工作时间，或创建带设置的日历。人员与会议室共用日历上限 32，邮箱地址需唯一。 |
| `GetFreeBusyAsync` | 返回按分钟合并的忙闲区间。重复例外、全天事件、跨时区、夏令时重叠与跳跃会参与计算。标为「显示为空闲」和已取消的日程不占用时间。结果不含活动标题或正文。 |
| `FindMeetingTimesAsync` | 在最多 31 天内按给定间隔搜索，优先选择可选人员冲突较少的时间。多间会议室按自动接受优先、满足人数的较小容量优先选择。候选与忙闲条来自同一快照。 |
| `ScheduleMeetingAsync` | 在本地日历写锁内重新检查候选。冲突、已关闭、容量不足或参与日历变化时返回原因，不创建会议。选用需确认的会议室时先保留时段。 |
| `RespondToRoomRequestAsync`、`CancelMeetingAsync` | 本地管理员确认或拒绝申请。拒绝释放会议室并保留组织者日程，取消会议释放全部关联时段。支持导入与当前 UID、版本和参与者匹配的 ICS 回复。 |

改期时用 `RescheduleSeriesId` 和 `ExpectedRevision` 指定原会议。搜索会排除该会议占用的时段。成功提交后保留 UID，更新邀请序号，旧版本的回复不再适用。当前支持本地单次会议，不发送外部邀请，不保证远端房间预订。手动导入的 ICS 不提供发件人身份认证。默认外观由 `CalendarMeetingPlanner` 的 Jalium 模板提供，宿主可替换 `Themes/Calendar.jalxaml`。

### 线上会议与加入链接

在「日历 → 会议排期」保存一场单次会议，打开详情并选择「添加线上会议」。确认组织者、主题和起止时间后创建链接。只有已同步的会议才提供复制操作。请自行向参会者分发链接。默认适配器创建独立的 Teams 会议，不会创建 Outlook 事件、预订远端会议室或发送邀请。

内置 `MicrosoftGraphMeetingProvider` 使用全球云的 Microsoft Graph v1.0。请用已获授权的工作或学校账号，提供本次操作的短期委托访问令牌。日历通过 [读取当前用户](https://learn.microsoft.com/en-us/graph/api/user-get?view=graph-rest-1.0) 核对组织者邮箱或登录名，所需权限为 `User.Read` 和 `OnlineMeetings.ReadWrite`。输入框在提交或退出时清空。令牌不会写入日历文件。默认模板不提供交互式登录，宿主可以给 `CalendarWorkspace.OnlineMeetingProvider` 提供自己的账号服务。

| 日历状态 | 如何处理 |
| --- | --- |
| 待确认 | 首次提交前先保存账号、服务和外部标识。网络中断后，用原账号按同一标识调用 [createOrGet](https://learn.microsoft.com/en-us/graph/api/onlinemeeting-createorget?view=graph-rest-1.0)。远端返回旧时间时再更新同一场会议。 |
| 已同步 | 复制加入链接。重复调用 `SyncOnlineMeetingAsync` 不访问网络。只改备注、会议室或人员不会触发线上变更。 |
| 待更新 | 主题或时间变更后，打开「线上待处理」确认。服务先核对远端标识，再向[原会议提交变更](https://learn.microsoft.com/en-us/graph/api/onlinemeeting-update?view=graph-rest-1.0)。同步期间的新排期、取消和人员回复都会保留。 |
| 待删除 | 取消本地会议会立即释放本地时段。确认[删除线上会议](https://learn.microsoft.com/en-us/graph/api/onlinemeeting-delete?view=graph-rest-1.0)后才移除关联。也可以单独删除链接并保留本地会议。创建结果未知时，只有明确同意找回或创建后删除才会继续。 |

```csharp
// meeting 为 ScheduleMeetingAsync 成功返回的 Series。token 为 CancellationToken。
var provider = new MicrosoftGraphMeetingProvider(accessToken);
var synced = await calendar.SyncOnlineMeetingAsync(meeting.Id, meeting.Revision, provider, token);
if (synced.OnlineMeeting is { State: CalendarOnlineMeetingState.Ready } link)
    ShowJoinLink(link.JoinUrl!);
```

调用方应在失败后重新读取日历快照，按最新修订重试。服务必须为同一账号和外部标识提供幂等创建，并在更新及删除时校验所属关系。日历文件包含加入链接和组织者标识，请像保护日程内容一样限制访问。参见 [离线 SDK 示例](../samples/Jalium.Works.Sdk.Headless/CalendarOnlineMeetingExample.cs) 和 [模拟 Graph 协议测试](../tests/Jalium.Works.Tests/CalendarOnlineMeetingTests.cs)。这两组检查不会连接真实租户。

### S/MIME 签名与加密

在邮件阅读页打开「验证签名」或「解密与验签」。本机导入的 EML 需要选择收件账户，IMAP 同步的邮件只能使用其所属账户。加密邮件还需要该账户对应的个人证书（含私钥的 PFX 或 P12）。离开面板会关闭预览。普通邮件阅读、搜索和任务引用不会得到解密的正文或附件。

在草稿中选择「签名与加密」，核对发件账户、收件地址、附件和延迟，再选择个人证书。仅签名时内容仍可读。加密时请为每个不同的收件人、抄送地址各选一张 DER 编码的 CER 或 CRT 公钥证书，最多 64 张。加密不支持密送，发件人需要持有对应的收件私钥才能解密副本。主题、外层地址、原始本地草稿和原附件文件仍可见。确认入队后，有可用凭证的账户会按发件箱的发送计划提交。

```csharp
// signingKey、recipientPublicKey 和 readerKey 由调用方加载、保管并释放。
var protection = new MailSmimeProtection(
    MailProtection.SignedAndEncrypted, signingKey, [recipientPublicKey]);
var queued = await mailbox.QueueProtectedDraftAsync(
    sender.Id, draft.Id, draft.Revision, protection, cancellationToken: token);

// 收到邮件后，使用本地记录的 ID 和接收账户检查原始 EML。
using var view = await mailbox.OpenSmimeAsync(
    messageId, reader.Id, readerKey, cancellationToken: token);
if (view.Signature == MailSignatureState.Verified && view.HasContent)
    ShowText(view.Body);
else
    ShowStatus(view.Encryption, view.Signature, view.Detail);
```

- `MailSdk.WriteProtectedEmlAsync` 可直接写入流，无需入队，导出前须移除密送地址。入队会固定草稿版本和 MIME 字节，重试不再读取证书。同一版本不能改用其他保护方式重复提交。
- 发送使用 SHA-256 的封装签名，可再用 AES-256-CBC 信封加密和 RSA-OAEP-SHA256 密钥传输。读取支持单签名人的 SHA-256、SHA-384、SHA-512 封装签名及保留原始字节的分离签名。暂不展开多层签名。格式边界见 [RFC 8551](https://www.rfc-editor.org/rfc/rfc8551.html)。
- `Encryption` 和 `Signature` 分别表示解密与签名状态。损坏签名、发件地址不符或解密失败时不提供正文。证书不受信任或未签名的解密邮件只能在界面中预览纯文本。界面只允许对验签通过的附件手动另存明文。SDK 宿主应检查状态再调用 `CopyAttachmentAsync`。
- 默认按系统信任链及离线吊销信息检查签名人和加密收件人，不下载证书，缺少吊销信息时可能无法确认信任。签名时要求发件地址、私钥、有效期和用途符合要求，接收方独立判断对发件证书的信任。宿主可传入 `X509ChainPolicy` 指定企业信任根。示例中的临时测试根与无吊销检查设置只用于本地测试。
- 证书和密码不保存在邮箱中。用完请释放 `MailSmimeView`，并清除宿主自行保留的文本和附件副本。已写入文件的明文、托管字符串以及系统内存副本不保证安全擦除。

[无界面示例](../samples/Jalium.Works.Sdk.Headless/MailSmimeExample.cs) 和 [本地送收测试](../tests/Jalium.Works.Tests/MailSmimeTests.cs) 使用临时证书，不修改系统证书库。已用 OpenSSL 独立验证示例生成的封装签名。真实企业证书链和第三方邮件客户端的双向收发仍待验证。

### 共享邮箱与委派日历

在「邮件 → 共享与委派」填写当前工作账号及另一位用户或共享邮箱的登录名（UPN）。代发时该登录名会用作发件地址，请确认组织允许使用此地址。提供短期 Microsoft Graph 委托令牌，按 `Ctrl+Enter` 核对当前账号。当前接入全球云，要求 `User.Read`，仅在通过 [Graph 当前用户](https://learn.microsoft.com/en-us/graph/api/user-get?view=graph-rest-1.0) 核对身份后进入工作区。令牌不写入本地邮箱。

默认仅选择读取邮件。选择项用于进一步收窄本次操作，不能给账号授予权限。请先在组织或原邮箱中完成共享与委派设置。每次使用时，服务端会再次检查该请求。

| 本次范围 | 服务授权 | 行为 |
| --- | --- | --- |
| 读取邮件 | [Mail.Read.Shared](https://learn.microsoft.com/en-us/graph/outlook-share-messages-folders) | 读取共享收件箱，按页加载。打开时重新获取正文，分开发件人与实际发送人，只显示纯文本。附件在原邮箱查看。 |
| 代发邮件 | [Mail.Send.Shared 和 Exchange 邮箱授权](https://learn.microsoft.com/en-us/graph/outlook-send-mail-from-other-user) | 只提交 `from`。服务根据“发送为”或“代表发送”授权决定实际 `sender`。支持 1 至 50 个收件地址和纯文本正文。 |
| 查看日历 | [Calendars.Read.Shared](https://learn.microsoft.com/en-us/graph/outlook-get-shared-events-calendars) | 默认日历按周浏览，时间按本机时区显示。私密、机密和未标明敏感度的事件隐藏标题。 |
| 新建日程 | [Calendars.ReadWrite.Shared](https://learn.microsoft.com/en-us/graph/outlook-create-event-in-shared-delegated-calendar) | 创建单次预约并附上事务标识，不设置与会人，不发送邀请。 |

```csharp
using var session = await MicrosoftGraphDelegation.ConnectAsync(accessToken, actor, owner,
    MailDelegationAccess.ReadInbox | MailDelegationAccess.SendMail, token);
var first = await session.ReadInboxAsync(token);
if (first.HasMore)
    ShowPage(await first.NextAsync(token));
var request = session.PrepareMail([recipient], subject, text);
if (await ConfirmAsync(request))
    ShowReceipt(await request.SubmitAsync(token));
```

`ShowPage`、`ConfirmAsync` 与 `ShowReceipt` 由宿主实现。检查 `Actor`、`Owner` 和完整内容后才能确认。默认模板中 `Ctrl+Enter` 只进入预览，`Esc` 返回修改，确认按钮才会提交。[Graph 受理请求](https://learn.microsoft.com/en-us/graph/api/user-sendmail?view=graph-rest-1.0)后并不保证最终投递。提交超时或响应不明确时返回 `Unknown`。同一请求不能再次提交，请先核对已发送邮件或所有者的日历。服务明确拒绝时可返回修改。

`MailDelegationPane` 使用 `Themes/Mail.jalxaml` 中可替换的控件模板。断开或卸载控件会清空当前会话，共享邮件、日程和编辑内容均不写入本地邮箱或搜索索引。SDK 调用方应在离开时释放会话并清除自己保留的数据。暂不支持账号交互登录、管理组织授权、日历改期和删除或持久化委派发件箱。[模拟服务测试](../tests/Jalium.Works.Tests/MailDelegationTests.cs) 未访问真实组织租户。

### 迁移本地邮件和归档

在「邮件 → 归档迁移」选择文件。窗口中可以核对文件名和数量，按 `Ctrl+O` 更换文件，按 `Ctrl+Enter` 开始。桌面直接打开 MSG、PST 或 MBOX 也会先进入待迁移列表。直接打开单独的 EML 沿用收件箱导入流程。宿主可调用 `MailWorkspace.PreviewMigrationAsync` 打开待迁移列表。

| 来源 | 迁移内容 | 限制 |
| --- | --- | --- |
| EML | 保留原始邮件字节和附件 | 单封最多 32 MB |
| [mboxrd](https://manpages.debian.org/testing/qmail/mbox.5qmail.en.html) | 逐封读取 `From ` 信封行，用字节偏移定位，正文行解除一层 `>From ` 转义 | 扩展名为 .mbox 或 .mbx，每行最多 1 MB。其他同名容器或分隔规则可能不兼容 |
| [MSG](https://learn.microsoft.com/en-us/openspecs/exchange_server_protocols/ms-oxmsg/621801cb-b617-474c-bce6-69037d73461a) | 从复合文件读取普通邮件、收件人及按值保存的附件，转换为 EML | 不启动 Outlook，不追踪外部文件。无法保真转换的嵌入对象、仅含压缩 RTF 的正文和受保护邮件会列为格式受限 |
| [PST](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-pst/c9876f5a-664b-46a3-9887-ba63f113abf5) | 读取未编码、未加密的 Unicode v23 文件，按节点编号定位普通邮件，按 MSG 相同的范围转换 | 不读取受密码保护的存储。邮件统一进入本地归档，不重建文件夹树。索引损坏时跳过该文件，单封数据块损坏时继续下一封 |

```csharp
var mailbox = await MailSdk.OpenWorkspaceAsync(directory, token);
string[] files = [Path.GetFullPath("review.msg"), Path.GetFullPath("team.mbox")];
var result = await mailbox.MigrateArchivesAsync(files, cancellationToken: token);
await using var output = File.Create("migration.json");
await result.WriteJsonAsync(output, CancellationToken.None);
```

每批最多 256 个文件、1 GB，单个邮箱文件上限 512 MB，报告最多 2,000 项。邮箱本身上限 500 封、512 MB。迁移不会执行收件箱规则或发送邮件。每封独立保存，按完整 EML 字节识别重复项，已有邮件保留原文件夹和标记。相同主题或相同 Message-ID 的不同邮件仍可分别导入。不同容器转换出的字节可能不同。

按 `Esc` 停止时保留已写入的邮件，检查 `Cancelled` 和 `LimitReached` 判断是否处理完。达到报告上限时先拆分源归档，再导入未处理部分。按 `Ctrl+S` 导出 JSON。报告只记录文件名、序号、位置、处理结果、说明和对应的本地邮件标识。隔离项保留在原文件内，工作区不留第二份损坏数据。报告含文件名，应和归档一样限制访问。

[SDK 示例](../samples/Jalium.Works.Sdk.Headless/MailMigrationExample.cs) 使用合成 MBOX 验证中间损坏和重复导入。[迁移测试](../tests/Jalium.Works.Tests/MailMigrationTests.cs) 使用程序生成的 MSG 和 PST。尚未用真实 Outlook 导出的文件做互操作验收。

### 收件规则和自动回复

在 `MailWorkspace` 中选择一封邮件，打开「收件规则」。左侧是执行顺序，窄窗口点选一条后进入编辑。按 `Ctrl+S` 保存，`Alt+↑`、`Alt+↓` 调整已保存规则的顺序，`Esc` 返回。切换或退出前会询问是否放弃未保存的编辑。模拟会包含当前编辑，只有「应用到本封」会在确认后对旧邮件执行已保存的本机规则。

| 阶段 | 生效时机 | 能力与限制 |
| --- | --- | --- |
| `Client` | 首次导入到本地收件箱或同步到新邮件时 | 按账户、收发件地址、主题、可见正文和非内联附件筛选。可更改本地文件夹、已读、星标及分类。重复导入不触发。 |
| `Server` | 选定账户的邮件服务器启用脚本并收到邮件时 | 可按收发件地址和主题筛选，设置服务器文件夹、已读、星标和外出自动回复。客户端退出后仍由邮件服务器执行。 |

每个邮箱工作区最多 64 条规则。地址必须完整，收件人同时检查抄送。多个条件同时满足才命中，全部留空则匹配所有新邮件。服务器移动操作要求停止后续处理。每个账户只能启用一条自动回复，可设置 1 至 30 天的重复回复间隔。服务端正文和附件筛选暂未开放。

```csharp
var mailbox = await MailSdk.OpenWorkspaceAsync(directory, token);
var book = await mailbox.GetRulesAsync(token);
var rule = new MailRule(Guid.NewGuid(), "项目周报", MailRuleScope.Client,
    new(SubjectContains: "周报"), new(MailFolder.Archive, Flag: true));
var saved = await mailbox.SaveRulesAsync(book.Rules.Add(rule), book.Revision, token);
var preview = await mailbox.PreviewRulesAsync(messageId, cancellationToken: token);
var history = await mailbox.GetRuleReceiptAsync(messageId, token);
```

`preview.Decisions` 说明当前规则的匹配、跳过和停止原因。`history` 保留本机上一次实际命中时的名称、效果、时间和规则版本，编辑规则不会改写该记录。要重新应用时，先取得邮箱快照，检查模拟结果并征得用户确认，再把规则版本和邮箱版本传给 `ApplyClientRulesAsync`。遇到 `MailRevisionException` 请重新加载并核对变更。

**发布到服务器**　`PrepareServerRulesAsync(accountId, token)` 仅生成 [Sieve 脚本](https://www.rfc-editor.org/rfc/rfc5228.html)和所需扩展清单。用户可以导出脚本自行审核。保存草案和导出都不会连接服务器。请先核对目标文件夹名称和账户，再显式确认发布。宿主将原计划和临时凭证传给 `PublishServerRulesAsync`。默认实现连接 IMAP 同主机的 [ManageSieve](https://www.rfc-editor.org/rfc/rfc5804.html) 4190 端口，验证 STARTTLS 后才使用 PLAIN 或 XOAUTH2。主机不同或端口不开放时可手动部署导出的脚本。

发布过程检查扩展、现有活动脚本和上次读回的内容，拒绝覆盖其他活动脚本或意外变化的同名脚本。写入前先请求语法检查，激活后读回确认。协议没有跨客户端的原子更新保证。连接中断或冲突时请核对邮箱服务端的实际状态。全部停用并发布后保留未激活的脚本。移除本机账户会移除关联草案和本地发布记录，已发布的服务器规则需提前停用。

[自动回复](https://www.rfc-editor.org/rfc/rfc5230.html)由服务器执行。脚本排除本人的邮件、常见列表和自动来信。模拟不发邮件，也无法判断实际投递信封、服务器去重历史或投递结果。界面显示上次确认的部署状态，尚未接入服务器逐封执行日志。可离线运行 [MailRulesExample](../samples/Jalium.Works.Sdk.Headless/MailRulesExample.cs) 检查本地回读及脚本生成。

## 来源授权与读取记录

`WorksSession.SourceAccess` 把一次读取绑定到当前文档、修订和对象。它与附着在同一引擎会话上的编辑器共享。打开、排版和导出已有图片预览或工作簿缓存不请求外部来源。显式调用带来源绑定的查询预览会读取数据。

### 控制一次读取

对于文档中已有的图片链接，调用 `WordSdk.RefreshLinkedPictureAsync`。无窗口宿主没有提供授权回调时，这个入口默认拒绝读取。下例只允许宿主事先选定的图片文件，`chosenPath` 来自宿主的文件选择器。回调针对每个请求重新执行，宿主可在回调内继续征求用户同意。

```csharp
using Jalium.Works.Sdk;
using Jalium.Works.Word;

var access = word.SourceAccess;
string approvedFile = Path.GetFullPath(chosenPath);
long revision = word.GetSnapshot().Revision;
access.AuthorizeAsync = (request, ct) =>
{
    ct.ThrowIfCancellationRequested();
    var scope = request.Record;
    return ValueTask.FromResult(scope.Kind == WorksSourceKind.Picture &&
        scope.Scope == WorksSourceScope.File &&
        scope.DocumentId == word.DocumentId && scope.Revision == revision &&
        scope.ObjectId == pictureId &&
        string.Equals(request.Location, approvedFile, StringComparison.Ordinal));
};
await WordSdk.RefreshLinkedPictureAsync(word, paragraphId, pictureId, revision, token);
foreach (var entry in access.GetHistory())
    Console.WriteLine($"{entry.RequestId:N} {entry.Kind} {entry.Status}");
```

`Location` 只在确认时提供。图片相对路径按当前文档路径解析。Web 地址保留协议、主机、端口和路径，省略查询串与片段。数据库连接不公开连接字符串或 SQL。不要把显示用的地址当成可重新执行的请求。直接调用 `ReadLinkedPictureAsync`、`ReadLinkedSvgPictureAsync` 会读取宿主传入的地址，不经过文档会话。文档中取得的链接应使用上述带会话的刷新入口。

Excel 的 `RefreshExternalLinkAsync` 只调用宿主提供的解析器。解析器负责把读取限制在授权范围内。查询只接受运行时提供的 `WorkbookDataInput`，工作簿中保存的连接定义本身不会触发读取。在没有附加策略时，显式传入解析器、绑定查询来源或选择本地文件表示允许该次操作。设置 `AuthorizeAsync` 后，每次解析、每个依赖来源和每次重试都先经过策略。拒绝其中一个来源时，批量刷新不会写入部分结果。直接传入字节的 `PreviewDataConnectionAsync` 和传入已读取快照的 `ApplyExternalLinkSnapshot` 没有外部读取。

### 取消与历史记录

`GetHistory()` 最多返回 64 条记录，按请求时间倒序排列。记录包含请求、文档和对象编号、修订、来源分类、Web 源站、是否由宿主显式绑定、请求时间、批准时间、结束时间和状态。记录不含路径、查询参数、连接字符串、令牌、数据内容或原始异常。它只存在于内存中，不写入文档或恢复副本。宿主需要长期审计时可自行保存脱敏记录。

每个文档最多同时处理 8 项请求。使用 `access.Cancel(entry.RequestId)` 请求取消指定操作。替换授权策略也会撤销尚未完成的请求。回调应遵守取消令牌。已发出的请求无法撤回，取消或文档修订变更后，迟到的数据不会写回。记录中的 `Completed` 指来源读取完成，编辑提交和文件保存需要单独核对。

默认 Lookless 控件 `Jalium.Works.Sdk.UI.WorksSourceReview` 的模板位于 `Foundation.jalxaml`。换肤时保留 `PART_SourceSurface` 以接收面板状态。编辑器模板使用 `PART_SourceReview`，Excel 的查询面板还使用 `PART_QuerySourceReview`。桌面更新已有图片时显示单次确认，缺少确认界面时拒绝读取。关闭面板、切换会话或释放编辑器都会取消待确认的请求。

## 外部工作簿链接

`ExcelSdk.InspectExternalLinksAsync` 枚举链接、缓存状态和引用位置。以 XLSX 导入的数据可离线计算并显示缓存的可信范围。宿主可调用 `ChangeExternalLinkTarget` 迁移地址，或使用 `RefreshExternalLinkAsync` 显式提供解析回调。回调返回由 `CaptureExternalLinkSnapshot` 生成的快照及来源版本。宿主负责授予读取范围，计算引擎按快照计算。`BreakExternalLink` 按一次事务将受支持的依赖替换为当前值，并支持撤销。[外部链接样例](../samples/Jalium.Works.Sdk.Headless/ExcelExternalLinkExample.cs)

## Word 文档字体

在「页面 → 文档字体」中选取字体文件，或记录找不到指定字体时的替换规则。「分页对照」显示分别仅使用系统字体和应用文档字体时的页数、段落起止页变化、实际字体及未覆盖字符的 Unicode 码位。页面视图、打印、PDF 和 PNG 使用文档字体。连续编辑使用系统字体。

```csharp
WordSdk.EmbedFont(word, await File.ReadAllBytesAsync("Editorial-Regular.ttf"));
WordSdk.SetFontSubstitution(word, "Editorial Display", "Editorial");
var fontTable = WordSdk.GetDocumentFonts(word);
var comparison = await WordSdk.CompareFontLayoutsAsync(word);
Console.WriteLine($"{comparison.SystemFonts.PageCount} → {comparison.DocumentFonts.PageCount}");
```

`EmbedFont` 读取允许可编辑嵌入的静态 TrueType 字形，同一字体族和样式可用新文件更新。字体留在文档内。DOCX 使用 WordprocessingML 字体清单及嵌入关系，JWORK 保留同一份字体资源。可调用 `RemoveEmbeddedFont` 移除选定样式或整个字体族的嵌入资源，向 `SetFontSubstitution` 传入 `null` 可清除规则。保存为 ODT、RTF、HTML 或纯文本时，`PreviewSave` 报告将省略字体资源和规则。[SDK 样例](../samples/Jalium.Works.Sdk.Headless/WordDocumentFontsExample.cs) · [WordprocessingML 字体部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/ea097c57-5794-4624-b08e-017b47051b1d)

## 文档图形

`WordSdk.GetChart` 和 `WordSdk.SetChart` 读写正文图表，更新也可作为 `SetTextChart` 提交。图表是 `TextFigureKind.Chart` 的 `TextFigureNode`，通过 `Chart` 保存系列和分类。DOCX 使用图表部件和缓存。图表数据可随文档嵌入 XLSX，或保留外部工作簿引用。固定页面与桌面使用同一图表几何。[Word 图表样例](../samples/Jalium.Works.Sdk.Headless/WordChartExample.cs)

Word 的 `SetTextFigure`、`GroupTextFigures`、`UngroupTextFigure` 和 `AlignTextFigures` 是修订化编辑。`WordSdk.LayoutFiguresAsync` 查询固定版面位置，用同一组图形变换提供旋转组合的命中测试。DOCX 保存支持类型的 DrawingML 层级和图形中的文字。

`ExcelSdk.SetDrawing` 创建、替换或删除工作表的绘图对象。`GetDrawings` 和 `HitTestDrawing` 按修订读取或定位。绘图与图表共用锚点坐标，插删行列时遵循随单元格移动并缩放、仅移动或固定位置。XLSX 支持常用图形、PNG/JPEG、裁剪和文本框，未建模的绘图内容在受支持的被动关系内可随工作簿往返。

### Word 链接工作簿图表

`WordSdk.LinkChartWorkbookAsync` 接受正文图表的 `figureId`、调用方选定的工作簿路径、工作表名称和矩形范围。首行是系列名称，首列是类别。可从图表的 `WorkbookLink` 查询引用和 `RefreshedAt`。当 `CanRefresh` 为真时，`RefreshChartWorkbookAsync` 按既有的一行或一列直接引用读取所选文件。引用无法解析时可重新绑定范围。

```csharp
await WordSdk.LinkChartWorkbookAsync(word, figureId, workbookPath, "交付",
    new CellRange(new CellAddress(0, 0), new CellAddress(2, 1)));
await WordSdk.RefreshChartWorkbookAsync(word, figureId, workbookPath);
```

打开 DOCX 或 JWORK 时直接显示随文档保存的缓存。显式读取经 `word.SourceAccess` 核准，并在提交时检查文档修订。刷新失败会保留原数据。调用 `WordSdk.EmbedChartWorkbook` 可解除链接、继续编辑现有数据，链接、刷新和嵌入都可撤销。

同源刷新且原生部件可安全定位时，保存会更新 DOCX 内的图表缓存和时间戳，保留关系、公式、版式和图表扩展。对其他变更，保存预检会给出原包保留范围。桌面可从兼容性诊断跳到原图表，在 `WordChartDataPane` 中使用和演示文稿共享的 `ChartWorkbookSourceCard`。两控件均提供可替换的 JALXAML 模板。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/WordLinkedChartExample.cs)

## 公式语言与文字校对

`ExcelSdk.SetLocalizedFormula` 接受 `WorksheetFormulaLocale.EnUs`、`ZhCn` 和 `DeDe`，用规范公式提交编辑。`GetLocalizedFormula` 按修订和语言读取。德语显示常用函数名、本地参数和小数分隔符以及数组常量；字符串、结构化引用和名称作用域保留。桌面公式栏、单元格编辑和命名公式使用编辑器选择的语言。

#### 工作簿引用样式

在公式栏右侧选择 A1 或 R1C1。公式栏、格内编辑、名称框、列标题和公式查找会使用工作簿的引用样式。R1C1 的括号偏移以公式所在单元格为基准，绝对序号从 1 开始。德语公式使用 Z 和 S，名称框使用 R 和 C。

`ExcelSdk.SetReferenceStyle` 提交可撤销的设置变更。`GetReferenceStyle`、`GetCellFormula` 和 `LocateCellReference` 可按修订读取。`SetCellFormula` 按当前工作簿的样式解析输入并提交单元格编辑。`GetLocalizedFormula` 和 `SetLocalizedFormula` 提供以 A1 为基础的语言转换接口。XLSX 和 JWORK 保存引用样式，复制、剪切、插入和删除通过规范引用更新公式。 [无窗口引用示例](../samples/Jalium.Works.Sdk.Headless/ExcelReferenceStyleExample.cs) · [Excel 引用样式](https://learn.microsoft.com/en-us/office/vba/api/excel.application.referencestyle)

`WordSdk.ProofreadAsync` 返回带文档、修订、段落和字符范围的建议。宿主可用 `IWordProofingProvider` 提供拼写、语法、自动更正、同义词和语言检测。建议通过 `WordSdk.AcceptProofingSuggestion` 进入可撤销的文档编辑，校验当前修订和原文，维护现有批注锚点。Word 默认提供有限的离线规则；宿主可通过字典流接口读取和保存个人词典。

## Word 链接图片

`WordSdk.InsertLinkedPicture` 在正文的 UTF-16 位置插入链接 PNG 或 JPEG。尺寸以磅为单位，可同时传入原始预览字节。链接接受文件路径、HTTP(S) 地址或相对于文档目录的路径。`ReadLinkedPictureAsync` 显式读取来源，`UpdateLinkedPicture` 写入新预览并可更换地址，`EmbedLinkedPicture` 将现有预览转为嵌入图片。更新和嵌入都可撤销。

```csharp
var source = new Uri(Path.GetFullPath("plan.png")).AbsoluteUri;
var preview = await WordSdk.ReadLinkedPictureAsync(source);
WordSdk.InsertLinkedPicture(word, new TextRangePoint(paragraphId, 0), source,
    width: 144, height: 90, preview: preview, alternateText: "平面图");
```

DOCX 使用外部图片关系和可选的嵌入预览，ODT 在同一图片边框内记录链接和可选的替代预览。JWORK 保存同一模型。打开、排版和导出时使用现有预览，缺少预览的图片按原尺寸占位。ODT 图片以物理长度存储裁剪边缘。缺少预览时，原裁剪可随 ODT 或 JWORK 保存，更新图片后转换成百分比。 [DOCX 图片引用](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.blip) · [ODF 图片元素](https://docs.oasis-open.org/office/OpenDocument/v1.3/OpenDocument-v1.3-part3-schema.html#element-draw_image)

### SVG 和图片外观

`SvgImageAsset.OpenAsync` 读取并验证原始 SVG。`WordSdk.InsertSvgPicture` 接收以磅为单位的显示尺寸，也可传入外部地址和供旧版应用使用的 PNG 或 JPEG 预览。使用 `InsertLinkedSvgPicture` 可先保存带尺寸的链接占位，随后用 `ReadLinkedSvgPictureAsync` 和 `UpdateLinkedSvgPicture` 更新矢量源。图片对象上的 `Opacity` 接受 0 至 1，默认完全不透明。

DOCX 将 SVG 保存为原生图片扩展，ODT 可在相同边框中保存 SVG 和兼容预览。支持的路径、形状、变换和纯色绘制以矢量形式进入 PDF。使用当前渲染器未支持特性的 SVG 时，编辑器显示已有预览并保留通过验证的原件。 [DOCX SVG 扩展](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/2451f45e-5d77-4661-86d1-0a017fced779) · [ODF 图片与边框](https://docs.oasis-open.org/office/OpenDocument/v1.3/OpenDocument-v1.3-part3-schema.html#element-draw_frame)

用 `WordSdk.SetPictureColor` 调整正文图片的亮度、对比度和灰度。亮度和对比度取值为 −1 至 1。传入默认值还原原色。设置随 DOCX、ODT 和 JWORK 保留，链接预览更新时也会保留原有色彩设置。 [DrawingML 亮度和对比度](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.luminanceeffect) · [ODF 图片色彩属性](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html#attribute-draw_color-mode)

```csharp
WordSdk.SetPictureColor(word, paragraphId, pictureId, new PictureColorAdjustments(
    Brightness: .15, Contrast: -.2, Grayscale: true));
```

## Word 文件与模板

`WordSdk.OpenAsync` 根据主部件识别 DOCX、DOCM、DOTX 和 DOTM。`WorksSession.SourceFormat` 返回实际格式。使用 `SaveAsync` 或 `SaveCopyAsync` 写入所选格式。桌面可从模板页的「从本地模板新建」打开 DOTX、DOTM 或 DOT，SDK 可从路径调用 `CreateFromTemplateAsync`，也可用 `CreateFromTemplate` 从已打开的模板会话创建文档。

```csharp
await using var document = await WordSdk.CreateFromTemplateAsync("Review.dotm");
const string output = "Quarterly Review.docx";
var preview = document.PreviewSave(output);
if (!preview.RequiresConfirmation && !preview.RequiresNewDestination)
    await document.SaveAsync(output);
else
    foreach (var notice in preview.Notices)
        Console.WriteLine(notice.Message);
```

新文档继承受支持的内容、样式与版式，并获得独立文档标识。模板的 VBA 项目留在模板文件中。直接打开 DOCM 或 DOTM 时，`TextDocument.VbaProject` 提供原始项目及补充数据字节，写入 DOCM、DOTM 或 JWORK 可保留两者。`EXPORT-DOC-VBA` 提示无宏格式会省略这些数据。Works 将 VBA 作为文件内容处理，宏执行由支持 VBA 的宿主负责。 [Word 文件类型](https://learn.microsoft.com/en-us/office/compatibility/xml-file-name-extension-reference-for-office) · [VBA 补充数据部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-offmacro2/eda1154f-a71a-42f2-9c2f-42cf7e76c181)

同格式保存时，`DOC-PACKAGE-PRESERVED` 表示可以在原包写入正文和表格中已有纯文本段落的修改。用 `WordSdk.PreviewReplace` 和 `WordSdk.ApplyReplace` 替换文字可沿用已有字符格式。对包含单个段落的单元格，`WordSdk.SetTableCellText` 可填入或清空文字，合并格按其首格更新。原包保留表格网格、合并关系、嵌套位置、页眉页脚、VBA 及未涉及的部件。Strict DOCX 沿用原方言。 [WordprocessingML 表格单元格](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablecell?view=openxml-3.0.1)

在 Transitional Word 包中，粘贴到普通正文段落的图形与内嵌数据图表可随原包保存。正文段落可以在同次编辑中新增。保存为图表添加独立的工作簿与原生关系，保留已有绘图、VBA 和无关关系。之后可以修改同一锚点的普通正文文字，绘图标记会原位保留。特殊域容器、原生绘图结构变更与 Strict 包沿用保存预检。

`ReplaceParagraphs` 可在保留现有顺序和锚点的前提下插入、删除、拆分和合并正文中的普通段落。保留现有段落的 `Id`，为新增段落分配新 `Id`。沿用现有 `TextListAssignment` 可继续原生编号。连续保存会更新正文位置映射，并保留表格和分节已有的标识。 [WordprocessingML 正文](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.body?view=openxml-3.0.1)

源包级数字签名、分节或表格结构变化以及需要重建的复杂段落走兼容性预览。使用含宏格式重建时可保留识别到的 VBA 项目与补充数据。`DOC-VBA-SIGNATURE` 提示重建文件会省略未验证的 VBA 签名。

## 旧版 Word 文档和模板

`WordSdk.OpenAsync` 可从路径或流识别 Word 97–2003 的二进制 DOC 和 DOT。`SourceFormat` 返回 `DocumentFormat.Doc` 或 `DocumentFormat.Dot`。导入后的正文和表格沿用 Word SDK 的编辑命令。可迁移的结构包括样式、编号、跨段书签、超链接、页眉页脚、分节分栏、行内 PNG 和 JPEG、横纵合并及嵌套表格。 [Microsoft Word 二进制格式](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-doc/)

`SaveCopyAsync` 可逐字节复制未编辑的旧文件。已编辑的 DOC 或 DOT 返回 `DOC-BINARY-CONVERT`，并要求另选保存格式。迁移到 DOCX 或 JWORK 前用 `PreviewSave` 显示转换差异，用户确认后传入 `SaveOptions(AllowLoss: true)`。浮动对象、旧式脚本、审阅记录、脚注尾注和文档属性随源文件保留。加密文件需要先解密。 [DOC 回归用例](../tests/Jalium.Works.Tests/BinaryWordTests.cs)

~~~csharp
await using var session = await WordSdk.OpenAsync("Quarterly.doc");
var edits = WordSdk.PreviewReplace(session, new("budget"), "forecast");
WordSdk.ApplyReplace(session, edits);
var preview = session.PreviewSave("Quarterly.docx");
foreach (var notice in preview.Notices)
    Console.WriteLine(notice.Message);
if (!preview.RequiresConfirmation && !preview.RequiresNewDestination)
    await session.SaveAsync("Quarterly.docx");
~~~

## OpenDocument 文字文档

用 `WordSdk.OpenAsync` 打开 ODT，也可通过 `WordSdk.OpenAsync(Stream, WorksOpenOptions)` 按包媒体类型识别。使用同一套段落、查找替换、编号和表格命令编辑。可通过 `.odt` 保存路径写回，或向 `SaveCopyAsync` 传入 `DocumentFormat.Odt`。本格式保留段落与字符样式、合并和嵌套表格、包内 PNG 与 JPEG、文字链接以及页眉页脚。正文浮动图片可保留段落或字符锚点、绝对偏移和对齐、四边间距、包围及层次、裁剪和旋转。锁定位置与 LibreOffice 的重叠设置随图像保存。使用 `PreviewSave` 查看固定物理页锚点、复杂轮廓、修订及扩展内容涉及的限制。未编辑的原包可逐字节复制。写出的文档采用 ODF 1.3。 [OpenDocument 包规范](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part2-packages/OpenDocument-v1.3-os-part2-packages.html) · [OpenDocument 文档结构](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html)

ODT 使用主页面样式、正文分区和分栏属性保存多节纸张、页边距、分栏、页码重启及各节页眉页脚。奇偶页分节用节首使用的左页或右页样式表示，后续页使用常规页样式。Works 重开时根据节起点记录恢复链接前节及独立的空白页带，且优先读取外部应用对原生样式的内容修改。Microsoft Word 16 打开与重存验证保留了纸张、分栏、页码重启和不同首页内容。该版本重存时会将奇偶页起始转为普通换页。 [分节 SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordPageBandExample.cs) · [ODF 页样式](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html)

## RTF 文字文档

使用 `WordSdk.OpenAsync` 打开路径或流。SDK 按 RTF 文件头识别内容，读取 Unicode、常用旧代码页、段落与字符样式、编号、链接、书签、页眉页脚、行内图片及表格。目标扩展名为 `.rtf` 时，`SaveAsync` 写入原生 RTF。写入流时使用 `SaveCopyAsync(output, DocumentFormat.Rtf)`。

~~~csharp
await using var session = await WordSdk.OpenAsync("review.rtf");
var edits = WordSdk.PreviewReplace(session, new("budget"), "forecast");
WordSdk.ApplyReplace(session, edits);
var save = session.PreviewSave("review.rtf");
if (!save.RequiresConfirmation)
    await session.SaveAsync("review.rtf");
~~~

RTF 读写支持连续、下一栏、下一页、奇数页和偶数页分节。各节保留纸张、页边距、分栏、行号、页码重启、页眉页脚及链接前节设置。独立的空页眉或页脚会遮盖上一节的内容。涉及文字网格、页面装饰、浮动图片、复杂域、嵌入对象和审阅信息时，`PreviewSave` 报告转换差异。对外部文件，确认后可另存编辑副本，源文件留作完整记录。未编辑的 RTF 支持原样复制。 [Microsoft RTF 规范](https://officeprotocoldoc.z19.web.core.windows.net/files/Archive_References/%5BMSFT-RTF%5D.pdf) · [分节回归用例](../tests/Jalium.Works.Tests/RichTextSectionTests.cs)

## HTML 文字文档

`WordSdk.OpenAsync` 可通过路径或流打开 HTML 文档，从内容识别标准网页和常见片段。桌面的「打开」和「另存为」支持 `.html` 与 `.htm`。标题层级、段落、文本格式、书签、链接、列表及合并与嵌套表格进入原生编辑模型。读取内嵌样式表中的简单选择器及行内 CSS。打开本地文件时可读取同一目录及子目录内的 PNG、JPEG 和 GIF，流输入可使用内嵌图片。GIF 导入为 PNG，动画使用首帧。

~~~csharp
await using var session = await WordSdk.OpenAsync("operations.html");
WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("Draft"), "Reviewed"));
var preview = session.PreviewSave(DocumentFormat.Html);
if (!preview.RequiresConfirmation)
    await session.SaveAsync("operations-reviewed.html");
~~~

`SaveCopyAsync(output, DocumentFormat.Html)` 生成自包含 UTF-8 网页，保留受支持的可编辑结构和图片。也可保存为 DOCX 或 JWORK。兼容性报告列出交互内容、外部样式、无法取得的图片以及 Word 的分页、审阅和对象属性等转换差异。 [SDK 样例](../samples/Jalium.Works.Sdk.Headless/WordDocumentHtmlExample.cs) · [HTML 标准](https://html.spec.whatwg.org/)

支持 Microsoft Word 筛选网页中的 GB2312/GB18030 编码、常用标题和带专用缩进标记的数字列表，附图可从网页资源子目录读入。 [Word 保存格式](https://learn.microsoft.com/en-us/office/vba/api/word.wdsaveformat) · [网页字符编码](https://encoding.spec.whatwg.org/#gb18030-decoder)

## Word 查找与替换

`WordSdk.Find` 返回精确的源文本、UTF-16 偏移、上下文和段落、单元格或附属内容的稳定标识。`WordSearchOptions.Scope` 可组合正文、表格、页眉页脚、脚注尾注、批注、文本框和艺术字。`Selection` 可限定一个或连续多个段落和单元格。`Format` 筛选文字的有效粗体、斜体或下划线，可单独使用，也可和关键词组合。

```csharp
using Jalium.Works.Word;

await using var session = await WordSdk.OpenAsync("review.docx");
var options = new WordSearchOptions("草稿", Scope: WordSearchScope.Body | WordSearchScope.Tables);
var preview = WordSdk.PreviewReplace(session, options, "终稿");
foreach (var row in preview.Replacements)
    Console.WriteLine($"{row.Match.Location.Label}  {row.Match.Text}  {row.BlockedReason ?? row.Replacement}");

WordSdk.ApplyReplace(session, preview);
```

普通文字、`*` 与 `?` 通配符和 .NET 正则表达式都使用字面替换。开启全半角匹配时，正则针对已折叠的英文字符、空格和片假名编写，返回的匹配仍是源文本。普通查找以段落或附属内容片段为单位。批量操作可同时更新多处段落和多个表格。域、结构化对象和受限制的文字会在预览中标明原因。文档修订变化会使预览失效，成功的批量替换对应一个撤销步骤。

启用 `WordSearchOptions.AcrossParagraphs` 后，查找可匹配同一正文区域或一个单元格内的多个段落。文字和通配符模式用 `^p` 或 `^13` 匹配段落标记，用 `^l` 或 `^11` 匹配手动换行，用 `^^` 匹配字面脱字符。正则以 `\n` 匹配段落标记。替换文本可用相同标记指示拆段或手动换行。通过 `WordSearchMatch.SourceRange` 获取起止段落 ID 和 UTF-16 偏移。不同段落的命中提供 `EndParagraph`，用于区分段落边界和段内换行。 [Microsoft Word 特殊字符查找](https://learn.microsoft.com/en-us/office/vba/api/word.find.execute2007)

```csharp
var options = new WordSearchOptions("上半段^p下半段", Scope: WordSearchScope.Body | WordSearchScope.Tables)
{
    AcrossParagraphs = true
};
var preview = WordSdk.PreviewReplace(session, options, "合并后的段落");
WordSdk.ApplyReplace(session, preview);
```

在 Word 的连续编辑和页面视图中，可用 `Ctrl+F` 查找或用 `Ctrl+H` 打开替换。页面视图也提供「查找」按钮。结果将命中文字与前后文分开显示。点击正文或单元格结果可定位具体文字，位于表格中的命中使用固定页面显示。选择「当前选区」后，搜索以打开查找时的选区为准，支持跨页、矩形和多段选区。修订变化后可重新选择范围。

在 SDK 中，可把 `WordPageTextLayout` 创建的选区交给 `PageSelection`。接触或重叠的选区按并集计算。跨段匹配要求选区包含相应的段落标记，独立的段内选区可以分别查找。全字匹配同时核对源文本边界，返回原文中的 UTF-16 偏移。

```csharp
var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
var selection = page.SelectRectangle(new LayoutRect(72, 96, 180, 56));
var options = new WordSearchOptions("草稿") { PageSelection = selection };
var preview = WordSdk.PreviewReplace(session, options, "终稿");
WordSdk.ApplyReplace(session, preview);
```

## JWORK 保留原件的模式升级

`WorksSdk.PreviewNativeMigrationAsync` 返回文件的包模式、模型模式和输入摘要。`UpgradeNativeAsync` 复核原件后在新的目标路径原子生成升级副本。旧包可正常读取。保存编辑过的旧包时，用 `WorksSession.PreviewSave(path).RequiresNewDestination` 判断是否需要新路径。未知包版本、未知模型字段和重复 JSON 成员会返回诊断，保护原内容。

## 无窗口计算和导出

添加 `Jalium.Works.Excel` 后，宿主可以通过 `ExcelSdk` 打开本地工作簿，或传入由宿主管理的输入流。下面计算指定修订的单元格，并把同一修订导出为 PDF。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Excel;

await using var session = await ExcelSdk.OpenAsync("budget.xlsx", cancellationToken);
var snapshot = session.GetSnapshot();
var workbook = ExcelSdk.GetDocument(session, snapshot.Revision);
var address = new CellAddress(0, 0);
var result = await session.CalculateAsync(workbook.Sheets[0].Id,
    new CellRange(address, address), snapshot.Revision, cancellationToken);
Console.WriteLine(result.Cells[0].Display);

await using var output = new FileStream("budget.pdf", FileMode.CreateNew);
await session.ExportAsync(output, "Budget", snapshot.Revision, cancellationToken: cancellationToken);
```

序号从零开始的 `CellAddress` 对应工作表行列。固定布局 API 的页码从一开始，几何以页面左上角为原点，以点为单位。发布样例通过 NuGet 包完成创建、计算和导出。[无窗口示例程序](../samples/Jalium.Works.Sdk.Headless/Program.cs)

`SortRows` 可以添加到 `ApplyRequest.Edits`。键使用从零开始的绝对列索引，排序范围内的整条记录一起移动，相同键保留原有相对顺序。可指定首行为标题。空白键留在末尾，文本按不区分大小写的序数规则比较，单次处理最多 20,000 个单元格及 8 个键。选区以外的公式继续按原单元格地址读取。

`SetFrozenPane` 接受需固定的顶部行数和左侧列数，并随 XLSX 或 JWORK 保存。窗格保持同一语义坐标，用户缩放或调整可见空间时，网格为未冻结区域保留至少一行及一列。

`SetWorkbookName` 可以创建或更新工作簿级和工作表级名称，`DeleteWorkbookName` 按标识移除名称。定义用 `WorkbookDefinedName` 表示，`WorksheetId` 为空时作用于整个工作簿。单元格公式优先查找同表名称，可用工作表前缀引用其他表的局部名称。工作簿级定义中的非限定名称保持工作簿作用域。使用 `ExcelSdk.RenameDefinedName(session, definitionId, name, expectedRevision)` 或 `RenameWorkbookName` 重命名已有定义。重命名保留标识和作用域，并在一次可撤销的编辑中更新单元格公式、其他名称、表格公式、图表、条件格式和数据验证。发生名称遮蔽时，Works 按需使用工作表前缀或 `[0]!` 保持原有绑定。源 XLSX 中可匹配的定义及引用可原位更新。 [Excel 名称作用域](https://support.microsoft.com/en-us/excel/names-in-formulas)

### Excel 自定义函数

在宿主程序中用 `ExcelCustomFunction` 声明函数，将声明和允许调用的名称交给 `ExcelFunctionSet`。注册后默认没有执行权限。应用负责根据当前用户和工作簿决定授权范围。对含有不可信内容的工作簿，请仅授权能处理任意来源参数的函数。

下面的示例要求当前工作表的 A1 是数值、B1 是 `=DEMO.DOUBLE(A1)`、C1 是 `=B1+1`。普通读取、打开、自动重算、导出和绘制不会调用宿主代码。只有显式请求会运行回调。

```csharp
var functions = new ExcelFunctionSet([
    new("DEMO.DOUBLE", [ExcelFunctionParameter.Number],
        static (args, token) => new(FormulaValue.Numeric(args[0].Values[0].Number * 2)),
        IsPure: true)
], ["DEMO.DOUBLE"], new() { Timeout = TimeSpan.FromSeconds(2) });

var sheet = ExcelSdk.GetDocument(session).Sheets[0];
var report = await ExcelSdk.RecalculateFunctionsAsync(session, functions, cancellationToken);
var results = await session.CalculateAsync(sheet.Id, new(new(0, 1), new(0, 2)),
    report.Revision, cancellationToken);
Console.WriteLine(results.Cells[1].Display);
ExcelSdk.ClearFunctionResults(session);
```

为 `ExcelEditor` 绑定 `SdkSession` 后调用 `editor.SetCustomFunctions(functions)`，即可在「公式」的计算面板展示已授权的函数和运行、取消、清除命令。切换会话后需要重新设置。宿主调用 `ExcelSdk.RecalculateFunctionsAsync` 产生的结果也会显示在同一 SDK 会话绑定的编辑器中。更换集合前应先撤销不再适用的授权并清掉旧结果。设置为 `null` 可移除编辑器的函数入口。桌面应用提供 `WORKS.NARROW(text)` 和 `WORKS.WIDE(text)` 两个本地转换函数。

#### 参数、依赖和结果

- 名称由至少两个以英文句点分隔的标识符组成，各段以英文字母起始，后续可含英文字母、数字及下划线。最多 128 个字符，忽略大小写，不能覆盖内置函数。工作簿和工作表里已有的名称及局部绑定优先。用 `functions.GetFormulaHint` 查询尚未提交的参数提示，不执行函数。
- 每个集合最多注册 256 个函数，每个函数最多 32 个固定参数。`Number`、`Text`、`Boolean` 严格匹配单个值，`Scalar` 也可接收空白，`Range` 接收矩形区域。参数为只读的 `WorkbookArrayResult`，按行优先排列。引用中的错误在进入宿主前传播。函数返回单个有限数值、文本、布尔值或空白，可以供跨表引用、其他函数和动态数组继续计算。
- 无论同步还是异步，回调都通过 `ValueTask<FormulaValue>` 返回。仅在结果完全取决于参数时声明 `IsPure`。同一代中纯函数可复用参数类型、形状、顺序与内容相同的成功结果。非纯函数将不同单元格和表达式中的不同调用位置分开。计算可能重新遍历表达式，请避免在回调中修改工作簿或执行不可撤回的操作。
- 每轮以一个不可变修订和同一次时钟采样计算。即使是手动计算模式，运行也会显式求值。新一轮开始时撤下前一轮结果。编辑、撤销、清除结果或关闭会话都会使在途结果失效。取消不会发布半份结果。函数计算不增加修订、撤销记录或持久化缓存。XLSX 和 JWORK 重新打开后需由宿主再次授权并运行。
- 同一份结果用于网格、数值显示、选区统计、溢出范围、公式审计、图表和复制。网格把尚未执行且没有旧缓存的直接调用标成「待运行」，原始计算查询仍可读到 `#NAME?`。未授权或未注册的函数不会得到这个提示。
- `ExcelFunctionReport` 包含世代、修订、求值公式数、调用数、复用数和至多 100 条问题。问题记录函数名、工作表标识、地址和原因。未授权、超时、宿主失败和超出预算分别显示 `#BLOCKED!`、`#BUSY!`、`#CONNECT!`、`#LIMIT!`。参数数量或类型不合时返回 `#VALUE!`。未注册的函数沿用原有的未知函数处理。

#### 执行边界

默认每次调用限时 5 秒，整轮限时 60 秒，最多 1,024 次调用、100,000 个参数值、1,000,000 个输入输出文本字符。通过 `ExcelFunctionLimits` 可调整。单次超时仅影响依赖该结果的公式，整轮超时抛出 `TimeoutException` 并放弃整轮。宿主应响应取消令牌。每个集合最多同时保留四个仍在执行的回调，忽略取消的回调在实际结束前会持续占用名额。

当前支持进程内静态注册的可信代码。运行时限控制等待和结果发布，不能强制停止任意代码。未实现不可信插件的进程沙箱、原生 XLL、COM 或 Web 加载项执行。自定义结果只供会话的计算查询和编辑器预览使用，打印和固定版式导出不带入这些临时结果。

[无窗口异步示例](../samples/Jalium.Works.Sdk.Headless/ExcelCustomFunctionExample.cs) · [嵌入编辑器](../samples/Jalium.Works.Sdk.Embedded/SampleWindow.jalxaml.cs)

### Excel 计算模式与重算

`ExcelSdk.SetCalculationModeAsync` 设置工作簿的自动计算、手动计算或除模拟运算表外自动计算模式。进入手动模式时会记录当前公式结果。编辑后，`WorksSession.CalculateAsync` 继续返回最近结果，并通过 `NeedsRecalculation` 和 `ResultOrigin` 提供待重算状态与结果来源。新增的公式在首次重算前显示空白。

```csharp
await ExcelSdk.SetCalculationModeAsync(session, WorkbookCalculationMode.Manual, cancellationToken);
await ExcelSdk.RecalculateAsync(session, worksheetId, cancellationToken, progress);
var results = await session.CalculateAsync(worksheetId, range, cancellationToken: cancellationToken);
```

省略 `worksheetId` 会重算整本工作簿。指定工作表时，计算可以读取跨表依赖，并更新指定工作表的缓存。进度回调报告处理的公式数。取消和编辑冲突会丢弃尚未提交的计算结果。可以为重算传入 `TimeProvider`，固定 `NOW`、`RAND` 和 `RANDARRAY` 的采样时间及随机结果。大型独立工作表可并行计算。

JWORK 保存每个结果的公式、来源和计算修订。XLSX 保存计算模式、公式缓存与工作簿级待重算标志。手动模式中，另存生成的 XLSX 由用户显式重算。除模拟运算表外自动模式会重算普通公式，运算表保持上次结果，直到执行显式重算。

#### 以显示精度计算

在桌面「公式计算」窗格确认启用。已有的可编辑数值和后续输入按各自的数字格式舍入。公式结果按所在单元格的格式舍入后供其他公式使用，溢出区域按每个结果格的格式处理。支持小数、百分比、科学计数、分数和缩放格式。常规、日期和时间格式保留原数值。

`ExcelSdk.GetPrecisionAsDisplayed` 可按修订读取设置。`SetPrecisionAsDisplayed` 接受预期修订号，在一次编辑中更新工作簿设置和受影响的值。撤销会恢复启用前的数据。关闭后沿用已舍入的常量，公式在下次计算时恢复完整精度。手动计算模式保留缓存和待重算状态。XLSX 使用 `calcPr` 的 `fullPrecision` 属性保存设置，JWORK 保存同一设置。 [无窗口精度示例](../samples/Jalium.Works.Sdk.Headless/ExcelDisplayedPrecisionExample.cs) · [Excel 舍入精度](https://support.microsoft.com/en-gb/excel/set-rounding-precision)

### Excel 模拟运算表

`ExcelSdk.SetDataTable` 接收带顶行和最左列的矩形区域。行输入格使用顶行的试算值，列输入格使用最左列的试算值。单变量表可用一排或一列公式比较同一输入的不同结果。双变量表把一条公式放在左上角，并为每一对输入生成结果。

```csharp
var range = new CellRange(new CellAddress(2, 3), new CellAddress(6, 5));
ExcelSdk.SetDataTable(session, worksheetId, Guid.NewGuid(), range,
    rowInput: new CellAddress(3, 1), columnInput: new CellAddress(4, 1));
var table = ExcelSdk.GetDataTables(session, worksheetId)[0];
var results = await session.CalculateAsync(worksheetId, table.Output, cancellationToken: cancellationToken);
```

模拟输入只用于隔离的计算快照。结果格支持格式编辑、查询和复制为值，输入与结果关系可通过桌面面板或命令修改。删除运算表会保留标题及单元格格式，操作可撤销。XLSX 使用原生 `dataTable` 公式区域，JWORK 另外保存缓存来源与修订。ODS、XLS 和分隔文本输出显示值，保存预览会列出差异。 [Excel 模拟运算表布局](https://support.microsoft.com/en-us/excel/calculate-multiple-results-by-using-a-data-table)

### Excel 规划求解

假设产品甲和乙每件分别带来 40 和 30 的收益。第一条生产线还剩 100 小时，做一件甲需 2 小时，乙需 1 小时。第二条生产线还剩 80 小时，做一件甲需 1 小时，乙需 2 小时。用下面这组数据可以核对求解、写入和撤销。

| 单元格 | 填入内容 | 用途 |
| --- | --- | --- |
| D8、E8 | 各填 0 | 甲、乙的生产数量 |
| F8 | `=40*D8+30*E8` | 总收益 |
| F9、G9 | `=2*D8+E8` 和 100 | 第一条线的用量与上限 |
| F10、G10 | `=D8+2*E8` 和 80 | 第二条线的用量与上限 |

选中 F8，打开「数据 → 规划求解」，选择「最大值」。把可变单元格设为 `D8:E8`，保留「非负」，添加 `F9:F10 ≤ G9:G10`。点击「开始求解」，应看到甲 40 件、乙 20 件，收益 2200，两条线的用量分别为 100 和 80。「调整条件」保留参数并放弃预览。「写入方案」在一个事务内更新两个输入，按一次 Ctrl+Z 即可恢复。

多块输入区域用逗号分隔。右侧可填固定数字、百分比、单个单元格或与左侧同等大小的区域。对部分变量设置整数或 0/1 限制时，将它们填在单独一条约束的左侧并选择类型。桌面窗格作用于当前工作表。SDK 可将不同可见工作表中的变量、目标和约束放在同一个模型中。

```csharp
WorksheetFormulaCell At(int row, int col) => new(sheetId, new(row - 1, col - 1));
var request = new WorkbookSolverRequest(At(8, 6), WorkbookSolverObjective.Maximize,
    [new(At(8, 4)), new(At(8, 5))],
    [new(At(9, 6), WorkbookSolverRelation.LessOrEqual, Right: At(9, 7)),
     new(At(10, 6), WorkbookSolverRelation.LessOrEqual, Right: At(10, 7))],
    Options: new(Tolerance: 1e-7, TimeLimit: TimeSpan.FromSeconds(5), IncludeReport: true));
var preview = await ExcelSdk.PreviewSolverAsync(session, request, cancellationToken: token);
var result = preview.Result;
if (result.ProvenOptimal && preview.CanApply && confirm)
    ExcelSdk.ApplySolver(session, preview);
else
    preview.Cancel();
```

预览绑定原会话和修订。应用前会按工作表保护、数据验证和溢出规则复核，再用工作簿引擎检查目标与每条约束。预览期间发生编辑需要重新求解。手动计算工作簿的试算使用重新计算的值，写入后仍遵守原计算模式。

勾选「生成报告工作表」或设置 `IncludeReport: true` 可从 `result.Report` 查看即将插入的工作表。报告记录方法、容差、目标、界、变量范围和约束结果。点击「写入方案」时输入和报告一起落入工作簿，一次撤销即可恢复。报告为静态值，后续编辑不会改写历史结果。若工作簿禁止新增工作表，或新增报告会影响目标、约束的计算值，请取消该选项再求解。当前不保存可再次运行的求解模型。

| 方法 | 结果如何解读 |
| --- | --- |
| 自动 | 解析目标和约束的引用链，确认线性后使用线性规划，否则尝试局部搜索。 |
| 线性规划 | 支持数字、引用、加减、常数缩放、百分比、SUM 及可展开的 SUMPRODUCT。按输入数字的往返十进制表示建立有理数模型。整数和二元变量使用[分支定界](https://kitchingroup.cheme.cmu.edu/discopt/notebooks/tutorial_milp.html)。只有模型最优性已确定且重算通过时，`ProvenOptimal` 才为真。 |
| 局部搜索 | 在工作簿副本上按单个或成对输入试算。优先满足约束，再改善目标。找到的可行解没有全局最优保证。未找到可行解也不能据此断定无解。 |

`BestBound` 在最大化时给出上界，最小化时给出下界。中途停止时这个界可能仍来自初始松弛。只有 `Assignments` 中的值已通过重算，不能把界当作可写入的方案。指定值模式检查 `TargetReached`。通过 `Checks` 可逐条读取左值、右值和超限量。若已达到预算，先检查 `Status`、`Message` 与 `CanApply`，再决定是否接受已复核的可行解。

单个模型支持最多 32 个变量和 128 条展开后的约束。变量默认下限为 0，传入 `Minimum: null` 可允许负数。绝对容差范围为 1E-10 至 0.01，默认求解 10 秒，最长 60 秒。时钟或随机值依赖、以显示精度计算的工作簿均不接受。极大系数、复杂公式或大型整数模型可能触及计算预算。

[整数生产计划示例](../samples/Jalium.Works.Sdk.Headless/ExcelSolverExample.cs)检查整数最优值、报告保存、XLSX 重开和一次撤销。目标、可变格和约束的术语可参阅 [Microsoft Excel 规划求解说明](https://support.microsoft.com/en-us/excel/define-and-solve-a-problem-by-using-solver)。Works 使用自己的求解器。

### Excel 数据分析

把三批测量值分别放在 A、B、C 列，第一行填批次名称，下面五行填数值。选中 `A1:C6`，打开「数据 → 数据分析」，选择「单因素方差分析」，按列分组并勾选「每组首项为标签」。点击「预览分析结果」，切换结果表或使用左右箭头查看各行。点击「插入报告工作表」才会修改工作簿。报告保留方法、源区域、版本、分析选项和数值结果。源数据变化后需重新运行。

[可运行示例](../samples/Jalium.Works.Sdk.Headless/ExcelAnalysisExample.cs)使用 [NIST 单因素方差分析样本](https://www.itl.nist.gov/div898/handbook/prc/section4/prc433.htm)。结果为 F ≈ 9.591107，右尾 p ≈ 0.00324822。给定打开的工作簿会话 `session` 和源表 `sheet`，无界面调用如下。

```csharp
var request = new ExcelAnalysisRequest(sheet.Id, new(new(0, 0), new(5, 2)),
    ExcelAnalysisTools.OneWayAnova, new(Labels: true, Alpha: 0.05));
var preview = await ExcelSdk.PreviewAnalysisAsync(session, request, cancellationToken: token);
Console.WriteLine(preview.Report.Output.Summary);
if (preview.CanApply)
    ExcelSdk.ApplyAnalysis(session, preview);
else
    preview.Cancel();
```

预览在后台读取指定版本的快照，重新计算输入公式，不修改原表。可通过取消令牌停止计算。预览只能在原会话和原版本插入一次，可用一次撤销移除整张报告表。只读或结构受保护时可查看结果。报告内容可保存到 XLSX，原分析任务不会随文件自动重跑。

| 工具 | 数据与参数 |
| --- | --- |
| 描述统计、直方图频数表 | 各组独立忽略空白。描述统计给出样本标准差、偏度、超额峰度和均值区间。等宽分箱取 1 至 256 箱，内部分界值归入左箱。 |
| 相关系数、协方差 | 只用全部组都有数值的观测，分别计算 Pearson 相关和总体协方差。 |
| 线性回归 | 首组是 Y，其余组是 X。完整观测参与含截距的最小二乘拟合，用中心化和缩放后的 Householder QR 分解求解。报告包括调整 R²、系数区间、方差分析及可选的逐项残差。系数无法唯一确定时停止。 |
| 单因素、双因素方差分析 | 单因素允许不等样本量。双因素要求完整的平衡数据，每块连续观测数由 `RowsPerSample` 指定。值为 1 时不单独估计交互作用。 |
| 配对、等方差、异方差 t 检验，双样本方差 F 检验 | 配对按位置排除不完整的观测对，独立样本各自排除空白。均值差取第一组减第二组，默认假设差为 0。Welch 保留小数自由度。检验报告列出双尾概率，默认 α 为 0.05。 |
| 移动平均、指数平滑 | 要求完整序列。移动平均包含本期，窗口不足留空。指数平滑以首项为初值，`SmoothingFactor` 是本期权重，取值大于 0 且不超过 1。 |
| 傅里叶、逆傅里叶分析 | 首组实部，第二组可选虚部，等间隔完整序列长度为 2 至 16,384 之间的 2 的幂。正变换使用负指数，逆变换除以长度。 |

输入为一个可见工作表的连续区域，最多 100,000 格、32 组。`GroupByRows` 改为按行分组，`VisibleOnly` 先移除隐藏行列再按首项提取标签。原始行列索引保留在 `Observations`。非标签的非空文本、布尔值、错误单元格会提示具体位置。未定义的指标用空值表示。报告数据最多 250,000 格。

**扩展分析方法**

`ExcelAnalysisTool` 接收可信的进程内委托。输入是带标签的只读数值序列和选项，输出是摘要、参数、分表和每行的可空数值。每张表使用唯一标识，各行的数值个数必须与列标题数相同。宿主可直接把自定义工具放进请求，或在桌面端用 `editor.SetAnalysisTools(ExcelAnalysisTools.Default.Add(tool))` 注册到当前编辑器。传入空集合会关闭入口。内置模板由 `WorkbookAnalysisPane` 承载，可在主题中替换。这里没有加载 Excel 二进制插件，宿主需要信任注册的实现，并在长计算中检查取消令牌。

**工作表公式**

分析和公式共用 t、F 分布及检验计算。支持 `T.DIST`、`T.DIST.RT`、`T.DIST.2T`、`T.INV`、`T.INV.2T`、`T.TEST`、`F.DIST`、`F.DIST.RT`、`F.INV`、`F.INV.RT`、`F.TEST` 及 `TDIST`、`TINV`、`TTEST`、`FDIST`、`FINV`、`FTEST`。分布函数的自由度参数截去小数。概率计算使用[不完全贝塔函数连分式](https://dlmf.nist.gov/8.17)，逆函数在对数坐标上最多二分 72 次，未达到误差要求时返回 `#NUM!`。检验中样本不足或无法除以零时返回 `#DIV/0!`。

[统计分析测试](../tests/Jalium.Works.Tests/ExcelAnalysisTests.cs)用 [NIST Longley](https://www.itl.nist.gov/div898/strd/lls/data/LINKS/v-Longley.shtml) 核对病态回归数据的系数、标准误和残差平方和。[公式测试](../tests/Jalium.Works.Tests/WorkbookInferenceTests.cs)覆盖 [T.TEST](https://support.microsoft.com/en-us/excel/functions/t-test-function)、[F.TEST](https://support.microsoft.com/en-us/excel/functions/f-test-function) 示例、极小尾概率、旧别名和 XLSX 重开。

### Excel 方案管理器

`ExcelSdk.SetScenario` 保存工作表内的命名输入集。每个方案最多包含 32 个输入格，可使用数值、布尔值、文本、空白或错误值。添加备注后，方案可通过 `GetScenarios` 查询，也可重命名、编辑输入或删除。

```csharp
var demand = new CellAddress(1, 0); // A2
var price = new CellAddress(1, 1);  // B2
var growth = new WorksheetScenario(Guid.NewGuid(), "增长方案",
    [new(demand, FormulaValue.Numeric(12)), new(price, FormulaValue.Numeric(25))]);
var conservative = new WorksheetScenario(Guid.NewGuid(), "保守方案",
    [new(demand, FormulaValue.Numeric(6)), new(price, FormulaValue.Numeric(18))]);
ExcelSdk.SetScenario(session, worksheetId, growth);
ExcelSdk.SetScenario(session, worksheetId, conservative);

var preview = await ExcelSdk.PreviewScenarioSummaryAsync(session, worksheetId,
    [growth.Id, conservative.Id], [new(worksheetId, new CellAddress(1, 3))],
    cancellationToken: cancellationToken);
var comparison = preview.Summary.Rows;
ExcelSdk.InsertScenarioSummary(session, preview);
```

`PreviewScenarioSummaryAsync` 对同一修订的当前值与选定方案分别试算。结果格可以引用同一工作簿的其他工作表。取消试算会丢弃比较数据，工作簿的编辑记录与计算缓存只在实际提交编辑时更新。`InsertScenarioSummary` 把比较表作为静态工作表加入原会话，原工作簿修订发生变化后需重新试算。`ExcelSdk.ApplyScenario` 可显式写入保存的输入，整组输入支持一次撤销。

XLSX 保存 Excel 原生方案、输入、备注及上次应用的方案。JWORK 保留类型化输入值。Excel 的原生方案会将数字或布尔字样的文本转型，遇到这种文本时，兼容性预览会提示使用 JWORK。在可更新的原生 XLSX 中，新建摘要可以直接保存到源工作簿。保存沿用原有样式扩展与未改动部件。 [Excel 方案与摘要](https://support.microsoft.com/en-us/excel/switch-between-various-sets-of-values-by-using-scenarios)

### Excel 命名区域与公式

相对和混合 A1 地址随公式所在单元格解析。SDK 的 `WorkbookDefinedName.Formula` 和原生 XLSX 以 A1 为基准保存定义。可使用 `WorkbookReferences.RebaseDefinedNameFormula` 在编辑锚点与 A1 之间转换。多区域名称可由 `SUM`、`COUNT`、`SUBTOTAL` 等函数聚合，也可用 `AREAS` 计数或让 `INDEX` 的第四个参数选区。区域的先后及重叠随引用保留。 [Excel 名称管理器](https://support.microsoft.com/en-us/excel/use-the-name-manager-in-excel)

```csharp
var band = new WorkbookDefinedName(Guid.NewGuid(), "BudgetBand", null,
    "='Input Data'!$B$1:$B$5,'Input Data'!$D$1:$D$5");
// 将 new SetWorkbookName(band) 加入会话的编辑事务。
var info = ExcelSdk.InspectDefinedName(session, band.Id, sheetId, new CellAddress(0, 0));
var location = ExcelSdk.LocateWorksheetSelection(session, sheetId, "BudgetBand");
```

名称面板显示实际引用、常量或解析错误，可查看隐藏定义、编辑备注并定位多区域。相对定义按开始编辑时的单元格显示。XLSX 与 JWORK 保存作用域、原始名称、备注和隐藏状态。

同簿跨表粘贴保留源名称绑定。跨簿粘贴打包公式用到的名称及其依赖，随单元格编辑一起提交及撤销。若目标已有同名定义，导入定义使用新的名称。`WorksheetCellPastePreview.ImportedNames` 提供对应关系。引用源选区所在工作表的名称按目标表重新绑定。依赖其他源工作表、结构化表格或动态地址的名称需要这些外部上下文，此时可选择粘贴计算值。

`SetWorksheetValidation` 与 `DeleteWorksheetValidation` 配置或移除 `WorksheetValidation`。同一工作表中的规则区域互不重叠。`FirstFormula` 与 `SecondFormula` 接受以 `=` 开始的规范公式，也可沿用数值边界。日期和时间的数值边界使用工作簿序列号。自定义规则从应用区域的左上角平移相对引用，计算为真时通过验证。插删行列同步调整区域与引用。

`ExcelSdk.GetValidationList` 返回显式列表或对一行、一列、命名区域及受支持的表格或溢出引用求值后的选项。XLSX 会写入直接跨表引用所用的原生扩展。JWORK 和 XLSX 均保存公式、输入提示及错误级别。 [Excel 数据验证](https://support.microsoft.com/en-us/excel/more-on-data-validation)

`ExcelSdk.PreviewDataValidation` 对一批候选输入返回已启用的验证消息，当前修订可供调用方显式确认。停止型规则阻止整批写入并返回 `CELL_VALIDATION_FAILED`。桌面直接输入和粘贴时，警告与信息级别允许返回修改或确认写入。确认后的写入可一次撤销。`AuditDataValidationAsync` 按原始地址返回已有及计算生成的无效数据，包含关闭消息提示的规则。圈释是当前表格视图中的标记，默认最多呈现 1,024 个结果。 [圈释无效数据](https://support.microsoft.com/en-gb/excel/display-or-hide-circles-around-invalid-data)

`WorkbookDocument.DateSystem` 保存工作簿的 1900 或 1904 日期系统。`SetWorkbookDateSystem` 保留底层序列号，随后按新系统计算和显示。`WorkbookCalendar.TryGetSerial` 和 `TryParseInput` 可用于构造日期时间单元格。`TryConvertSerial` 保留两套系统都能表示的日期及小数部分。直接构造 `WorkbookCalculation` 时可传入 `TimeProvider`，同一计算快照中的 `TODAY` 和 `NOW` 使用同一取样时间。

`WORKDAY` 与 `WORKDAY.INTL` 返回目标工作日的序列值。`NETWORKDAYS` 与 `NETWORKDAYS.INTL` 统计起止日期内的工作日。节假日可以来自其他工作表、命名区域或数组。自定义休息日可用编号或从周一到周日排列的七位字符串，`1` 表示休息。`EDATE` 和 `EOMONTH` 计算到期日和月末。`DAYS`、`DATEDIF`、`DAYS360` 和 `YEARFRAC` 提供日期间隔和计息计算。 [Excel WORKDAY.INTL](https://support.microsoft.com/en-us/excel/functions/workday-intl-function) · [Excel YEARFRAC](https://support.microsoft.com/en-us/excel/functions/yearfrac-function)

`DATEVALUE` 和 `TIMEVALUE` 按计算实例捕获的区域设置解释日期或时间文本。省略年份时使用计算快照的本地年份。日期型公式写入常规格式的单元格时会应用日期格式，底层值仍是工作簿的序列值。桌面和 `ExcelSdk` 共用计算引擎，XLSX、ODS 和 JWORK 保存公式及日期系统。

跨日期系统的工作表剪贴板保留日期常量对应的日历日期和时间。粘贴公式时，原公式在目标工作簿中重算。仅值粘贴也会换算按日期显示的公式结果。数值、仅时间格式、时长和文本保留原值。`WorksheetCellPastePreview.ConvertedDateCells` 记录换算的单元格数。遇到目标系统无法表示的日期时，`EXCEL_PASTE_DATE_RANGE` 给出源单元格，整个粘贴尚未提交。选择性粘贴可勾选「保留源日期序列值」，SDK 可设置 `WorksheetCellPasteOptions.PreserveDateSerials` 来按目标系统解读原数值。

`WorkbookCalculation.WithDocument` 从已有计算创建新修订的计算，复用未受影响的公式结果。`DependencyStatistics` 提供求值、复用、失效和依赖计数。Excel 编辑器和 `WorksSession.CalculateAsync` 在修订之间复用这一计算图。整列及整行引用用范围记录，常用聚合按已填单元格计算。名称、表结构及筛选配置变化可触发重建，跨工作簿外链计算仍待实现。

`ExcelSdk.FindNextAsync` 在指定修订的工作表中搜索，从指定单元格之后查找并在末尾回绕。结果含修订、地址和匹配数。可传入 `IProgress<WorksheetSearchProgress>` 接收按填充单元格计数的进度，并用 `CancellationToken` 取消。跨表查找和替换见 [Excel 查找与替换](#excel-查找与替换)。

`SetWorksheetPrintSettings` 设置工作表的 `WorksheetPrintSettings`，可指定纸型、方向、边距、比例、适合页数、打印顺序、区域和重复标题。`PrintArea` 接收连续区域，`WorksheetPrintSpan` 的起点和终点从零开始且都包含在范围内。PDF、PNG 和桌面预览使用这些设置分页。

Excel PDF 使用同一分页结果，由托管写入器绘制单元格、页眉页脚、图表和工作表对象。可搜索文字记录实际字体和位置。

`SetWorksheetMerge` 和 `DeleteWorksheetMerge` 设置或移除由 `WorksheetMerge` 标识的合并区域。新合并不会丢弃现有内容，发生冲突时返回 `MERGED_CELL_CONFLICT` 并保留原修订。插删行列会同步更新区域。跨列居中可为连续单元格分别设置 `CellStyle.HorizontalAlignment` 为 `CenterAcross`，可用 `Worksheet.CenteredAcrossRange` 查询绘制区间。

`SetWorksheetConditionalFormats` 按从高到低的顺序原子更新工作表规则。`WorksheetConditionalFormat` 包含适用区域、类型化条件、覆盖样式和 `StopIfTrue`。计算结果的 `DisplayStyle` 提供实际显示样式，底层单元格样式和值保持独立。XLSX 和 JWORK 保留优先级、区域及规则标识。

`ExcelSdk.GetConditionalFormats` 按指定修订返回工作表的规则优先级顺序。`DatePeriodCondition` 提供十个 Excel 相对日期预设，按计算快照的本地日历日和工作簿日期系统判定。可使用数值日期、带时分的日期和可解析的日期文本。过去七天包含当天，周日为每周首日。

`CopyWorksheetConditionalFormats` 接受来源工作表和连续区域、目标工作表与起始单元格。`PreviewConditionalFormatCopy` 返回目标范围和受影响规则的数量。使用相同的命令与基线修订调用 `CopyConditionalFormats` 可一次提交和撤销。复制规则按原有相对顺序插入目标的最高优先级，公式按新范围首格平移相对引用。目标范围内原有规则会替换，范围外规则与单元格内容保留。重试使用同一 `CopyId`。来源选区没有规则时，目标规则保留。

`WorkbookCalculation.WithDocument` 复用与改单元格无关的条件样式和统计结果。参考点、范围和跨表计算参与失效判断。`DependencyStatistics` 报告复用和失效的样式项数以及复用的统计项数。日期进入新的一天时，依赖当天日期的规则会重新计算。

`WorksheetIconSets.All` 提供 20 组图标，`LevelCount` 与 `DefaultThresholds` 提供对应档数与百分比阈值。`IconSetCondition.CustomIcons` 从低到高指定每档的图标集与零基索引，`null` 隐藏该档图标。内置图标顺序可反转，自定义档位按指定顺序显示。`Inclusive` 决定边界是否进入该档。`GetCellAppearance` 返回经过规则计算的实际图标及数值可见性。

`DataBarCondition.Options` 接受 `WorksheetDataBarOptions`，可指定渐变、方向、零轴位置和各部分的 `#RRGGBB` 颜色。`BorderColor` 为 `null` 时隐藏边框，负值填充和边框颜色为 `null` 时沿用对应的正值颜色。数据条的 `AutomaticMinimum` 和 `AutomaticMaximum` 将零纳入上下界。`Minimum`、`Maximum` 使用实测极值。数值、百分比、百分位和公式可用于手动阈值。公式写入 `WorksheetConditionalThreshold.Formula`，以等号开头并使用绝对单元格地址，计算结果须为数字。

`GetCellAppearance` 的 `DataBar` 包含单元格内归一化的起止位置、零轴、颜色和渐变方向，供自定义宿主与固定页面使用。原有 `DataBarCondition` 构造方式仍可读取，`Options` 为空时沿用原来的样式。XLSX 通过标准规则与同标识的扩展信息保存完整设置。[XLSX 数据条规范](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/88c5ca0a-3a34-4fad-8c91-fdb4550d3fe1)

`SetWorkbookTable` 提交表名、标题、范围、计算列、总计和表样式。`ConvertWorkbookTableToRange` 移除表定义并保留单元格内容和受支持的样式。连续录入扩展表范围并生成新行的计算列。常用列引用、当前行和表区域选择器参与重算，表名或列名变更会改写受支持的引用。

`ExcelSdk.ApplySort` 在指定修订上应用 `SortRows`，接受矩形区域、标题选项和最多 64 个按优先级排列的键。默认按行重排，使用 `WorksheetSortOrientation.Columns` 可重排普通区域中的列。键的坐标是绝对零基列号或行号。结构化表格按完整数据行排序，保留标题和汇总行。筛选、手工隐藏或大纲折叠造成的隐藏位置保持原位。值排序可按数值比较数字文本并保留单元格类型，空白保持在末尾，同键记录保持原顺序。

#### Excel 排序预检

`ExcelSdk.PreflightSortAsync` 检查同一修订下的排序键、实际数据范围、筛选区域和表格边界，并逐格复核受保护范围的可写性。结果为 `Ready`、`ReadOnly`、`Blocked` 或 `NoChanges`，包含排除标题后的 `DataRange` 及可定位的 `ConflictRange`。预检不计算排序键值，也不会产生编辑或撤销记录。动态筛选、公式排序值和移动后的数据验证在提交时计算。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Excel;

await using var workbook = await ExcelSdk.OpenAsync("budget.xlsx");
var sheet = ExcelSdk.GetDocument(workbook).Sheets.First();
var sort = new SortRows(sheet.Id, new CellRange(new(0, 0), new(9, 2)),
    [new SheetSortKey(0, SortDirection.Ascending)], FirstRowIsHeader: true);
var plan = await ExcelSdk.PreflightSortAsync(workbook, sort);
if (plan.IsReady)
{
    var requestId = Guid.NewGuid();
    ExcelSdk.ApplySortWithPreflight(workbook, plan, requestId);
}
else
{
    Console.WriteLine(plan.Diagnostic?.Message);
}
```

预检只可提交到创建它的工作簿会话。提交时会复核修订、工作表保护和命令约束。修订过期或会话不匹配返回 `REVISION_CONFLICT`。可在原会话中使用同一个 `requestId` 重试同一批命令。桌面排序面板会显示锁定单元格、合并范围或筛选边界。当前单元格输入仍待确认时，排序会等待用户完成输入。

通过 `GetSortVisualsAsync` 查询当前数据范围的填充色、字体色或条件图标。设置 `SheetSortKey.Appearance` 可指定优先或靠后的颜色和图标，同一字段可组合多个不同外观条件。`CustomList` 按列出的值建立顺序。`WorksheetSortOptions` 支持区分大小写、按区域文字比较，以及中文拼音和笔画。文字细排顺序使用运行时的系统排序规则。

`GetSortState` 读取上次应用的工作表或表格设置，`ReapplySort` 在新修订上重排。XLSX 保存原生排序范围、样式引用、图标、自定义列表与排序方法。指定区域名称和数字文本选项由 Works 扩展保存，外部编辑器可能省略这些选项。

`SetWorksheetFilter` 接受带标题行的区域和列条件。`ExcelSdk.GetTableFilter` 查询指定表格的筛选区域及条件。`ExcelSdk.SetTableFilter` 用一次可撤销事务更新该表的筛选条件，传入空数组即可清除。列索引从各筛选区域的左边界开始，以零为起点。表格总计行位于筛选区域之外。

`WorksheetValueFilter` 可同时包含显式值、空白选项及 `DateGroups`。`ExcelSdk.GetFilterDatesAsync` 读取指定修订及绝对列号中采用日期格式的数据，按指定粒度返回分组。`WorksheetComparisonFilter` 可组合至多两项比较。`WorksheetRankFilter` 按该列数值确定前／后 N 项，也支持百分比。百分比计算的项数向下取整，列含有数值时至少选取一项，边界同值一并保留。

`ExcelSdk.GetFilterVisualsAsync` 返回指定修订和绝对列号中出现的填充色、字体颜色或图标。颜色选择可包含单元格格式和条件格式，表格自动条纹不计入。使用 `WorksheetColorFilter` 的 `null` 颜色匹配无填充或自动字体颜色。`WorksheetIconFilter` 的 `Index` 从零起算，`null` 匹配无图标。筛选与排序的图标条件使用实际显示的图标组和档位，包括自定义替换。

`WorksheetDynamicFilter` 可匹配过去、当前或下一日期期间，跨年份的月份或季度，以及高于或低于列平均值。日期条件使用计算实例的本地时点和工作簿日期系统，周日为一周的第一天。平均值使用筛选区域该列的全部数值。导入 XLSX 时，原生日期边界帮助识别历史筛选隐藏的行，后续计算按当前日期应用规则。

各范围内的列条件共同决定可见行。`WorkbookCalculation.GetRowVisibility` 提供整个工作表的可见行投影，同一行只要被任一筛选范围排除即隐藏。`SUBTOTAL` 与 PDF 输出使用同一投影。XLSX 与 JWORK 均保存筛选条件。

宿主可在 `CellGrid` 控件模板中通过 `CellSurface.FilterGlyph` 和 `CellSurface.ActiveFilterGlyph` 替换表头的筛选图形。路径坐标以按钮中心为原点。

`ApplyWorksheetAdvancedFilter` 接受数据区域、可选条件区域及可选提取标题区域。条件区同一行的条件须同时满足，任一条件行匹配即可。重复标题可以为同一字段指定上下限。普通文字按前缀匹配，显式等号可指定精确匹配，`*`、`?` 与 `~` 支持通配和转义。公式条件使用与数据标题不同的名称或空标题，并用相对引用指向第一条记录。条件与提取区域可通过 `WorksheetRangeAddress.TryParse` 使用本地或带工作表名的 A1 引用。

`ExcelSdk.PreviewAdvancedFilterAsync` 返回预览修订、匹配的源行索引、提取范围和将被替换的单元格数。提取到空起点时输出全部列，预先填写标题可指定列和顺序。唯一记录比较所选列的显示值并保留首次出现的记录。提取写入计算值及直接格式。使用预览修订调用 `ApplyAdvancedFilter`，并以 `AllowOverwrite` 明确授权替换已有内容。目标被占用且未确认时返回 `ADVANCED_FILTER_OVERWRITE`。

原地筛选结果在应用时保存，并参与 `SUBTOTAL` 和 PDF 输出。`ReapplyAdvancedFilter` 重新计算已保存条件，`ClearAdvancedFilter` 移除筛选隐藏。原生命名区域、筛选标记和隐藏行写入 XLSX，Works 附加信息保存唯一记录选项、历史提取边界及独立的行可见性。第三方 XLSX 缺少已选条件或去重选项时可保留已保存结果，重新应用前可在窗格补充设置。

`SetTextList` 原子提交列表样式、实例和段落指派。级别从零开始，`TextNumbering.Resolve` 按正文顺序计算标记，包括锚定表格单元格的段落。编号定义支持起始值、重启层、占位符、缩进和段落样式绑定。应用新的实例可重启或自定义起点，重复引用已有实例可继续编号。

`SetTextSectionBreak` 按正文段落 ID 设置节断点、节起始方式和可选的节内版式。`SetFirstPageNumber` 设置首节的页码起点。`TextDocument.GetSectionLayouts()` 返回按正文排列的有效布局。`RemoveTextSectionBreak` 将断点两侧内容合并到后节的版式。连续分节在纸张和边距一致且页码连续时可共用物理页面，页面沿用开启该页的节的页眉页脚。

`WordSdk.SetSectionColumns` 接受节内等宽或自定义栏宽、栏间距及分隔线，最多 12 栏。`WordSdk.InsertColumnBreak` 按正文段落的 UTF-16 偏移插入分栏符。DOCX、JWORK、PDF 和 PNG 处理这些设置。[Word 分栏示例](../samples/Jalium.Works.Sdk.Headless/WordColumnsExample.cs)

`WordSdk.SetSectionTypography` 设置首节或指定节的行号和文档网格。`WordSdk.SetParagraphGrid` 设置段落是否跳过行号及是否贴合网格。行号可按页、按节或连续计数，固定页面使用行网格及受支持的东亚字符网格。[Word 行号与网格示例](../samples/Jalium.Works.Sdk.Headless/WordPageTypographyExample.cs)

### Word 中文排版

桌面端可在「段落格式 → 中文排版」调整当前段落或选中段落的行首行尾禁则、中西文间距、中文与数字间距。在同一处可设置整篇文档的标点压缩。各段已有不同设置时，可保留各自的值。点击「应用」一次提交，可一次撤销。

`WordSdk.SetEastAsianTypography` 接收正文段落 ID 和可选的预期修订号。每个段落选项可启用、关闭、恢复默认或保持原设置。`TextTypographyChange.Default` 清除显式设置，`Unchanged` 保留各段已有值。传入空段落集合可单独调整全篇标点压缩。DOCX 和 JWORK 保留段落设置与标点压缩模式。可原位更新的原生 Word 包只改动对应段落属性和文档设置，保留其他部件和无关 XML。固定页面导出应用中文排版设置，假名压缩模式随文件保存，目前与仅压缩标点使用相同的渲染规则。 [Word 排版 SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordPageTypographyExample.cs)

### Word 段落格式

正文段落的「缩进与间距」和「制表位」共用段落标尺。在下轨点击新建制表位，拖动标记可修改位置，选中后按 `Delete` 可删除。移动时保留对齐和引导符，按 `Esc` 取消当前拖动。继承的标记以较浅的颜色显示，移动或删除它会在原位写入清除标记。点击「应用」后才提交当前段落或列表级别，并可一步撤销。

标尺与数值窗格写入相同的磅值，鼠标定位按 0.05 磅对齐。正文和表格单元格的连续编辑、固定页面、打印和导出共用制表位规则。用 `GetPageTextLayoutAsync` 可比较目标文字在页面上的位置。 [Native AOT 示例](../samples/Jalium.Works.Sdk.Headless/WordParagraphTabsExample.cs)

例如，给 `Fee\tMay\t12,50` 所在段落设置 96 磅的居中制表位和 204 磅的小数制表位。段落语言为 `de-DE` 时，`May` 的中心位于 96 磅，把 `12,50` 改成 `7284,50` 后，逗号仍位于 204 磅。段落未指定语言时使用文档默认语言，数字没有小数分隔符时按右侧对齐。引导符只用于显示，复制和保存时保留原始制表字符。

使用右对齐、居中或小数点制表位时，如果字段过长，按原位置对齐会与前文重叠，编辑器会让它紧接前文并按需换行。后续制表符根据所在行的实际位置重新选择对齐点。包含希伯来文或阿拉伯文的金额按小数分隔符在屏幕上的位置对齐。自动换行只改变显示，复制时保留原文顺序和原始制表符。字体不同可能改变折行位置。

使用 `WordSdk.SetParagraphDirection` 可单独修改正文或表格段落的书写方向，保留已有缩进、行距和制表位。`TextParagraphLayout.RightToLeft` 的 `true` 和 `false` 分别指定右至左和左至右。`null` 清除当前段落的方向设置，恢复继承。以下示例将第一段改成右至左，并读取生效的段落格式。

```csharp
var snapshot = session.GetSnapshot();
var paragraph = WordSdk.GetDocument(session, snapshot.Revision).Paragraphs[0];
WordSdk.SetParagraphDirection(session, paragraph.Id, rightToLeft: true,
    expectedRevision: snapshot.Revision);
var layout = WordSdk.GetEffectiveParagraphLayout(session, paragraph.Id);
```

右至左段落的 `LeftIndent` 表示行首缩进，从右侧量取。`RightIndent` 表示行尾缩进，从左侧量取。以 `سعر\t123.50` 为例，136 磅的小数点制表位会把小数点放在距正文栏右边缘 136 磅的位置。`ParagraphAlignment.Start` 和 `End` 随段落方向换边，`Left` 和 `Right` 始终指纸面上的左侧和右侧。

DOCX 使用 [段落方向属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.bidi?view=openxml-3.0.1)，JWORK 保留继承与直接设置。HTML、RTF 和 ODT 可以读写段落方向。单独指定某个字符片段的 DOCX `w:rtl` 仍有限制。

`WordSdk.SetParagraphLayout` 可对正文或表格段落提交可撤销的缩进、间距、行距、对齐和制表位。缩进、间距及制表位置使用磅，负的首行缩进形成悬挂缩进。行距支持自然行高的倍数、最小值和固定值。`GetEffectiveParagraphLayout` 解析命名样式、表格样式、编号级别和段落覆盖。`SetDefaultTabWidth` 设置文档的自动制表间距。

```csharp
var snapshot = session.GetSnapshot();
var paragraph = WordSdk.GetDocument(session, snapshot.Revision).Paragraphs[0];
WordSdk.SetParagraphLayout(session, paragraph.Id,
    new TextParagraphLayout(LeftIndent: 32, FirstLineIndent: -14,
        LineSpacing: new(TextLineSpacingRule.Exact, 22))
    {
        Tabs = [new TextTabStop(160, TextTabAlignment.Decimal, TextTabLeader.Dot)]
    }, expectedRevision: snapshot.Revision);
```

各数值设为 `null` 时沿用样式。遇到同一位置的制表位，直接设置覆盖继承值，`TextTabAlignment.Clear` 清除该位置的继承设置。DOCX 使用原生缩进、段距、行距和制表位，JWORK 保留直接值及继承关系。 [WordprocessingML 行距](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.spacingbetweenlines) · [原生制表位](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tabstop)

`TextListLevel.Layout` 和 `ParagraphAlignment` 定义编号级别的正文格式。列表级格式叠加在命名段落样式之上，每段的直接格式优先。`TextTabAlignment.Number` 为自动编号后的正文起点设置制表位置。固定页面分别测量编号后首行、后续行的悬挂缩进和正文中的小数点制表位。 [Word 样式优先级](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/f20aa1bd-46a8-4833-bf1c-ee47082e12ba) · [编号级段落属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.previousparagraphproperties)

#### 图片项目符号

在 Word 的「列表」工具中选择「图片项目符号」，从本地加载 PNG 或 JPEG。选区在同一列表级别时，更新该实例的级别标记。其他选区会创建新列表。同一次编辑写入图像资源和编号定义，撤销时一起恢复。

`WordSdk.ApplyPictureBullets` 接受段落标识和 `RasterAsset`。`SetListLevelPicture` 可指定目标列表实例、级别、图像资源与磅值。传入空图片可恢复该级别的文字标记。固定页与 PDF、PNG 使用图片尺寸计算编号列、缩进和换行。DOCX 的项目符号使用 `numPicBullet`、`lvlPicBulletId` 和编号部件自己的图片关系。RTF 使用 `listpicture`，ODT 使用 `text:list-level-style-image`。ODT 副本保留列表图片，替代文字保留在原文档中。 [OOXML 项目符号引用](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.levelpicturebulletid?view=openxml-3.0.1) · [ODF 列表样式](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.pdf#page=298)

`WordSdk.SetListLevelLayout` 更新指定编号实例的一个级别，级别从 0 开始。同一实例内采用该级别的正文和表格段落继承更新。调用 `restoreStyle: true` 恢复共享列表样式中的级别格式，保留实例的编号方式和起始值。采用同一样式的多个列表在 DOCX 中独立计数，Jalium Works 重新打开时恢复共享的 SDK 样式。

悬挂缩进可为自动编号后的制表符提供一个隐式位置。在「制表位」中启用「编号后跳过悬挂缩进位」，或在 `SetTextDefaultTabWidth` 中设置 `IgnoreHangingIndentForNumberingTab`，可让整篇文档使用显式编号制表位及自动间距。此设置随 DOCX 和 JWORK 保存。 [Word 编号制表兼容设置](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.donotuseindentasnumberingtabstop)

### Word 段落分页

`WordSdk.GetEffectiveParagraphPagination` 读取指定修订中生效的正文段落分页规则。`SetParagraphPagination` 更新可撤销的本地覆盖。`TextParagraphPagination` 中每个 `null` 属性各自沿用基样式、当前样式或文档默认值，显式 `false` 关闭对应的继承规则。传入整个 `null` 可清除本地覆盖。

```csharp
var snapshot = session.GetSnapshot();
var paragraph = WordSdk.GetDocument(session, snapshot.Revision).Paragraphs[0];
WordSdk.SetParagraphPagination(session, paragraph.Id,
    new TextParagraphPagination(KeepWithNext: true), expectedRevision: snapshot.Revision);
```

`WordSdk.InsertPageBreak` 在 UTF-16 位置插入一个可撤销的分页符。正文中的分页符占一个位置，开启修订记录时随插入与删除一起追踪。DOCX 使用原生段落属性和页、栏断点。JWORK 保留直接值与样式继承的区别。 [WordprocessingML 段落属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.paragraphpropertiesextended) · [WordprocessingML 断点类型](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.breakvalues)

固定页面优先处理节、页和栏断点，并为浮动环绕和引用的脚注分配空间。在当页或当栏放不下时，正文可移到下一栏，或者在整组超过一栏时沿可用空间续排。表格继续使用自己的行分页规则。 [交付覆盖](DeliveryProfile.md)

`WordSdk.SetEquation` 在正文段落中插入或更新 `TextEquation`。`InsertDisplayEquation` 创建独立公式段，`RemoveEquation` 按对象标识删除公式。调用方可构造数学表达式树，或使用 `LinearMath.Parse` 与 `LinearMath.Format` 处理支持的线性输入。DOCX 使用 OMML 保存支持的结构，固定页面以矢量排版呈现。[Word 公式示例](../samples/Jalium.Works.Sdk.Headless/WordEquationsExample.cs)

`WordSdk.SetContentControl` 插入或更新段落内容控件。`RemoveContentControl` 删除可移除的控件，`SetCustomXmlItem` 更新绑定的数据源，`GetUnfilledRequiredControls` 返回仍需填写的必填控件。支持纯文本、富文本、日期、下拉、组合框、复选和图片。复杂 XML 路径及重复节编辑仍待实施。[Word 内容控件示例](../samples/Jalium.Works.Sdk.Headless/WordContentControlsExample.cs)

### Word 编辑限制

在「审阅 → 编辑限制」中选择限制模式，可选用密码并确认。对已有密码的文档，在同一窗格输入密码并选择「验证并停止保护」。编辑限制管理打开文档后的可编辑范围。文件打开密码通过文件加密接口管理。

`WordSdk.GetEditingProtection` 读取限制和 `CanVerifyPassword` 状态。`SetEditingProtection` 仍可设置无密码限制。`SetEditingProtectionWithPasswordAsync` 在操作开始时获取修订并创建 ISO SHA-512 校验器。`RemoveEditingProtectionAsync` 在本地验证后按同一修订提交。错误密码返回 `WORD_EDIT_PASSWORD_INCORRECT`，未识别的校验器返回 `WORD_EDIT_PASSWORD_UNSUPPORTED`，过期修订返回 `REVISION_CONFLICT`。更改限制会清除原撤销历史，避免通过撤销越过权限变更。 [Word 编辑保护示例](../samples/Jalium.Works.Sdk.Headless/WordEditingProtectionExample.cs)

```csharp
await WordSdk.SetEditingProtectionWithPasswordAsync(session, new(TextEditingMode.ReadOnly),
    password, expectedRevision: session.GetSnapshot().Revision, cancellationToken: cancellationToken);

await WordSdk.RemoveEditingProtectionAsync(session, password,
    expectedRevision: session.GetSnapshot().Revision, cancellationToken: cancellationToken);
```

DOCX 和 JWORK 只记录盐、哈希和算法参数。支持验证 SHA-1、SHA-256、SHA-384 和 SHA-512 校验器，每次验证最多 100 万轮。符合条件的 Strict 与 Transitional DOCX 可在原包更新限制设置并保留其余部件。 [Word 原生编辑限制](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/e12d2773-e2d0-45bf-b1c2-b8f0548e156d)

`GetEditableRanges` 与 `SetEditableRanges` 管理例外范围，`GetEditingTargets` 返回可定位的区域和表单字段。填表模式使用 `FillContentControl` 提交字段值。所有修改通过命令层的保护检查。导入的命名主体随原件保留，宿主身份授权待实施。

`PreflightFillContentControlAsync` 检查指定修订下的候选值，包括通过自定义 XML 绑定关联的字段。关联字段锁定时返回 `WORD_LINKED_FIELD_LOCKED` 和 `ConflictTargetId`。`PreflightReplaceEditableTextAsync` 检查指定段落的 UTF-16 替换范围，并遵循修订追踪、区域授权及格式限制。预检返回 `Ready`、`ReadOnly`、`Blocked` 或 `NoChanges`，保持当前修订和撤销历史。`ApplyEditWithPreflight` 在同一会话和修订上复核并提交所检查的值。使用同一幂等键重试可读取同一次提交结果。

```csharp
var preflight = await WordSdk.PreflightFillContentControlAsync(session, paragraphId, controlId,
    new(Text: "Alex Rivera"), cancellationToken: cancellationToken);
if (preflight.IsReady)
    WordSdk.ApplyEditWithPreflight(session, preflight, idempotencyKey);
else
    Console.WriteLine(preflight.Diagnostic?.Message);
```

[编号、分节、表格、筛选与页面设置的独立及远程示例](../samples/Jalium.Works.Sdk.Headless/StructuredEditingExample.cs)

### 渲染缓存

Word 的每个预览对象、PowerPoint 的每个会话和每个编辑器控件各自管理缓存。条目数和字节数同时受限，写入将导致超限时，先移除最久未使用的条目。单项超过字节上限时直接绘制，保留其他条目。任一上限为零即可关闭该类缓存。调整上限会立即清理超额条目。

| 缓存 | 默认上限 | Word 节省内存模式 |
| --- | --- | --- |
| Word 页面布局与文字位置 | 3 页，64 MiB | 1 页，24 MiB |
| Word 预览位图 | 2 张，12 MiB | 不保留 |
| Word 字形轮廓与灰度蒙版 | 4,096 项，4 MiB | 512 项，512 KiB |
| PowerPoint 幻灯片场景 | 32 个，48 MiB | 由演示会话单独设置 |

在桌面「页面视图 → 缓存」中可切换模式并清空预览缓存。将指针停在各项指标上可查看逐出原因。SDK 宿主还可以为三类数据分别设置 `RenderCacheBudget`。

```csharp
var preview = await WordSdk.OpenPagePreviewAsync(word);
preview.ConfigureCache(WordPreviewCacheOptions.MemorySaver);
var first = await preview.RenderPageAsync(1);
var zoomed = await preview.RenderPageAsync(1, zoom: 1.25);
var usage = preview.GetCacheStatistics();
Console.WriteLine($"页面命中率 {usage.Pages.HitRate:P0}，缓存占用 {usage.EstimatedRetainedBytes:N0} 字节");
preview.ClearCache();
```

相同修订中，页面布局可跨缩放复用，位图按物理页和实际绘制分辨率区分。清理后，已经取得的预览帧、文字选区和打印任务仍可使用。清理前排队的渲染请求可以返回结果，但不会把旧数据写回缓存。页面变更生成新预览时，计数从头开始。

```csharp
PowerPointSdk.ConfigurePageCache(deck, new RenderCacheBudget(8, 16L << 20));
await deck.LayoutAsync();
var scenes = PowerPointSdk.GetPageCacheStatistics(deck);
Console.WriteLine($"场景复用 {scenes.Hits} 次，内容失效 {scenes.ContentInvalidations} 项");
PowerPointSdk.ClearPageCache(deck);
```

在控件的 UI 线程上，宿主可以通过 `ExcelEditor.ImageCache`、`PowerPointEditor.ImageCache` 和 `WordTextCanvas.ImageCache` 管理图片。每个控件默认保留最多 16 张图片，压缩数据和解码后的像素合计最多 48 MiB。清理不会删除文档里的图片，下次绘制时可重新解码。

```csharp
var pictures = excelEditor.ImageCache;
pictures.Configure(new RenderCacheBudget(8, 16L << 20));
var retained = pictures.Statistics.EstimatedRetainedBytes;
pictures.Clear();
```

Word 连续编辑视图还可调用 `WordTextCanvas.GetTableCacheStatistics()` 读取表格分段绘图、表格内图片和字形的用量。通过 `ConfigureTableCache(bands, images, glyphs)` 分别设置三组预算，通过 `ClearTableCache()` 一次释放三组缓存。页面视图中的「节省内存」只调整预览缓存。

`RenderCacheStatistics` 的 `HitRate` 是命中次数占查询次数的比例，范围为 0 到 1。尚未访问时返回 0。`EstimatedRetainedBytes` 和 `PeakRetainedBytes` 记录缓存数据当前和峰值的估算字节数。正在显示的画面、文档模型、调用方持有的帧和显卡驱动分配的内存另计。清空缓存仍保留累计计数。

| 计数 | 含义 |
| --- | --- |
| `EntryLimitEvictions`、`ByteLimitEvictions` | 分别因条目数和字节上限移除的条目 |
| `ContentInvalidations` | 内容、资源或页面尺寸改变以及删除幻灯片引起的失效 |
| `ClearedEntries` | 主动清空时移除的条目 |
| `OversizedEntries`、`DisabledEntries` | 分别因单项过大或关闭缓存而跳过的写入 |

[独立 SDK 示例](../samples/Jalium.Works.Sdk.Headless/RenderCacheExample.cs) 会在内存中写入和重开 DOCX、PPTX，比较逐出前后的输出，并检查会话和预览对象能否回收。可在[原生验证说明](Aot.md#持续验证)中查看样本和容差。

### Word 页面选区

`WordSdk.OpenPagePreviewAsync(session, revision)` 冻结当前或指定修订并计算实体页数。调用 `RenderPageAsync(pageNumber, zoom)` 获取指定页的 RGBA8 位图、显示尺寸和 `TextLayout`。像素从上到下排列，每行长度为 `PixelWidth * 4`。显示尺寸以 DIP 表示，文字位置与真实纸张尺寸以磅表示。页面视图只绘制请求的页，最近页的绘图和文字坐标可以跨缩放重用。Windows 与 Linux 的 Word 页面视图和原纸张打印预览从同一接口取图和定位文字。

`GetPageBounds(pageNumber)` 返回各物理页的纸幅，单位为磅，包含不同分节的纵横尺寸。`RenderPdfAsync(title)` 从预览修订生成可搜索 PDF。`RenderPagePngAsync` 和 `ExportPagePngAsync` 复用所选页的绘图记录，支持 36–600 DPI、纸张坐标裁剪和背景选项。PNG 输出沿用打开预览时的排版区域设置。继续编辑会生成新的文档修订，已打开的打印预览和 SDK 对象仍使用各自的冻结修订。

```csharp
var preview = await WordSdk.OpenPagePreviewAsync(session);
var frame = await preview.RenderPageAsync(pageNumber: 1, zoom: 1.25);
var caret = frame.TextLayout.HitTest(new LayoutPoint(72, 90));
```

`WordSdk.GetPageTextLayoutAsync` 取得指定修订和实体页的正文与表格文字位置。页码从 1 开始，坐标以纸张左上角为原点，单位为磅。`HitTest` 返回源段落标识、UTF-16 位置和亲和性。组合字符保持完整。多个字素共用一个整形字形时，在该字形的排版宽度内定位字素边界。`GetSelectionBounds` 计算逻辑范围在当前页的可见矩形，`GetSelectionText` 按正文及嵌套表格的源顺序读取跨页文字。

`WordPageTextLayout.MoveCaret` 和桌面的分页编辑使用同一套行内移动规则。左右方向键按字形的显示顺序移动。`LineStart` 和 `LineEnd` 分别定位到阅读顺序的行首和行尾。右至左段落的行首在右侧，按左键越过行尾会进入下一行的行首。自动换行处的两个落点可共享同一个字符位置，`Affinity` 区分这两个落点。混排时，视觉边缘可能落在段落内部的字符位置。连续上下移动时，传入第一次移动前的横坐标 `preferredX`，经过短行后可回到原列。页内没有目标位置或水平移动需要离开当前段落时，SDK 返回 `null`。桌面分页编辑会继续按目标段落的书写方向定位光标。

```csharp
if (caret is not null)
{
    var layout = frame.TextLayout;
    var left = layout.MoveCaret(caret, WordCaretMovement.Left);
    if (left is not null)
        Console.WriteLine(layout.GetSelectionText(caret.Position, left.Position));

    double column = caret.Bounds.X;
    var next = layout.MoveCaret(caret, WordCaretMovement.Down, preferredX: column);
    if (next is not null)
    {
        var after = layout.MoveCaret(next, WordCaretMovement.Down, preferredX: column);
        Console.WriteLine((after ?? next).Position);
    }
}
```

`SelectRectangle` 取指定纸张矩形内的字素范围，按视觉行保留分段。可用 `SelectText` 组合同一修订的 `WordTextRange`，重叠位置只保留一次。`GetSelectionBounds` 可在同一修订的每一页绘制结果，`GetSelectionText` 按源顺序复制，各段选区之间用换行分隔。

```csharp
var preview = await WordSdk.OpenPagePreviewAsync(word);
var first = await preview.RenderPageAsync(1);
var second = await preview.RenderPageAsync(2);
var box = first.TextLayout.SelectRectangle(new LayoutRect(72, 80, 96, 64));
var more = second.TextLayout.SelectRectangle(new LayoutRect(72, 120, 96, 48));
var selection = first.TextLayout.SelectText(box.Ranges.AddRange(more.Ranges));
string copied = second.TextLayout.GetSelectionText(selection);
```

在桌面点「矩形选区」后可拖出框线，`Alt` 加拖动可临时框选。按住 `Ctrl` 拖动追加另一段，使用页码或翻页按钮可以保留已有选区。`Shift` 加点击扩展连续选区，`Ctrl+C` 复制所选文字。连续选区可回到正文或单个单元格继续编辑。多段选区和跨正文与单元格的选区在切换时定位到活动端点。

### Word 分页编辑

在桌面「页面视图」启用「编辑页面」后，可点击正文或单元格定位输入。回车拆段，`Shift+Enter` 插入行内换行，退格和删除按字素处理。方向键与 `Shift` 可移动光标和扩展选择，连续输入可整体撤销。内容写入当前修订，重算版式后在新位置继续编辑。

```csharp
var snapshot = word.GetSnapshot();
var paragraph = WordSdk.GetDocument(word, snapshot.Revision).Paragraphs[0];
var at = new TextRangePoint(paragraph.Id, 0);
var result = WordSdk.ReplaceText(word, at, at, "修订说明\n", revision: snapshot.Revision);
var preview = await WordSdk.OpenPagePreviewAsync(word, result.Change.Revision);
```

`ReplaceText` 使用段落 ID 和 UTF-16 位置，端点必须落在字素边界，返回编辑结果与新的逻辑光标。先于或晚于同一段内的字素都可以作为选区端点，反向选区会按文档顺序解释。可在正文或一个单元格内跨段替换。分页编辑中的粘贴使用纯文本。`ReplaceSelection(word, selection, text)` 在一次编辑中替换当前修订的多段选区，允许分属正文与不同单元格。首段替换后返回新的光标，撤销一次恢复所有范围，直接相邻的源范围一起替换。跨段替换仍遵循每段范围所在正文流或单元格的结构限制。任何范围受保护或已经过期时，整次编辑保留原有内容。结构变更涉及分节、受保护的注释锚点或追踪修订时报告编辑限制。阅读和打印可继续使用冻结修订，`WordPageTextLayout.GetCaret` 在对应页解析已知位置与亲和性。

### Word 字数统计

在 Word 的「审阅 → 字数统计」、页面视图的「统计」或 `Ctrl+Shift+G` 中打开面板。已有选区时默认显示选区，可以随时切换全文。脚注、尾注和隐藏文字默认不计，三个选项可以分别切换。汉字默认每字计入一个词，关掉这一项后仍显示单独的汉字数。

```csharp
var page = await WordSdk.GetPageTextLayoutAsync(word, 1, cancellationToken: token);
var selection = page.SelectRectangle(new LayoutRect(72, 96, 180, 56));
var options = new WordStatisticsOptions(IncludeFootnotes: true, IncludeHiddenText: true);
var selected = await WordSdk.GetStatisticsAsync(word, options, selection, cancellationToken: token);
var whole = await WordSdk.GetStatisticsAsync(word, options, revision: selected.Revision, cancellationToken: token);
```

`WordStatistics` 返回文档 ID、修订、范围、物理页数、段落数、词数、汉字数与两种字符数。提供选区时使用它所属的可用修订，显式传入修订时必须与选区一致。重叠或相邻的选区合并，分离的选区分别计词。全文和选区都按以下规则计算。

- 字符按 Unicode 扩展字素计数。组合重音和 emoji 组合各算一个字符。字符总数含空格与制表符，非空白字符数排除 Unicode 空白。换行、分栏符、分页符和对象标记用于划分文字。
- 连续字母与数字算一个词。单词内连接两侧文字的撇号或连字符保留在同一个词内。汉字独立计数，包含补充平面的汉字。格式变更不切分单词。 [.NET 字素分割](https://learn.microsoft.com/en-us/dotnet/api/system.globalization.stringinfo.getnexttextelementlength?view=net-10.0)
- 正文与嵌套表格按文档顺序计数，每个源段落计一次。已填写的文字型内容控件计入其值。占位提示、自动编号、页眉页脚和批注排除在文字统计之外。隐文按段落、字符和表格样式解析后的有效属性处理。
- 脚注和尾注按正文或单元格中的锚点归属。一般以选区起点包含、终点排除。选区到达段尾时计入段尾注释。注释中的换段计入段落数。
- 全文页数使用固定版式的实际物理页，包含附注和插入的空白页。选区只计正文或单元格文字覆盖的不同物理页，分离选区之间未覆盖的页面排除。包含隐文时按显示隐文的版式计算。

模板可通过 `WordEditor.TemplateState.Statistics` 绑定命令、范围、指标和选项，统计面板使用 `PART_StatisticsPane`。连续编辑状态栏显示默认选项下的全文文字统计。

### Word 输入法

分页编辑和连续正文支持系统输入法。候选更新保留在当前控件，确认后才写入文档会话并形成可撤销编辑。按 Esc 可以取消当前合成。分页输入跟随当前页面的文字光标，缩放、滚动、窗口移动和 DPI 变化会刷新 Jalium 的候选位置。Windows 和提供文字输入协议的 Wayland 使用该位置。X11 的候选窗口位置由 XIM 服务决定。

内嵌宿主在保存、导出、关闭或移动编辑器前可调用 `WordEditor.TryCommitPendingInput()`。输入法候选仍在编辑时，此调用返回 `false`，`HasPendingInput` 为 `true`。自定义分页模板应将可聚焦的 Jalium `TextBox` 命名为 `PART_PageTextInput`，并使用默认模板同样的光标位置绑定。

### Word 字符格式

分页编辑工具栏的「字符格式」应用于正文、表格单元格和跨页多段选区。可分别设置字体、字号、粗体、斜体、下划线、颜色、高亮、字距、上下标与隐藏属性。文字字段按 Enter 应用。在光标处调整格式后，新输入沿用所选属性。切换「显示隐藏文字」可在分页编辑中查看和重新选取隐文，标准打印与导出按照文档的隐藏属性排版。

```csharp
var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
var selection = page.SelectRectangle(new LayoutRect(72, 96, 180, 56));
var current = WordSdk.InspectCharacterFormat(selection);
var change = new WordCharacterFormatChange(
    PointSize: 14, Bold: true, Color: "#226349",
    Highlight: TextHighlightColor.Yellow, CharacterSpacing: 0.5);
var edited = WordSdk.ApplyCharacterFormat(word, selection, change);
```

`ApplyCharacterFormat` 使用当前文档修订，一次提交所有已选范围。空的变更字段保留现有属性。检查结果中混合的属性返回空值。字体和颜色输入使用直接值，`TextHighlightColor.None` 清除高亮，`TextBaseline.Normal` 恢复基线，`Hidden: false` 显示选中的隐文。DOCX 和 JWORK 保存字符属性及支持的样式继承。追踪修订时格式修改保留原先格式供审阅。 [WordprocessingML 字符属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.runproperties?view=openxml-3.0.1) · [上下标](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.verticaltextalignment?view=openxml-3.0.1)

### Word 着重号

`TextFormat.Emphasis` 和 `TextStyleProperties.Emphasis` 支持直接格式与样式继承。未指定时沿用样式，显式 `TextEmphasisMark.None` 清除着重号并覆盖继承值。混合选区的 `InspectCharacterFormat` 返回的 `Emphasis` 为空。

```csharp
// 选择“核对金额后提交”中的“金额”。每次编辑后重新获取版式。
var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
var range = page.SelectText([new(new(paragraph.Id, 2), new(paragraph.Id, 4))]);
var change = new WordCharacterFormatChange { Emphasis = TextEmphasisMark.UnderDot };
WordSdk.ApplyCharacterFormat(word, range, change);
```

分页编辑的「字符格式 → 着重号」可设置下点 `UnderDot`、上点 `Dot`、上圈 `Circle` 和逗号形 `Comma`。模板可绑定 `Character.SetEmphasis`，将枚举名称作为命令参数。固定页面按字素绘制标记，跳过空白。选中、复制和搜索仍使用原文，连续编辑视图保留设置但不绘制标记。

DOCX 使用 [w:em 字符属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.emphasis?view=openxml-3.0.1) 和[原生取值](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.emphasismarkvalues?view=openxml-3.0.1)。JWORK 保留模型。HTML 使用 `text-emphasis-style` 和 [`text-emphasis-position`](https://developer.mozilla.org/en-US/docs/Web/CSS/Reference/Properties/text-emphasis-position) 的支持子集。ODT 将圆点、空心圈和逗号形标记分别写为 [ODF 的 `style:text-emphasize`](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.pdf#page=745) 中的 `disc`、`circle` 和 `accent`。导入其他形状或不支持的位置时会提示 `ODT-EMPHASIS`。RTF 导出会提示着重号丢失。 [完整无窗口示例](../samples/Jalium.Works.Sdk.Headless/WordEmphasisExample.cs)

### Word 墨迹与批注

在分页视图按 Ctrl+Shift+I，选择钢笔、橡皮或选择工具。Shift 点按用于增减选区，Ctrl+A 选中本页笔迹。拖动或用方向键平移，Shift 加方向键每次移动 10 磅。Delete 删除选中笔迹，Esc 依次取消当前操作、取消选择、退出手写。批注和转写框支持 Ctrl+Shift+Enter 添加批注及 Ctrl+Enter 插入文字。触摸输入用于单指滚动、双指缩放，笔接触期间忽略触摸。实体设备的掌拒、倾角、压感和翻转橡皮仍需按驱动逐项验证。

```csharp
var preview = await WordSdk.OpenPagePreviewAsync(session);
var layout = (await preview.RenderPageAsync(1)).TextLayout;
if (layout.InkAnchorParagraphId is Guid anchor)
{
    Guid stroke = WordSdk.AddInk(session, anchor,
        [new(60, 120, .25f), new(120, 120, .9f, 15, -8, 60)],
        color: "#405ED1", width: 2.4, expectedRevision: layout.Revision);
    WordSdk.TransformInk(session, [stroke], deltaX: 8, deltaY: 4, rotation: 15);
    WordSdk.AnnotateInk(session, [stroke], "林", "请补充本季度数据");
}
```

`TextInkPoint` 使用以纸张左上为原点的磅坐标。压力在 0 至 1 之间，两个倾角均为 −90 至 90 度，最后一项为从落笔开始的非递减毫秒数。每笔最多 8192 个点，文档最多 100000 个点。变换保存在图形框和锚点上，`WordSdk.GetInk` 返回的原始点始终保留。批注使用 Word 正文锚点，擦除保留讨论。分页后通过新一版 `WordPageTextLayout.Ink` 和 `HitTestInk` 查询实际位置。仅有上页续段或表格的页面可能没有可用锚点。请在该页保留一个起始正文段落。

宿主可提供 `IWordInkRecognizer`，赋给 `WordEditor.InkRecognizer` 或显式传入 `WordSdk.RecognizeInkAsync`。仅将所选图形交给识别器。调用 `WordSdk.InsertInkText` 时提供原会话、识别预览、目标插入点和可选的校对结果。会话或修订变化会使预览失效。转写、变换和整笔擦除分别可撤销。示例见 [WordInkExample.cs](../samples/Jalium.Works.Sdk.Headless/WordInkExample.cs)。

JWORK 保存完整模型。DOCX 的 DrawingML 自定义路径提供压力轮廓，`urn:jalium-works:word-ink:1` 扩展保存原始采样及批注关联。其他编辑器可以显示矢量轮廓，删除扩展后无法恢复采样。若轮廓经外部改写，Works 保留原生对象并给出兼容提示。暂不支持导入外部 Office InkML 笔迹。PNG 与 PDF 使用相同的矢量轮廓。

### Word 听写与转录

在正文选定插入点后打开「审阅 → 听写与转录」。连续听写会合并片段，访谈转录按片段生成段落。可手动修改讲者、正文和起止时间，试听所选区间，再预览时间戳和讲者对成稿的影响。面板内的 Esc 停止录音或播放，预览时返回校对，关闭草稿时可选「暂存」。暂存只在当前编辑器会话中保留，关闭文件前请另存 WAV 和 WebVTT。

无界面宿主也可以直接导入已有字幕。以下示例在当前 Word 会话的第一段末尾追加一条经校对的访谈记录。

```csharp
var first = WordSdk.GetDocument(session).Paragraphs[0];
var caret = new TextRangePoint(first.Id, first.Text.Length);
var track = TimedTextTrack.Parse("WEBVTT\n\n00:01.250 --> 00:04.000\n<v 林>周一交付。</v>");
var draft = WordSdk.BeginSpeech(session, caret, caret, WordSpeechMode.Transcript)
    .WithTranscript(track)
    .Correct(0, "周三交付。", "林月");
string review = draft.Preview();
byte[] subtitles = draft.Transcript!.ToWebVtt();
// 完成校对并取得用户确认后
var result = WordSdk.InsertSpeech(session, draft);
```

`BeginSpeech` 记录文档、修订和正文或单一表格单元格中的范围。`InsertSpeech` 复用 Word 文字编辑路径，检查修订、选区边界和编辑保护。选区或目标已过期时请确认新的范围，用 `BeginSpeech` 创建新目标，然后将旧稿的 `Audio` 和 `Transcript` 交给新稿。插入操作只写入文字，支持一次撤销。录音和服务配置不会嵌入 DOCX。

`WordEditor.SpeechProvider` 接受宿主实现的 `IWordSpeechProvider`。识别请求只含重新封装的 PCM 音频、语言和模式，移除原 WAV 的附加数据块。默认没有服务。点击识别前请确认宿主服务对音频的处理方式。无界面调用 `await draft.WithRecording(wave).RecognizeAsync(provider, token)` 会返回新稿，取消、失败或超出录音时长的结果保留原稿。[无设备示例](../samples/Jalium.Works.Sdk.Headless/WordSpeechExample.cs) 使用合成静音验证这条路径。

- `IWorksAudioDevice` 可以替换 `WordEditor.AudioDevice`。内置设备适配 Windows 和安装了 ALSA 的 Linux，录音为 16 kHz 单声道 PCM16，最长 4 分钟。导入接受不超过 8 MiB、8 至 48 kHz、单声道或双声道的 PCM16 WAV。
- `TimedTextTrack.Read` 读取不超过 1 MiB 的 UTF-8 [SRT](https://www.loc.gov/preservation/digital/formats/fdd/fdd000569.shtml) 和 [WebVTT](https://www.w3.org/TR/webvtt1/) 常用文本格式。支持多行、WebVTT 片段开头的讲者标签和重叠发言，忽略位置和样式。最多 4096 条，按起点排列。查询 `At(position)` 包含开始时间，排除结束时间。`ToWebVtt` 输出带讲者的 UTF-8 字幕。

### Word 拼音指南

在「页面视图 → 编辑页面 → 字符格式 → 拼音指南」中手动填写读音。输入时可以预览原文和读音。Enter 应用，Esc 放弃草稿。选中完整原文或把光标放入已有注音范围，可以修改或清除。当前支持横排中文拼音和日文假名，连续编辑视图保留注音，在页面视图中显示。

```csharp
var paragraph = TextParagraph.Create("到重庆看长江");
await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
var guide = new TextPhoneticGuide(1, 2, "chóng qìng", "zh-CN", 7.5, TextPhoneticAlignment.DistributeSpace);
WordSdk.SetPhoneticGuide(word, paragraph.Id, guide, word.GetSnapshot().Revision);
var readings = WordSdk.GetPhoneticGuides(word, paragraph.Id);
var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
var source = page.GetSelectionText(new(paragraph.Id, 1), new(paragraph.Id, 3)); // 重庆
WordSdk.ClearPhoneticGuide(word, paragraph.Id, 1, 2);
word.Undo();
```

偏移和长度按 UTF-16 计算。每一组原文须在同一段落内、包含完整字素且不超过 128 个代码单元，读音最长 256 个代码单元。每段最多 2048 组。字号范围为 1 到 200 磅，步长为半磅。支持居中、左对齐、右对齐、分散对齐和两端留白。修改前面的文字会移动后续注音。替换一组原文中的字会移除该组读音，以免误读。不同组不能重叠，也不能覆盖域或跨越链接边界。跟踪修订时不能添加或删除注音。

| 格式 | 读写和显示 |
| --- | --- |
| DOCX、JWORK | 保留原文、读音、语言、字号、对齐方式和字形分段。DOCX 使用 [WordprocessingML 注音](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.ruby?view=openxml-3.0.1) 与[注音属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.rubyproperties?view=openxml-3.0.1)。 |
| ODT | 使用 [ODF 1.3 的 text:ruby](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.pdf#page=128) 保存读音、语言、字号和对齐。目标编辑器自行计算高度。下方注音会提示并按上方显示。 |
| HTML | 使用 [ruby 和 rt](https://developer.mozilla.org/en-US/docs/Web/HTML/Reference/Elements/ruby)，导入时忽略回退括号。已隐藏部分原文的组不输出读音。右对齐设置在 Works 中可恢复，浏览器显示可能不同。 |
| RTF | 保留原文，保存前提示读音将丢失。 |
| PNG、PDF 和打印 | 读音作为页面图形呈现。选择、复制和检索使用原文。 |

[可运行的无窗口示例](../samples/Jalium.Works.Sdk.Headless/WordPhoneticGuideExample.cs) 演示在原文前插入文字、跨四种格式重开、输出页面和撤销。

### Word 打印版式

`WordSdk.OpenPrintJobAsync(session, options, revision)` 准备一份冻结的打印任务。已有 `WordPagePreview` 可调用 `CreatePrintJob(options)` 复用原文页幅和页数。`WordPrintOptions.Ranges` 使用从 1 开始的版式物理页码，支持多个闭区间。重叠的范围会合并，所选页保持文档顺序。`SourcePageCount` 返回应用选区和拼版前的页数。

`WordPrintJob.Sides` 给出每个纸面的纸幅、纸张编号、正反面和槽位。纸幅、外边距和页间距以磅表示。原文单页模式保留各节纸幅。多页模式使用等比缩放和居中裁切区，可指定纸张尺寸。小册子使用横向纸张，按左侧装订配对，末尾补齐空白直到每张纸有四个页位。原文的页码域、总页数和分节编号在拼版时保留。

```csharp
var print = await WordSdk.OpenPrintJobAsync(session, new WordPrintOptions
{
    Layout = WordPrintLayout.Booklet,
    Paper = new WordPrintPaper(792, 612), // Letter 横向
    Ranges = [new(1, 3), new(5, 5)],
    Margin = 18,
    Gap = 12
}, cancellationToken: cancellationToken);

await print.ExportPdfAsync("季度报告", "quarterly-booklet.pdf",
    cancellationToken: cancellationToken);
await print.ExportPagePngAsync("first-side.png", new PngPageOptions(PageNumber: 1, Dpi: 144),
    cancellationToken: cancellationToken);
```

`WordPrintOptions.IncludeRevisionMarks` 默认关闭。启用后，冻结修订中的插入、删除、移位和字符格式变更会在正文与表格中行内标记。修订标出作者，删除和移出的原文带删除线，成对的移位共享编号。`ShowsRevisionMarks` 表示该任务包含待审阅修订。`Ranges` 引用标记版的重新分页结果，页码域随该版式计算。已有页预览可用 `CreatePrintJobAsync` 在后台准备标记版。

PNG 页码与 `Sides` 的纸面顺序一致。PDF 保留可搜索文字，将有效书签和链接矩形投影到对应纸面。桌面打印预览使用 `WordPrintSetup` 的可替换模板，可在同一窗口选择纸张、原文范围和版式。系统对话框中的页码引用拼版后的纸面。 [回归用例](../tests/Jalium.Works.Tests/WordPrintJobTests.cs)

### 书签和链接

`WordSdk.GetBookmarks(session, revision)` 返回含起点和终点的 `TextBookmarkRange`。`SetBookmark(session, bookmark, expectedRevision)` 设置一个书签，`RemoveBookmark` 按标识移除。两个端点使用段落标识和 UTF-16 偏移，可以位于同一段落，也可以跨正文或表格段落。书签名称在文档中唯一，查找时忽略大小写。`TextNavigation.BookmarkText` 以换行符连接跨段选区。DOCX 和 JWORK 保留范围、名称和稳定标识。

`WordSdk.SetTableColumnBookmark(session, bookmarkId, name, tableId, selection, expectedRevision)` 将表格逻辑网格中的矩形命名为书签。`CellRange` 的行列从零开始，首尾均包含。读取时 `TextBookmarkRange.TableColumns` 提供表格与边界行标识，`TextNavigation.TryGetTableBookmarkRange` 返回当前坐标。跨行读取及 REF 域只包含选中列的单元格，合并单元格只计算一次。插入和删除行列时，书签随保留的单元格调整。DOCX 使用原生列范围标记，PDF 内部链接定位首个选中单元格。

`SetParagraphNavigation` 设置单段的 `ParagraphLink` 和书签。链接目标可以是书签名或外部地址。打开链接前，宿主可调用 `TextNavigation.TryBrowserTarget` 解析 HTTP、HTTPS 和 mailto 地址，或调用 `TextNavigation.TryFileTarget` 按源文档目录解析 Works 支持的本地文件。解析过程只计算目标地址。`WordEditor.FileLinkRequested` 响应用户在侧栏的打开操作，宿主用自己的文件打开方式处理事件，并可调用目标编辑器的 `NavigateToBookmark`。

`session.ExportAsync`、`PdfSdk.ExportArchiveAsync` 和 `PdfSdk.ExportTaggedAsync` 把 Word 的书签起点写为 PDF 命名目的地，并把可见书签按正文顺序加入 PDF 大纲。内部链接和 HTTP、HTTPS、mailto 地址保留可点击区域，范围与固定页面实际绘制的文字一致。选中的 PDF 文档可以经 `PdfSdk.ReadNavigationAsync` 读取大纲、目标页码和位置。缺失书签或本地文件地址的链接以原文字样式呈现，其目标随可编辑文档保存。

`SetParagraphPicture` 将 `TextPicture` 插入正文的 UTF-16 位置，同时可提交 `RasterAsset`。更新已有图片时省略偏移即可保持位置。尺寸以点为单位，裁剪使用原图边缘的比例，缩放、旋转和裁剪都会保留原始字节。`DeleteParagraphPicture` 删除放置位置，最后一个引用移除后回收资源。`ReplaceParagraphs` 默认保留相同段落中的已有图片，并根据修改后的文字调整位置。使用 `UseSuppliedPictures` 可直接提交由编辑器提供的图片顺序。DOCX、ODT、JWORK 和固定页面输出使用同一模型。[独立示例](../samples/Jalium.Works.Sdk.Headless/TextPictureExample.cs)

`TextPicture.Anchor` 提供浮动图片的相对坐标、对齐、环绕距离、层次和锁定状态。设置为空时使用内嵌图片版式。Word 的连续编辑视图显示内嵌图片和浮动锚点缩略图。打印预览和固定页面输出按锚点计算浮动图片位置、分页与文字环绕。字符锚点使用实际所在行和栏的位置，支持段落自然跨页、跨栏。布局先定位同一字符上的图片，再计算它们的环绕，供后续字符锚点使用。ODT 的相对段落内容区定位使用 `TextPictureHorizontalReference.ParagraphContent`，另存 DOCX 时由兼容性预览提示将改用栏为基准。对于相对页面定位的 ODT 字符锚点，`AnchorToCharacter` 保留其原生附着方式。桌面「插入 → 图片属性」中的环绕间距以磅为单位。 [浮动图片示例](../samples/Jalium.Works.Sdk.Headless/TextPictureExample.cs)

`TextPictureAnchor.Wrap` 可选 `TextPictureWrap.Tight` 或 `TextPictureWrap.Through`。`Contour` 接收 `TextPictureContour`。它使用归一化到 21600 × 21600 的 SVG 路径，原点位于裁剪后的图片左上角。多个子路径按奇偶规则确定填充区域。紧密环绕沿外缘留出文本空间，穿越环绕也使用可容纳文字的内部空隙。固定页面布局将轮廓与缩放、旋转及四边环绕间距一起计算。ODT 和 JWORK 保留曲线，DOCX 使用多边形写入曲线的近似轮廓。 [Word 紧密环绕](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.wordprocessing.wraptight?view=openxml-3.0.1) [Word 穿越环绕](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.wordprocessing.wrapthrough?view=openxml-3.0.1)

`TextDocument.PagePictures` 存放独立于正文段落的 `TextPagePicture`。使用 `SetPagePicture` 指定从 1 起算的物理页，并在 `TextPicture.Anchor` 上选用页面或页边距坐标。`DeletePagePicture` 按图片 ID 删除。渲染从目标页开始排版时应用图片环绕；正文不足以排到该页时，固定版式会补齐所需页面。ODT 将图片写在正文开头的页级 `draw:frame`，JWORK 保存同一可编辑模型。另存 DOCX、RTF 或纯文本时，兼容性预览提示将省略固定页图片。 [ODF 页锚点规范](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html#attribute-text_anchor-type)

`SetSlides` 可插入带 `SlideTable` 的表格对象，`SetSlideTable` 按幻灯片和对象标识提交已有表格的编辑。`SlideTable.WithCell` 更新合并区域的左上角。行列索引从零开始，`SlideTableRange` 包含两端。插入或删除行列会更新合并范围，合并区域剩余部分会保留原有文字。默认按实际行列尺寸等比例调整对象边界，设置 `ResizeWithTable: false` 可保持外框尺寸。`WorksLayout` 将可见单元格作为表格的辅助功能子节点，并提供单元格命中。[独立示例](../samples/Jalium.Works.Sdk.Headless/SlideTableExample.cs)

`PowerPointSdk.GetRichText` 和 `SetRichText` 读写形状中的段落、文字片段和可选文本框设置。段落支持列表、对齐、缩进和间距，文字可分配中西文字体、字号、颜色和强调。Jalium 画布、PDF 和 PNG 共用分栏与自适应计算，PPTX 和 JWORK 保留受支持的原生结构。 [演示富文本示例](../samples/Jalium.Works.Sdk.Headless/SlideRichTextExample.cs)

### 演示文稿文字方向

`SlideTextBox.Direction` 可设为横排、顺时针或逆时针旋转、东亚竖排、蒙古文竖排，或从任一侧起排的逐字竖排。使用 `SetRichText` 提交方向以及 `RightToLeftColumns`。边距仍按形状的四条边设置，竖排会在对应的物理轴上缩字或扩框。外层形状旋转可与文字方向叠加。 [DrawingML 文字方向](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.textverticalvalues?view=openxml-3.0.1)

`SlideTextBodyFormatting.Direction` 和 `RightToLeftColumns` 在母版、版式和单页间按字段继承。省略表示继承，显式指定 `Horizontal` 或 `false` 可以覆盖上层。PPTX 保存原生方向及分栏顺序，JWORK 保存有效值和各层声明。ODP 可往返 `tb-rl` 和 `tb-lr` 竖排方式。 [ODF 文字方向](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html#attribute-style_writing-mode)

混合竖排以 Unicode 字簇方向放置文字，竖排专用字形使用 Unicode 定义的回退方向。不同字体环境的字距、标点与换行位置可能有差异。 [Unicode 竖排布局](https://www.unicode.org/reports/tr50/) · [文字方向回归](../tests/Jalium.Works.Tests/PresentationVerticalTextTests.cs)

### 演示文稿项目符号与编号

`SlideRichParagraph` 的 `Bullet` 选择无标记、字符、自动编号或图片。`SlideBulletKind.ArabicPeriod` 表示自动编号，`Numbering` 选择对应的 DrawingML 方式。`ListLevel` 的 0–8 对应九个普通文本列表级别，占位符使用 `SlidePlaceholderParagraph.Level`。`StartAt` 可重新起号，插入子级后可继续上一级的编号。 [DrawingML 自动编号](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.autonumberedbullet?view=openxml-3.0.1)

`BulletAppearance` 可分别声明 `SlideBulletColor`、`SlideBulletSize` 和 `SlideBulletFont`。字号可用磅值或相对正文首个字符的比例。颜色、字号和字体可在各层分别继承，空的颜色、字号或字体记录显式跟随正文。通过 `SetRichText` 修改单页内容，通过 `SetDesign` 修改母版或版式的 `SlideParagraphFormatting`。PPTX 和 JWORK 保存本地声明与编号方式。ODP 保留适用的阿拉伯数字、字母、罗马数字和直接标记外观。部分字体特有字形仍有限。 [编号类型](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.textautonumberschemevalues?view=openxml-3.0.1) · [编号回归](../tests/Jalium.Works.Tests/PresentationListMarkerTests.cs)

### 演示文稿图片项目符号

桌面在「编辑富文本」或母版、版式的「占位符排版」选择「图片」。文件选择器支持 PNG、JPEG，所选图片可在提交前预览。用「标记字号或比例」控制图片尺寸。图片保留原始宽高比，随文字自适应一起缩放。

```csharp
var asset = await RasterAsset.OpenAsync("bullet.png");
var text = PowerPointSdk.GetRichText(session, slideId, shapeId);
var paragraph = text.Paragraphs[0] with
{
    Bullet = SlideBulletKind.Picture,
    PictureBullet = SlidePictureBullet.FromAsset(asset),
    StartAt = null,
    BulletAppearance = new(Size: new(Ratio: 0.85))
};
PowerPointSdk.SetRichTextWithPictures(session, slideId, shapeId,
    new SlideRichText(text.Paragraphs.SetItem(0, paragraph)), [asset]);
```

表格单元格可用 `SetTableCellRichTextWithPictures`。母版或版式将图片声明放入 `SlideParagraphFormatting.Bullet` 的 `PictureBullet`，通过 `SetDesignWithPictures` 和图片资源一起提交。使用同一图片的段落共用资源，移除最后一个引用后可回收。PPTX 在相应幻灯片、母版或版式写入原生图像关系。演示文稿级默认图片在 PPTX 写入各母版的默认样式，JWORK 保留演示文稿级声明。ODP 将有效标记按实际尺寸保存。含效果或外部链接的标记可能简化。 [DrawingML 图片项目符号](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.picturebullet?view=openxml-3.0.1) · [ODF 图片列表](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html#element-text_list-level-style-image)

### 演示文稿文本自适应

`PowerPointSdk.PreviewTextFit` 可使用当前或拟提交的正文和文本框设置测量版式，返回以磅计的边界、字号比例和溢出状态。可传入修订号，预览本身不会提交修改。`SetRichText` 使用 `SlideTextFit.GrowShape` 时会一起应用测得的尺寸、正文和排版，单次撤销可同时还原。扩框保留旋转后左上角的位置，多列共用列宽与行距。旧文件中的自动扩框对象在打开时按测量结果绘制和处理命中，编辑后可保存测得的尺寸。PPTX 写入原生自适应设置，JWORK 保存同一编辑模型。字号比例取决于宿主可用字体。 [文本框自适应回归](../tests/Jalium.Works.Tests/SlideTextFrameFitTests.cs)

`PowerPointSdk.GetViewSettings` 与 `SetViewSettings` 读取和设置标尺、网格、参考线与吸附偏好。`MoveObjects`、`NudgeObjects` 和 `ArrangeObjects` 支持按选区或幻灯片对齐和分布。桌面拖动与方向键移动共用坐标计算。参考线和受支持的视图设置可随 PPTX 或 JWORK 保存。[演示辅助布局示例](../samples/Jalium.Works.Sdk.Headless/SlideLayoutExample.cs)

### 演示文稿选择窗格

「布局 → 对象」按绘制层级列出对象。展开组合后，可以单独重命名、显隐和调整其成员顺序。名称编辑按 Enter 提交，按 Esc 取消。以 `!!` 开头的有效名称也是 PowerPoint 的平滑切换配对键。隐藏组合会暂时隐藏全部成员，重新显示组合后恢复成员各自的显示状态。

`PowerPointSdk.GetSelectionObjects` 按从前到后的顺序返回对象、父级、名称、深度及自身和继承的隐藏状态。`SetObjectProperties` 可同时更新名称、隐藏状态和同层顺序，`layerIndex` 从底层的零号位置计数。改动可一次撤销。PPTX 和 JWORK 保存对象名称及显隐状态，ODP 通过图层表达隐藏。 [对象层级 SDK 示例](../samples/Jalium.Works.Sdk.Headless/SlideSelectionExample.cs)

在桌面选中表格单元格后可打开「编辑富文本」，修改所选字符或当前段落。SDK 的 `PowerPointSdk.GetTableCellRichText` 和 `SetTableCellRichText` 使用从零开始的行列坐标，合并区域指向左上角。设置操作接受可选的预期修订，并作为一次编辑提交。PPTX、ODP 和 JWORK 保留受支持的混合样式、软换行及段落对齐。`SlideTableCell.WithText` 可编辑文字并沿用现有格式。 [表格富文本往返用例](../tests/Jalium.Works.Tests/SlideTableRichTextTests.cs)

### 放映字幕与翻译

放映中按 `C` 打开字幕面板，Esc 收起。双屏放映将控制面板放在讲者端。选「手动发送」后可以先拟稿，按 Enter 将当前一句发到观众端，点「清除屏幕文字」撤下。黑屏和白屏会隐藏字幕、暂停本地时间轴并停止实时来源。恢复画面时，之前正在播放的本地字幕继续计时，实时来源需要手动重启。放映中的字幕和语言选项独立于 `PresentationDocument`。

```csharp
var track = TimedTextTrack.Read(await File.ReadAllBytesAsync("talk.vtt", token));
using var captions = PowerPointCaptionSession.FromTrack(track,
    new PowerPointCaptionOptions("zh-CN", Position: PowerPointCaptionPosition.Top));
var frame = captions.GetFrame(TimeSpan.FromSeconds(8));
```

本地字幕按放映时间查询，可以回退、暂停和重叠显示。无界面宿主还可用 `PowerPointCaptionSession.Manual` 与 `Publish` 发送手动字幕，或用 `StartLive` 连接实时提供方。桌面宿主在启动放映前设置 `PowerPointEditor.CaptionProvider` 和 `CaptionTranslator`。默认没有外部服务。可运行[不访问音频设备的字幕示例](../samples/Jalium.Works.Sdk.Headless/PowerPointCaptionExample.cs)。

- 实现 `IPowerPointCaptionProvider.StreamAsync` 时由宿主管理采集和授权。按发言递增序号，同一句的临时结果可以更新，最终结果会封存该序号。空字符串清屏，静音期间以空值作为心跳。取消时应停止采集和发送。
- 使用单调时钟判断服务状态。识别端上报延迟满 2 秒或 5 秒没有心跳会提示延迟。8 秒无新发言撤下旧字幕，15 秒无消息断开。查看 `PowerPointCaptionFrame.State` 和 `TranslationState` 区分翻译与输入服务的状态。
- 打开双语后，`IPowerPointCaptionTranslator` 只接收最终文字和原文、译文语言代码，不包含单独的讲者字段。翻译等待满 2 秒显示延迟，失败时继续显示原文。切换片段会取消上一个请求，迟到的译文不会替换新字幕。

### 视频导出和离屏预览

`PowerPointSdk.PrepareVideo` 固定一次会话修订、放映路线和动画计划。后续编辑不改变已经准备好的计划。桌面在右上角「导出视频」中设置规格，用空格或回车操作获得焦点的按钮，用左右方向键调整预览滑块。按 Esc 返回编辑器，正在导出时按 Esc 取消。

```csharp
var options = new PowerPointVideoOptions(Width: 1280, Height: 720, FramesPerSecond: 24,
    DefaultSlideMilliseconds: 4000, ClickDelayMilliseconds: 600, IncludeAudio: true);
var plan = PowerPointSdk.PrepareVideo(session, options, cancellationToken: token);
var clock = new PowerPointVideoClock(plan);
clock.Seek(TimeSpan.FromTicks(plan.EncodedDuration.Ticks / 2));
var current = clock.Sample();
var sample = await plan.RenderFrameAsync(current.Frame.Index, cancellationToken: token);
var receipt = await plan.ExportAsync("演示.avi", overwrite: false, cancellationToken: token);
```

- `CustomShowId` 指定路线。默认使用文稿的默认路线，设置 `UseDefaultShow = false` 且不指定路线时遍历全部可见页。隐藏页会跳过，同一页在路线中重复出现时会重复播放。没有可见页时准备失败。
- 优先使用排练时长、动画点击和对象触发记录。没有排练记录时，主序列按单击间隔自动推进，动画结束后按自动换页时间或默认停留时间换页。没有记录的对象点击不会凭空触发。关闭 `UseTimings` 后忽略排练和自动换页时间。
- 支持淡化、过黑、推入、擦除和形变，复用放映的对象动画、缓动和分段构建。画面按比例居中，空余区域填黑。现场指针、临时墨迹和实时字幕不会进入视频。
- `GetFrame` 采用从 0 开始的帧号。`Play`、`Pause`、`Seek` 与 `Sample` 使用同一个单调时钟。可见帧按时间选取，错过刷新时不会拉长播放。`RenderFrameAsync` 返回 JPEG 和该帧的双声道小端 PCM16。桌面预览只取画面，拖动时移除过期结果。
- 总帧数向上取整，`EncodedDuration` 与 `ShowDuration` 相差小于一帧。第 n 帧的起始采样位置取 `floor(n × 48000 / fps)`。以相邻帧起点之差作为采样数，边界量化误差小于一个 48 kHz 采样周期，尾部填静音。此值描述时间轴精度，压缩媒体实际定位还取决于设备解码器。
- 嵌入媒体从该页入场转场结束时开始，按源文件首尾裁剪量、循环和音量播放。音频在换页时停止，视频播放到末尾后停在最后一帧。内置支持 8–48 kHz 单声道或双声道 PCM16 WAV，重采样后叠加并限幅。
- 桌面通过 Jalium 的本机媒体后端读取 MP4、MP3、M4A 等格式，具体支持取决于设备。解码期间使用独立的临时媒体文件，关闭后清理。无界面宿主可以传入 `PowerPointMediaDecoder`，返回实现 `IPowerPointMediaSource` 的对象。导出器负责释放它。文稿中的媒体链接不会自动打开，默认遇到不可用媒体时报错。选择 `UsePostersForMissingMedia` 后查看 `Warnings`，确认哪些媒体使用封面并静音。
- 输出为 [RIFF AVI](https://learn.microsoft.com/en-us/windows/win32/directshow/avi-riff-file-reference)，逐帧 MJPEG，可关闭音轨。支持每秒 1–60 帧，单边 64–3840 像素，总像素不超过 3840 × 2160。单次最多 24 小时、100 万帧和 2,000,000,000 字节。可用 `MaximumBytes` 进一步限制大小，长演示建议按路线分段。
- 文件路径须以 `.avi` 结尾。写完索引后才发布，默认拒绝覆盖。流重载要求空的、可定位的可写流，调用方负责关闭。进度回调包含已写帧数、当前页和阶段性字节数，最终长度以 `receipt.Length` 为准。

[无界面示例](../samples/Jalium.Works.Sdk.Headless/PowerPointVideoExample.cs) 使用内存流，不生成文件。[回归测试](../tests/Jalium.Works.Tests/PowerPointVideoTests.cs) 覆盖时间轴、媒体、转场像素、索引、取消与上限保护。

### PowerPoint 文件格式与模板

`PowerPointSdk.OpenAsync` 从主部件的内容类型识别 PPTX、POTX、PPSX、PPTM、POTM 和 PPSM。`WorksSession.SourceFormat` 返回识别结果。通过 `SaveAsync(path)` 或 `SaveCopyAsync(stream, format)` 写入对应的原生包。Linux 桌面在选择保存位置前选择文件类型。将单个 PPSX 或 PPSM 交给桌面程序启动会进入只读放映，退出放映后仍以只读方式浏览。手动打开普通放映文件可继续编辑。

在工作区的「模板」页选择「从本地模板新建」可以用 POTX 或 POTM 创建独立文稿。`PowerPointSdk.CreateFromTemplateAsync(path)` 与 `CreateFromTemplate(templateSession)` 生成新文档标识，继承页面、版式和主题。POTM 的 VBA 项目随原模板保留，符合 PowerPoint 的模板实例行为。 [Microsoft PowerPoint 文件格式](https://learn.microsoft.com/en-us/office/compatibility/xml-file-name-extension-reference-for-office)

```csharp
await using var draft = await PowerPointSdk.CreateFromTemplateAsync("Brand.potx");
await draft.SaveAsync("Review.pptx");
using var show = File.Create("Review.ppsx");
await draft.SaveCopyAsync(show, DocumentFormat.Ppsx);
```

PPTM、POTM、PPSM 和 JWORK 保留识别到的 `vbaProject.bin` 字节。Works 将部件作为数据处理。转换为无宏格式时，`PreviewSave` 报告 `EXPORT-PPT-VBA`，调用方确认后可传入 `allowLoss: true`。未知 VBA 关系、附加签名和源包未建模的动作会出现在兼容报告中。 [VBA 项目部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-offmacro/3a702445-ddfa-4eba-9f4c-a2d02bbb452a)

### 放映保护与最终版副本

`PowerPointSdk.OpenForShowAsync` 提供文件路径和输入流两个重载。该会话可以查询放映顺序和讲者备注、展示、打印及导出。引擎拒绝编辑、撤销、重做及覆盖原文件。可用 `PowerPointSdk.GetProtection` 查询当前状态。

| 字段 | 含义 |
| --- | --- |
| `IsReadOnly` | 当前会话是否限制修改，包括宿主要求的只读、文件属性和文稿本身的限制 |
| `IsSlideShowFile` | 源包的实际类型为 PPSX 或 PPSM |
| `IsMarkedAsFinal` | 文稿带有[最终版标记](https://learn.microsoft.com/en-us/office/vba/api/powerpoint.presentation.final)，在 Works 中只读打开。标记本身不提供加密 |
| `HasOpenPassword` | 原文件有打开密码。传入正确的打开密码后，其他修改限制仍然生效 |
| `HasModificationPassword` | 源包含有 [PowerPoint 修改校验信息](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.presentation.modificationverifier?view=openxml-3.0.1)。当前只读打开，可另存同格式原包，不支持修改密码解锁或移除此限制 |
| `SignatureStatus` | 按源包检查 OOXML 或 ODP 文档签名痕迹。返回 `PresentUnverified`、`NoneDetected` 或 `NotInspected`。不验证签名有效性、签名人或证书信任，也不代表 VBA 签名状态 |

发布前用当前修订调用 `PreviewFinalCopy` 核对兼容性。新副本默认使用 PPSX，也可指定 PPSM、PPTX 或 PPTM。需要保留支持的 VBA 项目时使用启用宏的格式。调用方可以通过 `password` 设置打开密码，已加密稿件默认沿用原打开密码。输出仍包含原稿中支持的备注与批注，请在分发前检查内容。

```csharp
await using var author = await PowerPointSdk.OpenAsync("Briefing.pptx");
long revision = author.GetSnapshot().Revision;
var preview = PowerPointSdk.PreviewFinalCopy(author, revision);
if (!preview.RequiresConfirmation)
{
    using var output = new MemoryStream();
    await PowerPointSdk.SaveFinalCopyAsync(author, output, revision);
    output.Position = 0;
    await using var show = await PowerPointSdk.OpenForShowAsync(output, new("Briefing.ppsx"));
    var state = PowerPointSdk.GetProtection(show);
    Console.WriteLine(state.IsReadOnly && state.IsMarkedAsFinal);
}
```

写副本不切换原稿路径，不清空撤销记录。原稿修订已变化时返回 `REVISION_CONFLICT`。签名等内容可能丢失时，先展示预检提示，用户确认后再传入 `allowLoss: true`。JWORK 保留最终版标记。转为 ODP 前需要确认该标记会丢失。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/PresentationProtectionSample.cs)

嵌入 `PowerPointEditor` 时可通过 `SelectFinalCopyAsync` 接入宿主的文件选择器。回调收到原稿标识、修订和建议格式，返回 `PresentationPublishDestination` 或返回 `null` 取消。只有用户已确认替换文件时才将 `Overwrite` 设为 `true`。控件会重新核对修订并原子写入 PPSX 或 PPSM。

### PowerPoint 原包保存

打开已有的 PPTX、POTX、PPSX、PPTM、POTM 或 PPSM 后，修改可定位的文字、已有表格单元格、讲者备注、对象位置、旋转、翻转、替代文字或幻灯片隐藏状态，可用 `SaveAsync` 保持原格式保存。流式打开的会话可用同格式的 `SaveCopyAsync` 写出副本。更新写入原来的幻灯片或备注部件，沿用现有的文本格式、表格结构、关系和未涉及的部件。作品标识随包保存，以便再次打开后继续引用同一对象。 [PowerPoint 备注部件](https://learn.microsoft.com/en-us/office/open-xml/presentation/working-with-notes-slides)

`PreviewSave` 用 `PPT-PACKAGE-PRESERVED` 标记可沿用原包的修改。删除对象或更改源包中无法安全定位的结构时，如果可能丢失源内容，预览会提示另存副本，并通过 `PPT-PACKAGE-DEPENDENCY` 指向相关部件。签名及异常 VBA 部件沿用原有兼容性检查。 [原包保存回归用例](../tests/Jalium.Works.Tests/PresentationPackagePreservationTests.cs)

兼容的 Transitional 幻灯片可在原包末尾追加图形、组合、无外部资源的原生表格和带内嵌数据的图表。新增对象获得独立的原生标识，原部件的扩展、背景、对象以及关系继续使用原内容。追加并保存后，可以按原有保存规则继续修改对象文字、位置和表格内容。

### 旧版 PowerPoint 文稿

`PowerPointSdk.OpenAsync` 按二进制内容识别 PowerPoint 97–2003 文稿，`SourceFormat` 返回 `DocumentFormat.Ppt`。读取当前保存版本的页面顺序、备注和对象，支持文字段落、基础几何、组合、合并表格、部分母版图形、PNG/JPEG、隐藏页、基础切换和符合条件的包内 WAV 音频。 [PowerPoint 二进制格式](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-ppt/6be79dde-33c1-4c1b-8ccc-4b2301c08662)

未编辑的 PPT 可用 `SaveCopyAsync(stream, DocumentFormat.Ppt)` 逐字节复制。编辑后的 PPT 必须保存到新路径，可使用 PPTX、PPTM、ODP 或 JWORK。PPTM 和 JWORK 可保留读到的 VBA 项目。`PreviewSave` 会报告新的目标路径要求，以及旧式动画、外部对象、音视频、签名或自定义效果等无法等价转换的内容。加密文件需先解密。

```csharp
await using var legacy = await PowerPointSdk.OpenAsync("Archive.ppt");
const string destination = "Archive-converted.pptm";
var preview = legacy.PreviewSave(destination);
foreach (var notice in preview.Notices)
    Console.WriteLine(notice.Message);

// Run after the caller has approved the displayed conversion.
await legacy.SaveAsync(destination, new SaveOptions(AllowLoss: true));
```

### OpenDocument 演示文稿

`PowerPointSdk.OpenAsync` 从 ODP 包的媒体类型与清单识别 `DocumentFormat.Odp`。读入后使用现有的幻灯片事务和编辑控件，可编辑文字、基础图形、组合、图片、表格和备注。`SaveAsync` 支持 `.odp` 路径，`SaveCopyAsync` 支持 `DocumentFormat.Odp`。重新生成的文件使用 ODF 1.3。备注与讲义各自的纸张、字段和支持的母版图形以原生样式写入。各页备注母版不同时，编辑后的副本采用首个备注页的版式，各页讲者备注仍关联原来的幻灯片。兼容预览会列出版式合并和原日期格式的差异。 [OpenDocument 1.3 包格式](https://docs.oasis-open.org/office/OpenDocument/v1.3/OpenDocument-v1.3-part2-packages.html)

可保留普通母版图形、隐藏页、图形级跳转、淡入淡出与基础切换、自动推进时长、PNG、JPEG、受支持的 SVG，以及包内 WAV、MP3、M4A 和 MP4。`PreviewSave` 会提示原生对象动画、表格模板规则、自定义图形路径、图片裁剪、VBA、外部资源和高级媒体设置等差异。源包完整性受影响时，可通过另存副本提交已编辑的内容。 [OpenDocument 1.3 文档结构](https://docs.oasis-open.org/office/OpenDocument/v1.3/OpenDocument-v1.3-part3-schema.html)

### 演示文稿参考线

在「布局 → 网格与参考线」启用标尺。从上方标尺的空白处向幻灯片拖动可添加水平参考线，从左侧标尺可添加竖直参考线。可直接拖动已有参考线或它在标尺上的刻记。拖动时显示坐标，`Alt` 临时跳过网格与对象吸附，`Esc` 取消预览。松手后提交一次可撤销编辑。

单击参考线后，沿垂直于线的方向按方向键可微调。步长为一个网格间距或 1 点，按住 `Shift` 则移动十步。按 `Delete` 移除参考线。也可将水平线拖回上方标尺，或将竖直线拖回左侧标尺。参考线在整份演示文稿中共用，同方向的参考线各占一个位置。

`PowerPointSdk.SetGuide` 按标识添加或更新精准位置，精度为八分之一点。`PlaceGuide` 在当前页范围内使用网格与对象边缘或中心吸附。`NudgeGuide` 使用相同的坐标计算，`RemoveGuide` 按标识移除。通过 `GetViewSettings` 可读取参考线列表。

```csharp
var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 125.5);
PowerPointSdk.PlaceGuide(deck, slideId, guide);
PowerPointSdk.NudgeGuide(deck, slideId, guide.Id, direction: 1, bypassSnapping: true);
PowerPointSdk.SetGuide(deck, guide with { Position = 140.125 });
PowerPointSdk.RemoveGuide(deck, guide.Id);
```

`SlideStage` 的参考线预览、标尺刻记和读数使用 `PART_GuideOverlay`、`PART_GuideLine`、`PART_GuideMarker` 与 `PART_GuideReadout` 模板部件。

### 演示文稿画布变换

从选择窗格展开组合并选中成员，或双击画布上的组内形状。拖动成员或将焦点放在画布后按方向键，移动均按幻灯片坐标计算。组中还有子组合时，也可通过选择窗格选中子组合。关闭布局窗格后可在属性中输入 X、Y、宽、高和角度。

选中对象后，拖动边角控制点即可缩放。按住 `Shift` 保持比例，按住 `Ctrl` 以中心为锚点，两键可同时使用。缩放可吸附到网格、参考线和其他对象，按住 `Alt` 可临时跳过吸附。拖动圆形控制点可旋转选区，按住 `Shift` 时按 15° 步进。按 `Esc` 取消预览，松手后提交一次可撤销编辑。

`ResizeObjects` 接收控制点及相对拖动起点的幻灯片坐标位移，单位为点。单个对象沿自己的旋转坐标轴缩放，多选共用选区的外接框。`RotateObjects` 接收沿顺时针方向增加的角度，旋转轴心为当前选区的中心。两项操作均可传入 `expectedRevision`，提交后保留对象的标识、层级和组合关系。

`GetObjectGeometry` 读取计入父级组合的显示边界、角度与翻转，`SetObjectGeometry` 可按同一坐标精确写入。`MoveObjects`、`NudgeObjects`、`ResizeObjects`、`RotateObjects` 和 `ArrangeObjects` 均接受组内对象标识。组合及其成员各自映射到同一坐标空间，一次操作可选其中一层。`GroupObjects` 组合处于同层的对象，`UngroupObject` 释放子组合并保留成员显示位置。

```csharp
PowerPointSdk.ResizeObjects(deck, slideId, [shapeId], SlideResizeHandle.BottomRight,
    deltaX: 32, deltaY: 18, preserveAspectRatio: true, fromCenter: true);
PowerPointSdk.RotateObjects(deck, slideId, [shapeId], 31, snapToFifteenDegrees: true);
```

`SlideStage` 的控制点、旋转连接线与尺寸读数位于 `PART_TransformHandles` 模板层。替换模板时可沿用 `PART_ResizeTopLeft` 等八个边角部件，以及 `PART_RotationHandle`、`PART_RotationStem`、`PART_TransformBounds` 和 `PART_TransformReadout`。

### 演示文稿图片裁剪与替换

选中幻灯片上的独立图片，在右侧选择「裁剪图片」。拖动边缘或角部可更新预览，浅色区域显示被遮去的部分。可选矩形、圆角矩形、斜切角矩形、椭圆、三角形、直角三角形、菱形、平行四边形、梯形、五边形、六边形、八边形、箭头、燕尾、五角星、心形、十字和圆环。选择「应用」或按 `Enter` 提交一次可撤销编辑，按 `Esc` 取消。「重置裁剪」会清除裁剪范围和形状。

选择「自由轮廓」后，在图片上点击添加顶点，拖动顶点可微调。按 `Backspace` 移除末点，按 `Enter` 封闭轮廓，再应用裁剪。绘制时按 `Esc` 可返回形状选择。单一多边形可重新进入编辑，曲线或镂空轮廓可在此重绘。自定义 `SlideStage` 模板时，`PART_PictureOutlineEdges`、`PART_PictureOutlineNodes` 和 `PART_PictureOutlineGuide` 对应边界、顶点及指针引导线。

```csharp
PowerPointSdk.SetPictureCrop(deck, slideId, pictureId, new ImageCrop(.15, .10, .20, 0), SlidePictureMask.Ellipse);
PowerPointSdk.SetPictureOpacity(deck, slideId, pictureId, .65);
PowerPointSdk.ReplacePicture(deck, slideId, pictureId, await RasterAsset.OpenAsync(path));
PowerPointSdk.SetPictureCrop(deck, slideId, pictureId, null, SlidePictureMask.Rectangle);
```

`SetPictureCropWithAdjustments` 可在同一次编辑中设置裁剪、形状和该预设支持的 DrawingML 参数。例如，右箭头的 `adj1` 控制箭杆宽度，`adj2` 控制箭头长度。PPTX 和 JWORK 保留已识别的参数。

`SetPictureCropWithOutline` 将 `SlidePicturePath` 的整数坐标映射到裁剪后的边框，保留当前图片资源。每个子路径始于 `MoveTo`，终于 `Close`，可包含直线和二次或三次贝塞尔曲线。最多 256 条路径命令。使用与外轮廓相反的绕行方向可挖出镂空区域。PPTX 用原生 `a:custGeom` 保存单条填充路径中的多个子路径，JWORK 保留相同命令。含公式引导、圆弧命令、多条分层填充路径或未知预设的源轮廓会给出兼容提示。 [DrawingML 自定义几何](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.customgeometry?view=openxml-3.0.1)

```csharp
var outline = SlidePicturePath.Polygon(1000, 1000, [new(50, 600), new(230, 50), new(950, 200), new(780, 950)]);
PowerPointSdk.SetPictureCropWithOutline(deck, slideId, pictureId, new ImageCrop(.08, .11, .04, .09), outline);
```

```csharp
PowerPointSdk.SetPictureCropWithAdjustments(deck, slideId, pictureId, null,
    SlidePictureMask.RightArrow, [new("adj1", 40_000), new("adj2", 65_000)]);
```

`ImageCrop` 以原图的左、上、右、下比例描述可见源区域。SDK 可按标识编辑组合成员，并通过 `expectedRevision` 检查并发。替换资源保留对象标识、显示边界、裁剪、透明度、翻转、旋转和替代文字。默认控件模板的裁剪部件沿用变换层位置，以 `PART_CropTopLeft` 等八个部件独立定制外观。

桌面「图片透明度」滑杆会实时预览，选择「应用」后提交一次可撤销编辑。可按 `Esc` 放弃预览。SDK 的 `opacity` 从 `0`（完全透明）到 `1`（使用原图透明度），对应桌面从 100% 到 0% 的透明度。母版和版式装饰可使用 `SlideObject.PictureOpacity` 与 `SetMasterArtwork`、`SetLayoutArtwork` 编辑。

PPTX 保存原生源矩形、预设形状和整图透明度，JWORK 保存同一模型。PDF 使用透明度组保留受支持的 SVG 矢量路径，PNG 按图像像素合成。带透明通道的 PNG 会以图片设置乘原始像素透明度。 [DrawingML 图片透明度](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.alphamodulationfixed?view=openxml-3.0.1)

选中 PNG 或 JPEG 可打开「压缩图片」，比较当前和压缩后的像素尺寸与字节数，再选择「应用」。压缩依据显示框和裁剪区域计算像素密度，从原图采样。重复压缩使用同一原图。PPTX 的压缩原图通过图片扩展与嵌入关系保存，JWORK 保存对应的资源引用。「恢复压缩前原图」可恢复字节级原图并保留布局。编辑稿包含原图和压缩图。面向分发时，保存 PPTX 或 JWORK 压缩副本会省去副本里不再使用的原图。

```csharp
var preview = PowerPointSdk.PreviewPictureCompression(deck, slideId, pictureId, dotsPerInch: 150);
if (preview.CanApply)
    PowerPointSdk.ApplyPictureCompression(deck, preview);
await PowerPointSdk.SaveCompactCopyAsync(deck, output, DocumentFormat.Pptx);
PowerPointSdk.RestorePictureSource(deck, slideId, pictureId);
```

SDK 用快照修订验证压缩预览，受支持的组合成员按投影后的画面尺寸压缩。应用和恢复分别提交一次可撤销编辑。PNG 保留透明通道，JPEG 保留受支持的 RGB 色彩配置和方向标记。压缩结果大于或等于当前资源时会保留当前资源。

## 演示文稿查找与替换

`PowerPointSdk.Find` 按修订返回逐条匹配，包含幻灯片编号、故事类型、对象 ID、表格源单元格坐标、UTF-16 偏移和上下文。省略范围会搜索全部幻灯片，包含隐藏页。可通过 `SlideId` 限定单页，或通过 `SlideSearchSelection` 限定形状、组合及表格选区。命中组合成员时同时返回成员和顶层组合的 ID，合并单元格以左上角为源坐标并只返回一次。

```csharp
var options = new SlideSearchOptions(
    Query: @"FY\d{2}",
    Pattern: SlideSearchPattern.RegularExpression,
    MatchCase: true,
    Content: SlideSearchContent.Shapes | SlideSearchContent.Tables,
    SlideId: slideId);
var found = PowerPointSdk.Find(deck, options);
var preview = PowerPointSdk.PreviewReplace(deck, options, "FY27", revision: found.Revision);
foreach (var row in preview.Replacements)
    Console.WriteLine($"{row.Match.Location.SlideNumber}: {row.Match.Text} → {row.Replacement} {row.BlockedReason}");
if (preview.ChangeCount > 0)
    PowerPointSdk.ApplyReplace(deck, preview);
```

`SlideSearchFormat` 可按粗体、斜体和下划线筛选。查询留空时返回匹配格式的文字范围。替换文字按字面应用，命中公式时保留公式结构并在预览显示原因。预览绑定到原会话和修订，宿主确认后可一次提交和撤销。桌面选项可重新捕获当前选区。直接保存旧 PPTX 中的修改遵循源包保留规则，超出原部件编辑范围时可保存副本。 [PowerPoint 原包保存](#powerpoint-原包保存)

`MatchWholeWord` 会排除紧邻 Unicode 字母、数字、组合标记或下划线的命中。中文连续字串默认可做子串查询，需要按分隔符匹配时再开启全字选项。

`SlideSearchContent.All` 包括批注正文和回复。仅查讨论时可用 `SlideSearchContent.Comments`，只查演示内容时可用 `SlideSearchContent.All & ~SlideSearchContent.Comments`。结果的 `Location.Comment` 包含线程、消息、上级回复、作者、解决状态和锚点状态。已删除页面的讨论在整份文稿查询中返回原页标识和页码 0。选择组合会包含成员上的批注，单元格选区不包含整张表格的批注。按格式搜索会跳过没有可用字符格式的审阅消息。

```csharp
var query = new SlideSearchOptions("FY26", Content: SlideSearchContent.Comments) { MatchWholeWord = true };
var reviews = PowerPointSdk.Find(deck, query);
foreach (var match in reviews.Matches)
{
    var message = match.Location.Comment!;
    Console.WriteLine($"{message.Author}  {message.ThreadId}  {message.MessageId}  {match.Text}");
}
```

当替换会改写批注或回复原文时，预览中的 `BlockedReason` 会说明原因。可调用 [批注接口](#演示文稿批注) 追加回复。

### 演示文稿对象组合

在桌面的「布局」中使用对象列表多选，再选择「组合对象」。单击组合里的形状或图片可选中整组。选区支持拖动、对齐、翻转及层级操作。关闭布局窗格后，属性面板可编辑组合的名称、位置、尺寸和旋转。「取消组合」释放当前层的成员，保留各成员在幻灯片上的位置、旋转及显示方向。

```csharp
var groupId = Guid.NewGuid();
PowerPointSdk.GroupObjects(deck, slideId, groupId, [shapeId, pictureId], "项目标识");
PowerPointSdk.SetGroupGeometry(deck, slideId, groupId, new LogicalBounds(40, 60, 240, 120),
    rotation: 16, flipHorizontal: true);
var hit = PowerPointSdk.HitTestObject(deck, slideId, x: 140, y: 100);
PowerPointSdk.UngroupObject(deck, slideId, groupId);
```

`SlideObject.Group` 保存名称、成员坐标系和有序成员。`HitTestObject` 同时返回顶层选区和命中的成员 ID。组合与取消组合各提交一次可撤销编辑。PPTX 保存原生分组及成员关系，JWORK 保存同一结构。嵌套组合的编辑画布、PDF 和 PNG 共用位置计算。组合容纳受支持的独立对象，版式占位符保留与版式的关系。高级组合效果和母版上的组合装饰仍有兼容限制。 [PowerPoint 组合与坐标变换](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oe376/9ce071a0-4053-4714-9025-1951253cab2a)

### 形状效果与替代预览

在 PowerPoint 编辑器中选中有纯色填充的矩形、椭圆或文本框，展开属性栏的“形状效果”。阴影、发光、倒影、柔化边缘和立体厚度可以组合，支持调整强度、清除、撤销与重做。按 Esc 收起并将焦点返回标题。宿主可以替换 `PowerPointEditor` 的模板，`PART_ShapeEffects` 通过 `Effects` 命令和状态绑定到当前对象。

```csharp
var revision = session.GetSnapshot().Revision;
var effects = SlideShapeEffects.Create(
    shadow: new SlideShadow("#132544", .32, Blur: 8, Distance: 5),
    glow: new SlideGlow("#6676DB", .4, Radius: 12),
    reflection: new SlideReflection(Distance: 4, Opacity: .35, Extent: .5),
    softEdge: 2, depth: new SlideDepth(Height: 4));
PowerPointSdk.SetShapeEffects(session, slideId, objectId, effects, revision);
```

长度以磅计，方向为顺时针角度，透明度参数 `Opacity` 表示不透明比例。编辑器、PNG、PDF、打印与视频共用按填充轮廓绘制的静态近似。倒影只反映填充色，立体效果采用斜投影。文字纹理、组合、图片和复杂光照的效果不保证与 PowerPoint 一致。

原始 [DrawingML 效果列表](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.effectlist?view=openxml-3.0.1)、效果图和三维参数与替代预览分别保存。对 `item.Effects` 调用 `Capabilities(item)` 可检查以下标记。

| 属性 | 含义 |
| --- | --- |
| `Present` | 文件中的原始效果种类 |
| `StaticPreview` | 当前形状上能够近似显示的原始效果 |
| `PreservedOnly` | 仅保留参数的部分，包括未解析的主题色、内阴影或复杂三维相机 |
| `ApprovedAppearance` | 用户已选的整组替代外观。未选择时为 `None` |
| `RequiresSourcePackage` | 含外部关系、扩展或超出安全预算，须随原包保留 |

对有填充轮廓且原效果可以独立保存的对象，用户可在属性栏选择“使用轻投影预览”或“恢复默认预览”。SDK 调用方应先展示兼容性报告，让用户审阅后再写入对应版本。

```csharp
var preview = SlideShapeEffects.Create(shadow: new SlideShadow());
PowerPointSdk.SetStaticEffectPreview(session, slideId, objectId, preview, reviewedRevision);
```

传入 `null` 可撤销替代选择。替代外观只用于 Works 的显示与固定版式输出，在 JWORK 和 PPTX 的 Works 扩展中保存。其他程序可继续使用原生参数。原效果被外部修改或扩展损坏后，Works 会忽略失效的替代预览。直接用 `SetShapeEffects` 替换或清除只能保留的参数需要明确传入 `replacePreservedEffects: true`。导出 ODP 前会列出受影响的形状。

[完整示例](../samples/Jalium.Works.Sdk.Headless/PowerPointEffectExample.cs) 覆盖版本校验、撤销、两种文件的重开、替代预览及 PNG、PDF 输出。

### 图示与 SmartArt

在 PowerPoint 里选择「插入 → 图示」，或按 `Ctrl+Shift+I` 创建图示。选中已有图示时，同一快捷键会打开「图示设计」。也可以双击画布上的节点，直接选中它的文字。大纲中选择节点，按 `Ctrl+Enter` 应用文字，按 `Alt+↑` 或 `Alt+↓` 移动同级分支，按 `Alt+←` 提升一级，按 `Alt+→` 归到前一个同级节点下。按 `Esc` 放弃当前文字草稿，再按一次返回画布。布局、文字和节点操作均可撤销。

```csharp
var launch = new SlideDiagramNode(Guid.NewGuid(), "产品发布");
var design = new SlideDiagramNode(Guid.NewGuid(), "体验设计", launch.Id);
var plan = new SlideDiagram(SlideDiagramLayout.Hierarchy, [launch, design,
    new(Guid.NewGuid(), "质量验证", launch.Id)]);
var group = PowerPointSdk.CreateDiagram(session, slideId, new(60, 98, 840, 360), plan);

var revision = session.GetSnapshot().Revision;
var current = PowerPointSdk.GetDiagram(session, slideId, group, revision);
var updated = current.Insert(new(Guid.NewGuid(), "可用性测试", design.Id))
    .ChangeLayout(SlideDiagramLayout.HorizontalTree);
PowerPointSdk.SetDiagram(session, slideId, group, updated, revision);
```

`Nodes` 使用大纲顺序排列，每个父节点后紧跟完整子树。一个图示最多 256 个节点、32 层，每个标签最多 4,096 个 UTF-16 代码单元。节点 ID 同时标识组合里的文字形状。改名保留该形状的位置和外观，`Move` 移动整棵子树。默认 `Remove` 提升直接下级，明确传入 `includeDescendants: true` 可删除分支。至少保留一个节点。五种布局共用同一棵大纲，流程按大纲顺序连接，循环从第三个节点起首尾相连，矩阵隐藏连接线。复制整页会重新映射所有节点和连接点。取消组合后，各形状可以独立编辑，自动排布随之解除。

| 格式或操作 | 保存结果 |
| --- | --- |
| JWORK | 保留模型、节点、连接点与布局选择 |
| 新建图示或 PPTX 兼容副本 | 写入 PowerPoint 可编辑组合及节点关系扩展。在 Works 中重开仍可修改层级。在其他软件中删除扩展会仅剩形状和连接线 |
| 导入 SmartArt | 读取 [DrawingML 图示数据](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.diagrams.datamodel?view=openxml-3.0.1)、[节点关系](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.diagrams.connectionvalues?view=openxml-3.0.1) 和布局标识。未识别的算法按层级显示并给出兼容性提示，损坏的关系改为可读文字或占位符 |
| 原包更新 | 独占且无额外关系的简单模型支持增删和移动。单独改字时检查文字格式及[绘图缓存](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/052211cd-4f97-4860-aeb1-3fee41317937)，可一并修补才更新。复杂分支和布局替换需要确认兼容副本 |
| ODP | 保留可显示的形状和文字，导出前提示层级关系将丢失 |

[无窗口示例](../samples/Jalium.Works.Sdk.Headless/PowerPointDiagramExample.cs) 会执行节点插入、布局切换、撤销、重做，并重开两个格式检查连接点。

### 演示文稿连接线

在 PowerPoint 工具栏选择连接线路径，点击「连接线」，再指定起点和终点。靠近矩形、椭圆或文本框的连接点时可吸附。选中连接线后可以拖动两端，按住 Alt 可临时关闭吸附。连接线和目标必须位于同一层，同一组合中的成员可以相互连接。删除目标会将对应端点留在原位置，撤销会恢复连接。

```csharp
var connectorId = PowerPointSdk.CreateConnector(deck, slideId,
    new SlideConnectorPoint(80, 40), new SlideConnectorPoint(180, 100),
    new SlideConnector(SlideConnectorKind.OffsetElbow,
        new SlideConnectorAnchor(sourceShapeId, 3), new SlideConnectorAnchor(targetShapeId, 1)));
var connector = PowerPointSdk.GetConnector(deck, slideId, connectorId);
var (start, end) = SlideConnectorGeometry.GetEndpoints(connector);
```

`SetConnectorEndpoints` 同时提交两端，空锚点表示自由端点。坐标以点为单位，使用所在图层的坐标系。连接点索引从零开始，按 DrawingML 预设顺序排列。PPTX 和 JWORK 保留受支持的直线、单折线、双折线和端点关系。固定 PDF、PNG 和编辑画布共用连接线路径。ODP 导出保留端点位置，以直线表示折线并报告兼容差异。[原生连接线结构](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.presentation.connectionshape?view=openxml-3.0.1) · [无窗口验收示例](../samples/Jalium.Works.Sdk.Headless/SlideConnectorExample.cs)

`PowerPointSdk.SetMorphKey` 为对象设置跨页匹配名。`CreateMorphPlan` 使用指定修订的起止页，返回确定的匹配列表以及多义匹配提示。通过 `SlideMorphPlan.Evaluate(progress)` 读取 0 到 1 的中间帧，桌面放映与预览使用同一计划。[变形示例](../samples/Jalium.Works.Sdk.Headless/SlideMorphExample.cs)

`PowerPointSdk.InsertEquation` 插入独立公式，`SetInlineEquation` 按文本框段落和 UTF-16 偏移设置行内公式，`GetEquations` 返回位置和 `MathExpression` 结构。PPTX 保存原生 DrawingML OMML 和旧版文字回退。放映和固定页面使用相同的分式、根式、上下标等结构及文本基线。[PowerPoint 公式示例](../samples/Jalium.Works.Sdk.Headless/SlideEquationExample.cs)

`PowerPointSdk.GetMedia` 读取指定幻灯片和修订上的媒体。`PowerPointSdk.SetMediaObject` 原子提交媒体对象、可选封面和可选嵌入数据。支持 WAV、MP3、M4A 和 MP4，单个嵌入文件上限为 24 MiB。链接目标随文件保存，宿主显式选定本地文件后可播放。固定页面使用封面。[演示媒体示例](../samples/Jalium.Works.Sdk.Headless/SlideMediaExample.cs)

`InsertWorksheetAxis` 与 `DeleteWorksheetAxis` 使用工作表 ID、行列类型、从零开始的索引和数量。命令移动单元格，更新冻结位置及受影响的 A1 引用和命名区域。完全删除引用目标会生成 `#REF!`。插入导致已有数据超出工作表边界时，整批命令失败。

查找函数可读取工作表范围、数组常量和 `FILTER` 等公式生成的数组。`XLOOKUP` 可按一个键返回整行或整列，按一组键查找时保留键的行列形状并为每个键返回一个值。单键命中的工作表区域保有引用语义，可用于 `INDEX`、`ISREF`、`@` 和 `SUM(XLOOKUP(...):XLOOKUP(...))`。动态数组的锚点和范围随 XLSX 与 JWORK 保存。查找外部工作簿时从宿主提供的链接快照取值。 [无窗口查找示例](../samples/Jalium.Works.Sdk.Headless/ExcelLookupArraysExample.cs) · [XLOOKUP 参考](https://support.microsoft.com/en-gb/excel/functions/xlookup-function) · [XMATCH 参考](https://support.microsoft.com/en-us/excel/functions/xmatch-function)

`INDIRECT` 可用 A1 文本解析当前工作簿的单元格及范围。第二参数为 `FALSE` 时可用 R1C1 文本，包括 `R2C4`、`R[-1]C[-1]`、带工作表名的连续区域及整行或整列。 [INDIRECT 参考](https://support.microsoft.com/en-us/excel/functions/indirect-function)

`ExcelSdk.GetSpill(session, sheetId, address, revision)` 返回锚点、范围、行列数、阻塞类型及地址。向溢出目标格写入时整批返回 `SPILL_DESTINATION_READ_ONLY`。支持同工作簿的 `A1#` 和 `@` 引用，单个数组上限 100,000 个结果。函数包括 `FILTER`、`SORT`、`SORTBY`、`UNIQUE`、`SEQUENCE`、`RANDARRAY`、`TAKE`、`DROP`、`HSTACK`、`VSTACK`、`TOROW` 和 `TOCOL`。[溢出示例](../samples/Jalium.Works.Sdk.Headless/WorksheetSpillExample.cs)

#### Excel 函数兼容性

在「公式」中打开「函数兼容性」，或用 Ctrl+Shift+P 搜索同名命令。桌面初始目标为 Excel 2021。「需关注」显示目标版本过旧、本机仅支持部分用法、需要外部服务、暂不计算和未登记的函数。「全部函数」列出本工作簿实际使用的函数。版本标签表示函数首次可用的发行系列，具体渠道和账户仍可能影响可用性。版本与签名参考 [Microsoft Excel 函数目录](https://support.microsoft.com/en-us/excel/excel-functions-alphabetical)、[GROUPBY](https://support.microsoft.com/en-us/excel/functions/groupby-function) 和 [PIVOTBY](https://support.microsoft.com/en-us/excel/functions/pivotby-function)。

在使用 `Jalium.Works.Excel` 和 `Jalium.Works.Engine` 的应用中，可以直接检查会话的指定修订。省略目标版本时 SDK 按 Microsoft 365 检查。

```csharp
var catalog = ExcelSdk.GetFunctionCatalog();
var report = ExcelSdk.InspectFunctionCompatibility(session, ExcelFunctionVersion.Excel2021,
    revision: session.GetSnapshot().Revision, cancellationToken: token);
foreach (var item in report.Functions.Where(item => item.NeedsAttention))
    Console.WriteLine($"{item.Name}  {item.Location}  {item.Calls}  {item.Support}");
var latest = report.ForTarget(ExcelFunctionVersion.Microsoft365);
```

- `WorkbookFunctionCatalog.Find` 接受规范函数名和文件中的 `_xlfn.` 名称。目录提供签名、版本、服务类别与计算状态。可通过 `catalog.Length` 读取当前目录大小。
- `RequiresNewerVersion` 只比较目标版本。`ForTarget` 复用检查结果，不重新扫描工作簿。未登记的函数返回 `Unknown`，不推断最低版本。调用次数按公式中的静态调用位置计算，包含可检查的命名公式、验证规则、条件格式和表格列模板。报告会跳过隐藏工作表、隐藏名称、受保护的隐藏公式以及受保护表的规则和模板，并给出跳过数量。检查不会执行公式、发送参数或刷新缓存。
- `WorkbookFunctionCompatibility.InspectCell` 返回指定可见公式中的首个不可用调用。GROUPBY、PIVOTBY 等保留原式，IMAGE、TRANSLATE、DETECTLANGUAGE 等标记服务不可用。若导入了旧计算结果，请同时查看 `WorkbookCalculation.Inspect` 的 `ImportedStaleValue` 和 `NeedsRecalculation`。
- `session.PreviewSave(DocumentFormat.Xls)` 与 XLT 预检使用 `XLS-BIFF-EXPORT-FUNCTION` 逐函数列出版本冲突、写入器限制及未登记调用。实际能否写入由旧格式编码器另行检查，无法表达的公式仍会阻止写入。

三个正则函数可离线计算。输入 `=REGEXEXTRACT("Q4-0012","(Q\d)-(\d+)",2)`，当前格与右侧单元格分别显示 Q4 和 0012，提取结果保持文本类型。

| 函数 | 本机行为 |
| --- | --- |
| [REGEXTEST](https://support.microsoft.com/en-us/excel/functions/regextest-function) | 测试是否匹配，大小写参数 1 表示忽略大小写。 |
| [REGEXEXTRACT](https://support.microsoft.com/en-us/excel/functions/regexextract-function) | 模式 0 取首个匹配，1 横向列出全部匹配，2 横向列出首个匹配的捕获组。没有匹配时返回 `#N/A`。 |
| [REGEXREPLACE](https://support.microsoft.com/en-us/excel/functions/regexreplace-function) | 默认全部替换，正数从头计数，负数从尾计数。替换文本可用 `$1` 等编号引用捕获组。 |

本机采用 .NET 非回溯正则引擎，支持 Excel 所用 PCRE2 语法的一部分。模式和选项须为标量，输入区域支持测试、替换与逐格提取首个匹配。环视、模式内反向引用、无效参数返回 `#VALUE!`。模式最多 1,024 个 UTF-16 代码单元，单格文本最多 32,767 个。超出计算预算、输出长度或匹配超时时返回 `#LIMIT!`。 [可运行的 Native AOT 示例](../samples/Jalium.Works.Sdk.Headless/WorksheetFunctionExample.cs)

#### 区域交集与联合

在 D1 到 D3 中填入 100、12、18，在 F1 到 F3 中填入 200、40、35。在 H2 输入 `=SUM((D1:D3,F1:F3) 2:3)`，结果为 **105**。括号内的逗号把两列组成一组引用。后面的空格只保留这组引用与第 2 至 3 行重叠的单元格。直接输入 `=SUM(D1:D3,F1:F3)` 则会把第一行也加进来。

- 在命令搜索中输入「公式审计」，点击交集卡片上的「选中」，即可同时选中 D2:D3 和 F2:F3。也可在名称框中输入 `(D1:D3,F1:F3) 2:3`。
- 输入 `=SUM(D:D F:F)` 时两列没有共同单元格，结果为 [#NULL!](https://support.microsoft.com/en-gb/excel/correct-a-null-error)。可用 `IFERROR` 提供备用结果。
- [引用运算符](https://support.microsoft.com/en-us/excel/calculation-operators-and-precedence-in-excel)按冒号、交集空格、联合逗号的顺序结合。公式中的缩进、参数分隔符两侧的空格和字符串内的空格仍按各自语法处理。

```csharp
var audit = await ExcelSdk.AuditFormulaAsync(session, sheetId, new CellAddress(1, 7));
foreach (var area in audit.Intersections)
    Console.WriteLine($"{area.SheetId} · {area.Range}");
```

`Intersections` 列出在目标公式求值时得到的本地可见交集区域，相同区域只显示一次。`HasEmptyIntersection` 记录求值时是否遇到空交集，即使外层函数处理了错误也能查询。联合中的重复区域仍参与计算。隐藏公式不返回交集详情，未执行的条件分支不产生交集记录。多区域结果可用于 SUM、AREAS 和 INDEX 等接受区域引用的函数。单个矩形结果可溢出到相邻单元格。

[可运行示例](../samples/Jalium.Works.Sdk.Headless/WorksheetIntersectionExample.cs) 在内存中写入并重开 XLSX、ODS 和 XLS。ODS 在 [OpenFormula](https://docs.oasis-open.org/office/v1.2/csprd03/OpenDocument-v1.2-csprd03-part2.pdf#page=61) 中分别用 `!` 和 `~` 表示交集和联合。XLS 使用 [BIFF 引用运算符](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-xls/9310c3bb-d73f-4db0-8342-28e1e0fcb68f)。导出仍受目标文件的行列上限、函数支持范围和格式兼容性检查约束。

#### 公式错误定位

在公式栏或单元格里输入 `=SUM(1+*2)`，按 Enter。公式栏下方会提示第 8 个字符需要值或引用，单元格仍保留原值。点击「定位错误」即可选中 `*`。在公式栏中也可按 Ctrl+F2。若缺少末尾的右括号，光标会停在需要补齐的位置。修正后按 Enter 提交，按 Esc 可放弃草稿。

```csharp
const string input = "=SUM(1+*2)";
if (ExcelSdk.DiagnoseFormula(input) is { } issue)
{
    string token = input.Substring(issue.Start, issue.Length);
    Console.WriteLine($"{issue.Code} · {token} · {issue.Message}");
}
```

- `Start` 从 0 开始，`Start` 和 `Length` 都按含开头等号的原文 UTF-16 代码单元计算。长度为 0 表示插入位置。界面显示的字符序号从 1 开始，按文字簇计数。
- 德语和相对引用可同时使用。例如 `ExcelSdk.DiagnoseFormula("=SUMME(Z[-1]S;1,25;*3)", WorksheetFormulaLocale.DeDe, WorkbookReferenceStyle.R1C1, new CellAddress(4, 2))` 返回原文中星号的位置。请传入公式所属单元格作为相对引用的原点。
- 返回值是发现的首个语法问题。返回 `null` 只表示通过语法检查。检查不会解析名称的实际值、执行函数或更改修订号。参数个数错误、未知函数和计算错误仍由参数提示、兼容性检查或计算结果说明。
- 英语和简体中文 A1 模式可选择「按原式写入」，保留引擎暂时无法解析的表达式。该操作仍经过单元格写入和数据验证流程。德语或 R1C1 输入需要先成功转换。读取已保存的公式请使用 `ExcelSdk.GetCellFormula`，隐藏受保护的公式会返回 `null`。
- `ExcelSdk.AuditFormulaAsync` 返回的 `SyntaxDiagnostic` 对应审计结果中的规范公式 `Formula`。若错误由引用的其他单元格传入，请沿 `ErrorSources` 查看来源。隐藏公式的审计结果不包含原文和语法位置。

[IFNA](https://support.microsoft.com/en-us/excel/functions/ifna-function) 只在结果为 `#N/A` 时使用备用值。输入 `=IFNA({#N/A,2,#DIV/0!},7)`，横向三个结果依次为 7、2 和 `#DIV/0!`。需要处理其他常规计算错误时可用 `IFERROR`。德语 [WENNNV](https://support.microsoft.com/de-de/excel/logical-functions-reference) 使用分号分隔参数。保存为 XLSX 时自动添加 `_xlfn.` 前缀，选择 Excel 2010 作为兼容性目标会提示版本不符。

[Native AOT 示例](../samples/Jalium.Works.Sdk.Headless/WorksheetDiagnosticsExample.cs) 同时检查本地化错误范围和 XLSX 重开后的逐格结果。

#### Excel 文本公式

在公式栏或单元格中键入 `=MID(A1,`，编辑器会显示第二个参数「起始位置」。按 F2 可以带着光标和选区切换编辑位置。编辑过程中只读取光标所在的函数调用，提交后才重算。参数提示可识别嵌套调用、字符串内的逗号、带引号的表名、表格列、数组常量以及德语公式的分号。

```csharp
const string draft = "=MID(A1,";
var hint = ExcelSdk.GetFormulaHint(session, sheetId, draft, draft.Length);
if (hint is not null)
    Console.WriteLine($"{hint.DisplayName} · {hint.ArgumentIndex + 1} · {hint.Parameter}");
```

`ArgumentIndex` 从 0 开始。光标偏移、`NameStart` 和 `NameLength` 使用 UTF-16 代码单元，并保留开头的等号。可选参数通过 `IsOptional` 标记。遇到无法确定的可变参数，`Parameter` 可能为空。若没有活动调用、名称未登记，或同名局部函数遮蔽了内置函数，方法返回 `null`。调用不会执行草稿，也不会更改文档的修订号。

| 任务 | 示例 | 结果 |
| --- | --- | --- |
| 保留前导零 | `=RIGHT("订单007",3)` | 文本 007 |
| 按字符提取 | `=MID("甲🧭乙",2,1)` | 🧭 |
| 忽略大小写和匹配任意一个字符 | `=SEARCH("A?B","甲a🧭b")` | 2 |
| 替换指定的匹配项 | `=SUBSTITUTE("甲-乙-丙","-","/",2)` | 甲-乙/丙 |
| 使用工作簿日期系统 | `=TEXT(DATE(2026,3,8),"yyyy-mm-dd")` | 文本 2026-03-08 |
| 读取指定分隔符的数值 | `=NUMBERVALUE("2.500,27",",",".")` | 数值 2500.27 |
| 读取双字节文本 | `=MIDB("京A",3,1)` | A |

字符函数支持标量、区域和动态数组。输入 `=MID(A1:A3,3,3)` 时，三个结果占用同一列中的三行。目标位置有内容时，锚点返回 `#SPILL!`。以下是与外部文件交换时需要核对的细节。

- `LEN`、`LEFT`、`RIGHT`、`MID`、`REPLACE`、`FIND` 和 `SEARCH` 按 Unicode 码点计数，位置从 1 开始。一个代理对占一个位置，组合符、变体选择符和连接符各占一个位置。编辑器移动和删除则按字素簇处理。查找时 `FIND` 区分大小写并按字面匹配，`SEARCH` 支持 `*`、`?` 和 `~` 转义。 [Microsoft 兼容性版本](https://support.microsoft.com/en-gb/excel/compatibility-versions) · [SEARCH](https://support.microsoft.com/en-us/excel/functions/search-function)
- `LENB`、`LEFTB`、`RIGHTB`、`MIDB`、`REPLACEB`、`FINDB`、`SEARCHB` 以及 `CHAR`、`CODE` 使用 Windows 简体中文代码页 936。双字节截取在半个字符处用空格补位，遇到该代码页无法表示的文本会返回 `#VALUE!`。其他语言环境的结果可能不同。需要交换完整 Unicode 字符时，优先用 `UNICHAR` 和 `UNICODE`。 [MIDB 语言行为](https://learn.microsoft.com/zh-hk/openspecs/office_standards/ms-oe376/d8a4dbca-7634-4282-90d9-59b04c5b00cf) · [XLS 函数表](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-xls/00b5dd7d-51ca-4938-b7b7-483fe0e5933b)
- `TEXT` 使用 Works 已支持的单元格格式代码和工作簿的 1900 或 1904 日期系统。`NUMBERVALUE` 省略分隔符时固定使用小数点和逗号分组。跨区域交换建议显式传入两个分隔符。另支持 `PROPER`、`EXACT`、`CLEAN`、`T` 和 `REPT`。结果长度上限为 32,767 个 UTF-16 代码单元。 [NUMBERVALUE](https://support.microsoft.com/en-us/excel/functions/numbervalue-function) · [可运行的 Native AOT 示例](../samples/Jalium.Works.Sdk.Headless/WorksheetCharactersExample.cs)

可在公式栏输入文本公式，也可通过 SetCells 提交。TEXTBEFORE 和 TEXTAFTER 支持按指定出现次数从头或从尾查找、区分大小写、将文本边界作为分隔符、指定未匹配时的返回值。TEXTJOIN 按行遍历范围或数组，可保留或跳过空值，结果上限为 32,767 个字符。 [TEXTBEFORE](https://support.microsoft.com/en-us/excel/functions/textbefore-function) · [TEXTAFTER](https://support.microsoft.com/en-us/excel/functions/textafter-function) · [TEXTJOIN](https://support.microsoft.com/en-gb/office/textjoin-function-357b449a-ec91-49d0-80c3-0e8fc845691c)

例如 A1 为「北,西;南,东」时，在 E1 输入 =TEXTSPLIT(A1,",",";")，结果覆盖 E1:F2。在 H1 使用 =TEXTJOIN("/",TRUE,E1#) 可得到「北/西/南/东」。TEXTSPLIT 支持多个分隔符、忽略空项、匹配大小写和对不齐行的填充值，默认填 #N/A。用 CalculateAsync 读取重算结果，或用 ExcelSdk.GetSpill 查询溢出范围和阻挡位置。 [Native AOT 示例](../samples/Jalium.Works.Sdk.Headless/ExcelTextFormulasExample.cs) · [TEXTSPLIT](https://support.microsoft.com/en-us/excel/functions/textsplit-function)

新写入的 XLSX 使用四个函数的标准 _xlfn. 名称，并保存动态数组锚点与投影。保留原包的局部保存会在打开时重算已有动态数组。ODS 的高级文本数组继续使用现有兼容性提示。 [Microsoft XLSX 函数规范](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/5d1b6d44-6fc1-4ecd-8fef-0b27406cc2bf)

`ExcelSdk.GetArrayFormulas` 读取工作表的固定范围 CSE 公式，`SetArrayFormula` 和 `DeleteArrayFormula` 可整组提交、重设范围和删除。普通单元格编辑会拒绝部分覆盖。`SetLegacyImplicitIntersection` 控制普通标量公式使用传统隐式交集。XLSX 和 JWORK 可在同一工作簿保留 CSE 声明与动态数组。[传统数组示例](../samples/Jalium.Works.Sdk.Headless/WorksheetLegacyArrayExample.cs)

`LET` 和 `LAMBDA` 支持词法作用域、闭包和命名函数。可使用现有 `SetWorkbookName` 保存函数定义。支持 `MAP`、`REDUCE`、`SCAN` 和 `ISOMITTED`，命名函数可以返回溢出数组。调用深度达到 64 层后返回确定错误。`MAP` 要求数组同形，`MAP` 与 `SCAN` 的单项结果需要是标量。[LAMBDA 示例](../samples/Jalium.Works.Sdk.Headless/WorksheetLambdaExample.cs)

`ExcelSdk.ReadPivotSource` 和 `PreviewPivot` 读取源字段及当前聚合预览。`SetPivot`、`RefreshPivot` 和 `DeletePivot` 按修订提交修改。`DrillDownPivot` 返回参与指定汇总单元格的源行。`GetPivotTables` 可读取指定修订保存的透视表。[透视表示例](../samples/Jalium.Works.Sdk.Headless/WorksheetPivotExample.cs)

#### Excel 数据透视表字段布局

`PivotFieldLayout.From` 从已有定义创建字段草稿。`Rows`、`Columns`、`Values` 和 `Filters` 保留各区顺序。`Move` 的起点是区内索引，源字段区使用缓存字段索引。目标索引表示移除源项前的插入位置，可以等于区域长度。把已放置的字段移回源字段区会把它从布局移除。值区域内排序保留汇总方式和标题，筛选区域内排序保留当前成员。

下面将源字段 `Channel` 放到行区首位。读取和提交使用同一修订，布局与汇总结果作为一个可撤销编辑写入。移动字段只改变草稿。

```csharp
long revision = workbook.GetSnapshot().Revision;
var pivot = ExcelSdk.GetPivotTables(workbook, reportSheetId, revision).Single();
int channel = pivot.Cache.Fields.IndexOf("Channel");

var layout = PivotFieldLayout.From(pivot.Definition);
layout = layout.Move(pivot.Cache,
    new PivotFieldMove(new(PivotFieldArea.Source, channel), new(PivotFieldArea.Row, 0)),
    out _);

ExcelSdk.SetPivotFieldLayout(workbook, reportSheetId, pivot.Definition.Id, layout, revision);
```

新放入值区的数值字段默认求和，文本或混合字段默认计数。新放入筛选区的字段使用 `AllMembers = true`。选中空白成员使用 `Member = FormulaValue.Blank` 和 `AllMembers = false`。XLSX 和 JWORK 保留两种筛选状态。调序沿用缓存，`RefreshPivot` 从源区域更新缓存。

#### Excel 数据透视表报表布局

`WorkbookPivotReportLayout` 指定紧凑、大纲或表格形式。按源字段索引设置 `WorkbookPivotRowFieldLayout`，可为每级字段保留独立的重复标签和分类汇总位置。`Uniform` 为当前行字段生成常用统一配置。表格形式的分类汇总位于组下方。

```csharp
long revision = workbook.GetSnapshot().Revision;
var pivot = ExcelSdk.GetPivotTables(workbook, reportSheetId, revision).Single();
var report = WorkbookPivotReportLayout.Uniform(
    WorkbookPivotReportForm.Outline, pivot.Definition.RowFields,
    repeatLabels: true, subtotals: WorkbookPivotSubtotalPosition.Top);
ExcelSdk.SetPivotReportLayout(workbook, reportSheetId, pivot.Definition.Id, report, revision);
```

设置报表布局会复用当前缓存并重新计算报表位置，应用前检查输出区。父级分类汇总用原始记录计算，下钻返回参与该组汇总的源行。行字段、列字段与度量保持相同时，布局变化会按组和度量转移已有汇总格式。XLSX 和 JWORK 保存版式、标签、分类汇总及总计。原生 Excel 互通覆盖三种统一行版式及按字段设置的自动行分类汇总。 [Excel 报表形式](https://learn.microsoft.com/en-us/office/vba/api/excel.pivottable.rowaxislayout) · [Excel 重复项目标签](https://learn.microsoft.com/en-us/office/vba/api/excel.pivottable.repeatalllabels)

#### Excel 数据透视表值显示方式

值字段默认显示原始汇总。也可以选择总计、行总计、列总计、父级行、父级列或指定基准字段的百分比。最后一种方式的 `baseField` 是行或列区域中字段的源索引。深度不足以包含基准字段的汇总位置留空。按父级计算时，分母是零或错误值的位置留空。

```csharp
ExcelSdk.SetPivotValueDisplay(session, reportId, pivotId, measureIndex: 0,
    WorkbookPivotValueDisplay.PercentOfParentRowTotal, expectedRevision: revision);

var pivot = ExcelSdk.GetPivotTables(session, reportId).Single(item => item.Definition.Id == pivotId);
var draft = PivotFieldLayout.From(pivot.Definition)
    .DuplicateValue(pivot.Cache, 0)
    .ShowValuesAs(1, WorkbookPivotValueDisplay.PercentOfParentTotal, baseField: 1);
ExcelSdk.SetPivotFieldLayout(session, reportId, pivotId, draft);
```

按完成筛选后的原始记录计算分子和分母，平均值保留记录权重。关闭行或列总计仍可计算对应百分比。布局草案中的 `ShowValuesAs` 可先用于预览，提交后可以撤销，并可继续下钻到源行。基准字段在行列之间移动时随该字段保留，移出行列区域时相关值字段恢复为原始汇总。可通过值字段的 `NumberFormatCode` 或 `BuiltInNumberFormatId` 指定格式。XLSX 和 JWORK 保存值显示方式、基准字段和数字格式。 [Excel 的值显示方式](https://support.microsoft.com/en-us/excel/show-different-calculations-in-pivottable-value-fields)

#### Excel 数据透视表日期分组

`SetPivotDateGrouping` 用源区域的零起始列索引指定日期字段，并将设置作为一次可撤销编辑提交。传入 `null` 取消该列的日期分组。`GetPivotFieldCache` 返回包含分组字段的布局视图，可传给 `PivotFieldLayout.Move` 与 `DuplicateValue`。原始缓存和下钻仍按源区域的列顺序返回日期序列值。

```csharp
ExcelSdk.SetPivotDateGrouping(session, reportId, pivotId, sourceField: 0,
    new WorkbookPivotDateGrouping([WorkbookPivotDateUnit.Years,
        WorkbookPivotDateUnit.Quarters, WorkbookPivotDateUnit.Months]),
    expectedRevision: revision);

var fields = ExcelSdk.GetPivotFieldCache(session, reportId, pivotId);
var pivot = ExcelSdk.GetPivotTables(session, reportId).Single(item => item.Definition.Id == pivotId);
var draft = PivotFieldLayout.From(pivot.Definition);
```

可给 `Start` 和 `End` 提供不含时区的日期时间。留空的边界在刷新时随日期范围更新。早于起点、晚于终点的记录分别归入边界组，源日期为空的记录进入起点之前一组。小于等于结束时间的记录包含在区间内。单独按日使用 `DayInterval` 可建立多天分段。一天的分组按月日循环，加入年份可逐年区分。XLSX 和 JWORK 保存分组、日期系统、区间和项目标签。 [Excel 日期分组](https://support.microsoft.com/en-us/excel/get-started/group-or-ungroup-data-in-a-pivottable)

#### Excel 数据透视表计算字段

`SetPivotCalculatedField` 在一个修订中创建或更新计算字段。名称不区分大小写，引号中的空格及符号保留。传入 `null` 删除字段。公式仍被其他字段引用时，编辑会保留当前修订。使用 `addToValues: false` 可只定义公式，之后将字段拖入值区。预览可用 `WorkbookPivots.ConfigureCalculatedField` 修改布局草稿。

```csharp
ExcelSdk.SetPivotCalculatedField(session, reportId, pivotId, "毛利率",
    "=IFERROR((销售额-成本)/销售额,0)", expectedRevision: revision);
var fields = ExcelSdk.GetPivotFieldCache(session, reportId, pivotId);
```

公式支持字段名、算术、百分号、比较、常用标量函数与对其他计算字段的引用。名称含空格或符号时用单引号包住，例如 `='Unit Cost'/Sales`。每个分组和总计先对引用源字段求和，再求公式值。横向总计继承当前显示层级的明细公式错误。排序和数值筛选使用公式的原始结果，百分比显示在此结果上继续计算。刷新沿用公式重新汇总源数据，下钻返回参与汇总的源记录。XLSX 使用原生缓存计算字段，JWORK 保存相同的定义。 [Excel 计算字段公式](https://support.microsoft.com/en-us/excel/calculate-values-in-a-pivottable)

#### Excel 数据透视表无数据项目

`ExcelSdk.SetPivotMissingItems` 在一次可撤销的修订中设置刷新保留数量及需要显示空项的行列字段。保留数量传入 `null` 表示自动，传入 `0` 表示刷新时清除历史。整数上限由 `WorkbookPivots.MaximumMissingItemsPerField` 提供，工作簿的缓存预算同时生效。显示设置可直接预览和应用，缓存保留规则在下一次 `RefreshPivot` 时生效。 [Excel 透视缓存](https://learn.microsoft.com/en-us/office/vba/api/excel.pivotcache.missingitemslimit) · [Excel 字段显示](https://learn.microsoft.com/en-us/office/vba/api/excel.pivotfield.showallitems)

```csharp
var pivot = ExcelSdk.GetPivotTables(session, reportId).Single();
ExcelSdk.SetPivotMissingItems(session, reportId, pivot.Definition.Id,
    retainPerField: 25, showItemsWithoutData: [pivot.Definition.RowFields[0]]);
ExcelSdk.RefreshPivot(session, reportId, pivot.Definition.Id);
```

`WorkbookPivots.ConfigureMissingItems` 可设置草稿。传入空字段数组时恢复仅显示有数据的项目。通过 `WorkbookPivots.MembersFor(cache, field, includeMissing: true)` 可读取包含历史项和空日期区间的选择列表。缓存的 `RetainedMembers` 记录当前已无对应源行的字段项目，`Records` 仍是源记录快照。XLSX 与 JWORK 保留两者。空白交叉点可参与值筛选的比较，显示仍为空白，且下钻结果没有额外源行。

#### Excel 数据透视表计算项

`SetPivotCalculatedItem` 为源区域的零起始列索引创建或更新一个项目公式。传入 `null` 删除该项目。使用 `MovePivotCalculatedItem` 可在整张透视表的公式列表中改变求解顺序。两个计算项相交时，后求解的公式使用前面公式产生的交叉值。

```csharp
ExcelSdk.SetPivotCalculatedItem(session, reportId, pivotId, field: 1, "线上合计",
    "='官网'+'小程序'", expectedRevision: revision);
```

计算项可引用同字段的其他项目或计算项。带空格的名称用单引号包住，可用 `渠道[官网]` 明确所属字段。隐藏的源项目仍可供公式引用。项目公式在最细的行列交叉点求值，结果计入分类汇总和总计，支持求和、计数和百分比显示。预览用 `WorkbookPivots.ConfigureCalculatedItem` 更新草稿。XLSX 与 JWORK 保留公式、项目及求解顺序，源缓存保留原始行。同一报表同时使用日期分组与计算项时，JWORK 保留可编辑定义，Excel 副本可在确认后保存报表单元格结果。 [Excel 透视表公式](https://support.microsoft.com/en-us/excel/calculate-values-in-a-pivottable)

#### Excel 数据透视表排序与筛选

`WorkbookPivotAxisOptions` 设置行列字段的 `Sorts`、`LabelFilters`、`DateFilters`、`ValueFilters` 和 `HiddenMembers`。字段使用 `GetPivotFieldCache` 中的零起始索引。值字段使用其唯一的显示名称。名称与值在布局中一起移动。预览时把选项赋给透视表定义的 `AxisOptions`。提交时可调用 `SetPivotAxisOptions`，传 `null` 可清除整份透视表的行列规则。

```csharp
var rules = new WorkbookPivotAxisOptions
{
    Sorts =
    [
        new WorkbookPivotSort(0, WorkbookPivotSortDirection.Descending)
        {
            Measure = "Revenue",
            OppositeAxisPath = [FormulaValue.String("Store")]
        }
    ],
    LabelFilters = [new(1, WorkbookPivotFilterOperator.NotBeginsWith, "停售")],
    ValueFilters = [new(0, "Revenue", WorkbookPivotFilterOperator.TopCount, 5)]
};
ExcelSdk.SetPivotAxisOptions(session, reportId, pivotId, rules, expectedRevision: revision);
```

`OppositeAxisPath` 使用对侧字段从外至内的类型化项目值。留空基于整个行或列组的汇总。排序和值筛选使用所选度量的原始汇总值。等于、不等于、前后缀和包含条件支持 `*`、`?` 与 `~` 转义。日期条件可指定时刻和范围，`WholeDays` 按日比较。日期分组产生的标签可直接按文本筛选。

页筛选、标签、日期和手动隐藏先限制记录。多个值筛选按数组顺序执行，每个筛选在该字段的父组中汇总。排名边界保留并列项。仅在对侧被值筛选排除的项目仍可作为本侧标签出现，交叉位置显示空值。值规则比较时空汇总按零参与。总计、父级百分比及下钻使用通过筛选的记录。刷新后根据原规则计算新数据。XLSX 和 JWORK 保存条件及顺序，支持原生 Excel 的固定日期比较、自动排序范围及手动隐藏项目。 [Excel 透视筛选](https://learn.microsoft.com/en-us/office/vba/api/excel.pivotfilters.add) · [Excel 自动排序](https://learn.microsoft.com/en-us/office/vba/api/excel.pivotfield.autosort)

### Excel 切片器与时间线

`ExcelSdk.SetSlicer` 将连接、筛选和工作表视图一次提交到文档会话。透视表连接使用相同的工作表源区域。普通表格连接使用各表中对应的字段标题。可用 `GetSlicerFields` 和 `GetCompatibleSlicerConnections` 查询可选字段及报表。

```csharp
var report = new WorkbookSlicerConnection(reportSheetId, pivotId, WorkbookSlicerTargetKind.PivotTable);
var links = ExcelSdk.GetCompatibleSlicerConnections(session, report, "Channel", WorkbookSlicerKind.Members);
var slicer = new WorkbookSlicer(Guid.NewGuid(), "Channels", "Channel", WorkbookSlicerKind.Members, links)
{
    Views = [new(Guid.NewGuid(), reportSheetId, "ChannelPicker", "渠道", new(new(new(2, 6))))
        { Columns = 2, Style = "SlicerStyleLight2" }]
};
ExcelSdk.SetSlicer(session, slicer);
ExcelSdk.SelectSlicerMembers(session, slicer.Id, [FormulaValue.String("Web"), FormulaValue.String("Store")]);
var state = ExcelSdk.GetSlicerState(session, slicer.Id);
```

成员用类型化值表示，区分数字、文本、布尔值与空白。多个切片器在各自连接的报表上按交集筛选，表格的手动筛选也参与计算。`SetSlicerConnections` 更新联动范围，`ClearSlicer` 恢复全部成员。`RefreshSlicer` 刷新相关报表和连接，共享源数据快照。已选项目从源数据消失时，从选择中移除，仍留在缓存的历史项在视图中显示为无数据。选择全部失效时恢复为全部成员。

日期字段可建立 `WorkbookSlicerKind.Timeline`。用 `SelectTimelineDates` 和 `WorkbookTimelineRange` 指定包含首尾的日历日期。视图的 `Unit` 可按年、季度、月和日浏览数据，切换粒度保留已选日期区间。日期转换使用工作簿自身的日期系统。 [Excel 切片器](https://support.microsoft.com/en-us/excel/get-started/use-slicers-to-filter-data) · [Excel 透视表时间线](https://support.microsoft.com/en-au/excel/create-a-pivottable-timeline-to-filter-dates)

JWORK 保存完整的选择与连接。XLSX 使用原生表格切片器、同缓存透视表切片器和同缓存透视表时间线。跨多个普通表格、普通表格的时间线以及部分共享字段的组合，在 XLSX 中把筛选后的结果交给 Excel，并用工作簿扩展保存 Jalium Works 可编辑的连接。保存预览通过 `XLS-SLICER-CONNECTION` 标记这些连接。

### Excel 数据连接

`ExcelSdk.DataConnectors` 列出来源类型。`PreviewDataConnectionAsync` 读取由宿主提供的文本字节，`PreviewBoundDataConnectionAsync` 使用宿主显式绑定的运行时来源。预览返回列模式、样本和步骤诊断，`ApplyDataConnection` 在生成预览的工作簿修订加载结果。已有连接通过原 ID 刷新。`SchemaChanges` 与 `OutputSchemaChanges` 分别列出来源和结果变化，`RequiresSchemaConsent` 为真时需要显式传入 `acceptSchemaChange: true`。`RemoveDataConnection` 移除连接记录并保留已加载单元格。

| 连接器 | 运行时绑定 | 可配置内容 |
| --- | --- | --- |
| CSV、TSV、文本、JSON、XML | `WorkbookFileDataInput` | 指定文件、编码、分隔符和首行选项。JSON 和 XML 使用平面标量记录 |
| 文件夹 | `WorkbookFolderDataInput` | 读取顶层匹配格式的文件，按列名对齐并附加文件名 |
| 工作簿 | `WorkbookFileDataInput` | 指定工作表和 A1 区域，读取当前计算值。默认使用首个可见数据工作表 |
| HTTP、OData | `WorkbookWebDataInput` | 显式地址和可选 Authorization。HTTP 解析所选格式，OData 解析 JSON 集合 |
| SQLite | `WorkbookSqliteDataInput` | 系统 SQLite 库以只读方式打开文件，执行一条 SELECT |
| 宿主数据库 | `WorkbookDatabaseDataInput` | 在调用者提供的 `DbConnection` 上执行查询。调用者保留连接所有权 |
| ODBC、OLE DB | `WorkbookDriverDataInput` | 使用本机已安装的驱动或提供程序执行查询。OLE DB 需要 Windows 64 位 |

```csharp
await using var workbook = ExcelSdk.Create();
var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
var definition = new WorkbookDataConnectionDefinition(
    Guid.NewGuid(), "月度订单",
    new(WorkbookDataConnector.Folder, "订单文件夹") { Representation = WorkbookDataConnector.Csv },
    sheet.Id, new CellAddress(0, 0), []);
var preview = await ExcelSdk.PreviewBoundDataConnectionAsync(
    workbook, definition, new WorkbookFolderDataInput(ordersDirectory),
    cancellationToken: cancellationToken);
if (preview.CanApply && !preview.RequiresSchemaConsent)
    ExcelSdk.ApplyDataConnection(workbook, preview);
```

#### 查询步骤

按执行顺序填入 `WorkbookDataConnectionDefinition.Steps`。预览中的 `Steps` 包含每步的输入列、输出列、记录总数、前八条样本和错误行。修改定义后可重新预览并检查下游列是否仍然可用。只有 `CanApply` 为真的预览可以加载。

| 步骤 | 用法 |
| --- | --- |
| `SelectColumns`、`ConvertColumn` | 指定要保留的有序列名，或将单列转换为数值、布尔或文本 |
| `Append` | 用 `AppendConnectionId` 指定已加载连接，按列名追加并用空值填充缺列 |
| `Merge` | 在 `Columns` 和 `Merge.RightKeys` 中依次指定多列键。支持内连接、三种外连接、左右反连接及左右半连接。可指定右侧展开列和列名前缀 |
| `Group` | 指定分组列和一个或多个 `Aggregates`。支持行数、非空计数、求和、平均、最小值和最大值。空分组列对全表汇总 |
| `Pivot` | 选一列生成列名，并指定值列。可预先列出固定列值，有重复交叉项时可选汇总方法 |
| `Unpivot` | 将选中列或保留列之外的列转成属性和值两列，跳过空值 |
| `AddColumn` | 指定新列名称和标量表达式。可引用列，使用常量、算术、比较、`if … then … else`、`??`、文本拼接和支持的 `Text.*`、`Number.*`、`Logical.From` 函数 |

下面的步骤合并一个已经加载的倍率表，再按区域汇总校正金额。用 `GetDataConnections` 获取 `ratesConnectionId`，并使用新的定义生成预览。

```csharp
var adjustedOrders = definition with
{
    Steps =
    [
        new(WorkbookDataStepKind.Merge, ["区域"])
        {
            Merge = new(ratesConnectionId, ["区域"], WorkbookDataJoinKind.LeftOuter)
            { ExpandColumns = ["倍率"], Prefix = "定价." }
        },
        new(WorkbookDataStepKind.AddColumn, ["校正金额"])
        { Expression = "[数量] * [单价] * ([定价.倍率] ?? 1)" },
        new(WorkbookDataStepKind.Group, ["区域"])
        { Aggregates = [new("合计", WorkbookDataAggregateKind.Sum, "校正金额")] }
    ]
};
```

单连接预览的合并与追加读取该修订中已加载的单元格。批量刷新按依赖使用本轮上游数据。两种方式都在 `References` 中记录连接 ID、结果哈希和加载时间。引用缺失、形成循环或加载区域已被手工改动会返回诊断。自定义列使用受限标量表达式。完整 M 执行见功能验收矩阵的 XLS-070。 [功能验收矩阵](requirements.csv)

#### 批量和定时刷新

`PreviewDataRefreshAsync` 默认读取工作簿中的全部连接。传入连接 ID 可以限制刷新目标，所需的上游会自动纳入，每个连接在本轮只执行一次。预览包含每个来源的读取时间、尝试次数、模式变化和诊断。使用 `ApplyDataRefresh` 在生成预览的修订一次提交，或用 `RefreshDataConnections` 和 `RefreshDataConnectionsAsync` 一步完成。任一连接失败、取消或修订发生变化时，工作簿保留上一次完整结果。提交成功后可一次撤销。

```csharp
var bindings = new Dictionary<Guid, WorkbookDataInput>
{
    [ordersId] = new WorkbookFileDataInput(ordersPath),
    [ratesId] = new WorkbookWebDataInput(ratesAddress, ratesAuthorization)
};
var privacy = new WorkbookDataPrivacyOptions(WorkbookDataCombinePolicy.SamePrivacyGroup)
{
    Groups = ImmutableDictionary<Guid, string>.Empty.Add(ordersId, "定价").Add(ratesId, "定价")
};
var options = new WorkbookDataRefreshOptions { Privacy = privacy, RetryCount = 2 };
var batch = await ExcelSdk.PreviewDataRefreshAsync(workbook, bindings, [ordersId], options,
    cancellationToken: cancellationToken);
if (batch.CanApply && !batch.RequiresSchemaConsent)
    ExcelSdk.ApplyDataRefresh(workbook, batch);
```

默认 `InWorkbook` 允许连接在工作簿内合并。选择 `SamePrivacyGroup` 时，追加和合并的两侧及间接上游都需要宿主分配相同的隐私组。检查在访问数据源前完成。创建或编辑单个查询时，可用接受 `WorkbookDataPrivacyOptions` 的 `PreviewBoundDataConnectionAsync` 重载检查已有缓存引用。每个连接器只接收本连接的读取参数，合并在本地内存中执行。

`RetryCount` 支持 0 到 3 次重试，默认 1 次。短暂网络错误、部分 HTTP 状态、文件读取中断，以及声明可重试的 ADO.NET 错误可在退避后重试。身份验证失败和数据无效会返回诊断。通过 `RefreshDataConnectionsOnIntervalAsync` 消费每一轮结果。该迭代器在每次等待结束后调用宿主绑定工厂，方便替换已过期的凭据。每轮依次读取并提交，无论从上轮返回的是成功还是来源错误。模式变化交给宿主预览和确认。取消会停止等待或读取。

#### 保存与缓存血缘

XLSX 与 JWORK 保存来源标签、查询步骤、加载区域、模式、摘要及引用版本。XLSX 用 Jalium Works 的工作簿扩展保存可编辑步骤。路径、地址、数据库语句、认证信息和隐私分组保留在运行时绑定。桌面当前工作簿会话可复用或更新绑定，重开后可重新配置。OData 通过同源的服务器续页链接读取后续数据，按原样传递续页查询参数。带身份验证的远端地址使用 HTTPS，环回地址可用于本地验收。 [OData 续页协议](https://docs.oasis-open.org/odata/odata/v4.01/odata-v4.01-part1-protocol.html)

支持 UTF-8、UTF-16 LE/BE、GB18030 和 Windows-1252。单次查询按 4 MiB、128 列和 20,000 个含表头的单元格控制输入或结果，OData 最多 64 页。数据库连接使用一条返回标量记录的 SELECT，可带 WITH。通过取消令牌中断预览，提供程序的响应时间取决于驱动。 [可运行的文件连接与刷新示例](../samples/Jalium.Works.Sdk.Headless/ExcelDataConnectionExample.cs)

### Excel 数据模型

`GetDataModel` 读取指定修订的不可变模型，`SetDataModel` 一次提交整个模型。`SetModelTable`、`SetModelRelationship`、`SetModelCalculatedColumn`、`SetModelMeasure` 和 `SetModelHierarchy` 提供单项编辑，支持期望修订与撤销。`WorkbookModelColumn.Create` 接受类型明确的数据序列。文本使用字典编码，空白使用位图，整数和定点货币保留精度。`WorkbookModels.ImportDelimited` 可直接读取分隔数据，`ExcelSdk.ReadModelRange` 把选区的当前值复制进模型。

有向关系支持一对多、多对一、一对一，以及相反或双向筛选。`WorkbookModels.Validate` 返回可定位到对象与行号的结果。相同模型表之间只允许一条活动路径，也可保留非活动关系。重复键或类型错误会阻止提交。缺失外键保留在源表，并在按查找列分组时归入空白成员。 [Excel 模型关系](https://support.microsoft.com/en-us/excel/relationships-between-tables-in-a-data-model)

```csharp
var orders = WorkbookModels.ImportDelimited("Orders", "Channel,Amount\nStore,80\nWeb,120");
var revenue = new WorkbookModelMeasure(Guid.NewGuid(), orders.Id, "Revenue", "SUM(Orders[Amount])");
var web = new WorkbookModelMeasure(Guid.NewGuid(), orders.Id, "Web revenue",
    "CALCULATE([Revenue], Orders[Channel] = \"Web\")");
await using var workbook = ExcelSdk.Create();
ExcelSdk.SetDataModel(workbook, new([orders], [], [revenue, web], []));
var result = ExcelSdk.QueryDataModel(workbook, new(orders.Id, [orders.Field("Channel")], [revenue.Id, web.Id]));
```

`WorkbookModelQuery` 指定粒度表、分组字段、度量和类型化筛选值。`ExpandHierarchy` 按定义顺序展开层级。模型使用独立 DAX 运行时，分组与总计各自求值。上例中 `Revenue` 随渠道分组，`Web revenue` 在每组都以 `Web` 替换当前渠道。计算列也可使用聚合与度量。直接聚合读取筛选上下文，`CALCULATE` 或度量引用将当前行转换为筛选，随后沿模型关系传播。计算列和度量共用依赖图，循环引用会在编辑提交时返回对应对象。 [DAX 行与筛选上下文](https://learn.microsoft.com/en-us/power-bi/transform-model/desktop-quickstart-learn-dax-basics) · [CALCULATE](https://learn.microsoft.com/en-us/dax/calculate-function-dax)

`CALCULATE` 与 `CALCULATETABLE` 在原上下文中求值各筛选参数。默认替换涉及的列，`KEEPFILTERS` 取交集。`ALL`、`REMOVEFILTERS` 与 `ALLEXCEPT` 可清除指定筛选。同一表的多列筛选保留值的组合。`FILTER`、`VALUES`、`DISTINCT` 和 `ALL` 的表结果可继续传给 `COUNTROWS`、`SUMX` 和 `AVERAGEX`。用 `USERELATIONSHIP` 启用备用关系键，用 `CROSSFILTER` 在当前计算中修改方向。 [FILTER](https://learn.microsoft.com/en-us/dax/filter-function-dax) · [KEEPFILTERS](https://learn.microsoft.com/en-us/dax/keepfilters-function-dax) · [USERELATIONSHIP](https://learn.microsoft.com/en-us/dax/userelationship-function-dax) · [CROSSFILTER](https://learn.microsoft.com/en-us/dax/crossfilter-function-dax)

用连续的日历日期作为 `DateTime` 列，设为键列或作为日期关系的唯一端。日期范围支持 `DATESBETWEEN`、`DATESINPERIOD`，日期平移支持 `DATEADD` 与 `SAMEPERIODLASTYEAR`。年、季、月累计可用 `TOTALYTD`、`TOTALQTD`、`TOTALMTD` 或相应的 `DATES*` 函数。`TOTALYTD` 和 `DATESYTD` 接受 `"6/30"` 之类的财年结束日期。`DATEADD` 和上一年同期需要连续的可见日期。 [日期与时间智能函数](https://learn.microsoft.com/en-us/dax/time-intelligence-functions-dax) · [DATEADD](https://learn.microsoft.com/en-us/dax/dateadd-function-dax)

当前实现覆盖经典日期列和上述 DAX 函数。变量、查询语句及日历标记扩展仍待覆盖。模型准备过程中，整行转换从存储行值建立筛选，计算列可由显式列引用或关系键加入求值依赖。

JWORK 将模型随文档序列化，XLSX 使用自定义 XML 部件保存相同的类型、关系与计算定义。Office 原生模型部件可随已支持的原包更新保留。 [Excel 原生模型部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/2e8ec4ac-000c-46e0-a1a7-8f7cb5b4e862)

### Excel 透视图

`ExcelSdk.CreatePivotChart` 根据现有透视表生成分类图表。调用 `SetPivotChart` 可插入同表或跨表图表，`CalculateChart` 返回当前分类与数值。图表和报表共享同一份字段布局、筛选及缓存。刷新报表或与它相连的切片器时，相关图表会在当前修订中更新。

```csharp
var chart = ExcelSdk.CreatePivotChart(session, reportSheetId, pivotId,
    WorksheetChartKind.Column, "订单收入", anchor: new(new(new(2, 1))));
ExcelSdk.SetPivotChart(session, dashboardSheetId, chart);

ExcelSdk.SelectPivotChartMembers(session, dashboardSheetId, chart.Id, channelField,
    [FormulaValue.String("Web"), FormulaValue.String("Store")]);

var report = ExcelSdk.GetPivotTables(session, reportSheetId).Single(pivot => pivot.Definition.Id == pivotId);
ExcelSdk.SetPivotChartLayout(session, dashboardSheetId, chart.Id, report.Definition with { RowFields = [productField] });
```

`GetPivotChartMembers` 返回类型化项目及其筛选状态。分类与系列字段可多选，报表页筛选可选择单个项目或全部，传入空数组可清除该字段的选择。图表从报表明细构建分类，保留多级标签与空白交叉点。分类汇总和总计留在报表中，折叠时以合并后的分类值绘制。 [Excel 透视图](https://support.microsoft.com/en-us/excel/overview-of-pivottables-and-pivotcharts)

系列样式随值字段和对应的列分组保留。重新显示被筛选掉的系列时，可恢复原有配色。`WorksheetPivotChartBinding.Buttons` 设置报表筛选、分类、系列和值字段按钮的显示状态。支持工作表源原生透视图、跨表放置和图表工作表的 XLSX 往返。JWORK 也保存暂时切换到其他字段布局时的样式。工作簿级隐藏透视表和数据模型透视图的编辑仍需支持。 [Excel 字段按钮](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/bd33a182-eb53-4b5b-bd88-ce01922cd301)

### Excel 数据透视表层级

`ExcelSdk.GetPivotBranches` 返回可操作的父级标签地址、所在轴、路径和展开状态。`SetPivotMemberDetails` 指定源字段索引和类型化成员，可展开或折叠其所有出现位置。`SetPivotFieldDetails` 操作该字段的全部成员。下级分组隐藏时，求和、计数和平均值按源记录聚合。下钻仍返回参与汇总的原始行。输出扩大时会检查现有单元格和结构。有冲突时保留原修订。刷新后，退出源数据的成员清除折叠状态，新成员默认展开。

XLSX 使用字段项的原生展开标志和行列项序列。匹配已保存缓存的原生 Excel 表格布局可读取并保留标题行与分组顺序。当前范围是普通工作表数据源、关闭分类汇总的表格布局和受支持的聚合。工作簿保存计划会提示原包中的额外内容是否需要使用编辑副本。 [Excel 字段项规范](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oe376/1fadc77a-fd9f-4a6a-b970-6c9ea7651903)

`ExcelSdk.PreviewGoalSeekAsync` 根据指定修订、公式格、目标值和可变输入地址求解。可用 `WorkbookGoalSeekOptions` 指定输入区间、误差容限和试算次数。预览不写入原工作簿。调用 `ExcelGoalSeekPreview.Cancel()` 关闭结果，或通过 `ExcelSdk.ApplyGoalSeek` 在相同会话和修订上提交有效解。[单变量求解示例](../samples/Jalium.Works.Sdk.Headless/WorksheetGoalSeekExample.cs)

支持 `SUMIF`、`SUMIFS`、`COUNTIF`、`COUNTIFS`、`AVERAGEIF` 和 `AVERAGEIFS` 的本地连续范围、比较运算及通配符。多条件版本检查范围形状。[SUMIF 参考](https://support.microsoft.com/en-us/excel/functions/sumif-function) · [SUMIFS 参考](https://support.microsoft.com/en-gb/excel/functions/sumifs-function)

无法计算的导入公式可返回 `CalculatedCell.ImportedStaleValue` 和 `FORMULA_STALE_CACHE`。`Value` 继续代表当前计算，表内引用也使用当前结果。新写出的 XLSX 将保留公式并要求打开方重新计算。

## Word 页面设置

`WordSdk.SetPageSetup` 一次提交指定节的纸张尺寸、页边距和装订线，以及可选的全文版式。各尺寸以磅为单位。省略 `afterParagraphId` 选择首节，其他节通过分节前的正文段落 ID 定位。为后续节传入 `page: null` 可沿用上节页面设置。

```csharp
var section = WordSdk.GetDocument(word).GetSectionLayouts()[0];
WordSdk.SetPageSetup(word, section.Page with { Left = 54, Right = 72, Gutter = 18 },
    binding: TextPageBinding.Mirrored);
var evenPage = WordSdk.GetDocument(word).GetSectionLayouts()[0].ResolvePage(2);
```

`TextPageBinding.Standard` 使用固定左右页边距。`Mirrored` 按逻辑页码交替左右页边距和装订侧。`Top` 把装订宽度加到正文上边距。横向装订时，`PageSetup.GutterOnRight` 把普通页或镜像奇数页的装订线放在右侧。`ResolvePage` 返回给定逻辑页码的实际页幅和页边距。 [Word 镜像页边距](https://support.microsoft.com/en-us/word/set-mirror-margins-for-facing-pages)

## Word 分节页眉页脚

`WordSdk.GetPageBand` 读取常规页、首页或偶数页的有效内容、链接状态及来源节号。用 `null` 选择第一节，其他节以分节前的正文段落 ID 定位。`SetPageBandLink` 可链接到前一节或解除链接。解除链接会复制当前有效的段落、字符格式和字段。各类别的页眉和页脚独立保存，链接变更可撤销。 [Word 链接到前一节](https://support.microsoft.com/en-us/word/link-to-previous) · [DOCX 页眉引用](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oe376/dfac882a-8afa-4381-92d0-e4f2bc164146)

```csharp
var document = WordSdk.GetDocument(session);
var anchor = document.SectionBreaks[0].AfterParagraphId;
var inherited = WordSdk.GetPageBand(session, anchor, header: true, TextPageVariant.First);
WordSdk.SetPageBandLink(session, anchor, header: true, TextPageVariant.First, linked: false);
```

`SetPageHeaderFooter` 修改第一节的页眉页脚，后续节可用 `SetTextSectionBreak` 指定局部内容。`RunningPageText` 使用 `{PAGE}` 表示页码，`{NUMPAGES}` 表示总页数。双花括号表示字面花括号。DOCX 保留原生字段与跨节引用。预览、打印、PDF 和 PNG 用同一规则处理奇偶页分节及启用「奇偶页不同」时的页码重启。实际插入的补位页计入总页数。 [Word 分节类型](https://support.microsoft.com/en-us/word/use-section-breaks-to-change-the-layout-or-formatting-in-one-section-of-your-document)

`RunningPageText.FromParagraphs` 可定义多个 `RunningTextParagraph`，包含段落样式、缩进、间距、制表位和带格式的文字及字段。`SetPageBand` 以一次可撤销的编辑写入指定节和页面类别，可传入期望修订。桌面富文本编辑器支持选区格式化，并在光标处插入字段。高页带会占用相应的正文空间，固定页重新分页后使用实际总页数。RTF 和 ODT 使用原生段落、样式、直接格式、制表位与页码域保存各节的常规、首页和偶数页页眉页脚。Works 可重开这两种格式的页带继承关系。使用 `PreviewSave` 检查同页切换版式及高级字符格式的转换差异。 [可运行 SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordPageBandExample.cs) · [Word 制表位](https://learn.microsoft.com/en-us/office/vba/api/word.tabstops)

`WordEditor` 的 `PART_PageHeaderText` 和 `PART_PageFooterText` 是可替换模板里的富文本部件。分页视图按纸张尺寸显示制表位、页带高度和动态字段的实际位置。

## 演示文稿分节

从左侧幻灯片导航打开「分节」。可在当前页前分节、追加空节、重命名和移动整节。点击节标题可选中节，再用「将当前页移入本节」调整归属。折叠节只影响当前导航视图，PPTX 和 JWORK 保存实际的分节与页序。

`PowerPointSdk.GetDocument(session, revision).Sections` 返回顺序、名称、节标识和所属幻灯片标识。`AddSection` 指定新节的标识和起始页，省略起始页会在末尾建立空节。`MoveSection` 和 `MoveSlide` 使用从零开始的目标位置。`MoveSlideToSection` 把整页移到目标节末尾。`RemoveSection` 保留其中的幻灯片，将其归入相邻节。所有编辑支持撤销和预期修订。

重开已有 PPTX 后，受支持的重排与分节编辑可通过 `PPT-PACKAGE-PRESERVED` 原位保存。幻灯片、对象、动画及自定义放映继续使用原有标识，按页码跳转的链接会跟随目标页。原放映或发布范围在新顺序中仍连续时会更新起止页。无法保留的范围、受影响的节缩放和分节扩展通过 `PPT-PACKAGE-SLIDE-ORDER` 指向相关部件，提示另存兼容副本。 [PowerPoint 的原生放映范围](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.presentation.sliderange?view=openxml-3.0.1)

删除源 PPTX 中的幻灯片时，原包保存会清除其页面和独占的备注、批注及已识别资源，更新分节、自定义放映和可识别的跳转链接。其余页面继续使用原来的部件与标识。若仍有无法安全移除的扩展引用，预览会指出引用所在的部件。删除后失去引用而保留在包中的资源会列在 `PPT-PACKAGE-RETAINED-PART` 提示中。

`PowerPointSdk.InsertSlide` 按从零开始的位置插入页面。`CreateFromLayout` 可由现有版式创建带可编辑占位符的页面。对可原包保存的 PPTX，插入或复制的页面沿用原版式，创建独立的页面、图表及内嵌工作簿、备注和批注部件。`PPT-PACKAGE-NATIVE-SLIDE-COPY` 表示副本保留了源页的原生绘图与扩展、部件关系和附随资源。保存预检会定位未解析的部件、不能独立复制的批注和语义不明的跨页关系。 [PowerPoint 页面创建标识](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-pptx/82a107dd-beeb-4646-8bd2-48f433e1d62e) [绘图元素创建标识](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/7b70d634-1469-4275-bc1f-f77375d39641)

```csharp
var deck = PowerPointSdk.GetDocument(session);
var sectionId = Guid.NewGuid();
PowerPointSdk.AddSection(session, sectionId, "结论", beforeSlideId: deck.Slides[^1].Id);
PowerPointSdk.MoveSection(session, sectionId, destination: 0);
```

`SetPresentationSections` 接受覆盖全部幻灯片的有序分节，也可以用空列表取消分节。通过 `PowerPointSdk.DuplicateSlide` 或命令 `DuplicatePresentationSlide` 复制幻灯片时，副本有独立的对象、动画、批注和回复标识。原页的隐藏状态及备注随页复制。 [PPTX 原生分节结构](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-pptx/5bd8a237-8753-4d05-b757-c5e84e5d1ba6)

## 演示文稿批注

`PowerPointSdk.AddComment`、`ReplyToComment`、`SetCommentResolved` 和 `DeleteComment` 可更新源 PPTX 的经典和现代批注。经典批注沿用已有作者编号，按作者为新增消息分配批注索引，并以 PowerPoint 2013 线程扩展记录回复指向。经典批注的对象锚点和解决状态由 Jalium 扩展保留。 [经典批注与作者索引](https://learn.microsoft.com/en-us/office/open-xml/presentation/working-with-comments) [经典批注线程](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-pptx/0bb9f3a2-637d-4068-913f-e5db40743a30)

现代批注使用 PowerPoint 原生作者表、回复列表、对象锚点和解决状态。`ReplyToComment` 指向另一条回复时，Jalium 在文档标识部件内保留这层关系，PowerPoint 的原生列表仍可展示全部回复。已有作者的身份记录随源包保留，新写入的评论使用本地作者身份。预检通过 `PPT-PACKAGE-COMMENTS-UPDATED` 指出更新页。删除涉及批注反应或未知扩展的讨论，或编辑会影响原有批注文本范围的文字时，`PPT-PACKAGE-COMMENTS` 会指出相应部件。 [现代批注结构](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-pptx/161bc2c9-98fc-46b7-852b-ba7ee77e2e54) [对象锚点](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/145d263b-da8a-4cad-b076-1e51a9d149bf)

用 `DuplicateSlide` 复制一张含批注的源幻灯片时，受支持的经典和现代线程各自沿用原格式。复制的现代批注保留作者身份、文字格式、相对位置和回复层级。副本的对象、线程和消息使用新的标识。删除、解决或重开副本中的讨论不会修改源页。对使用现代作者表的文稿，`InsertSlide` 新增页面上的首条批注会建立独立的现代批注部件。

```csharp
await using var session = await PowerPointSdk.OpenAsync(path);
var source = PowerPointSdk.GetDocument(session).Slides[0];
var copyId = Guid.NewGuid();
PowerPointSdk.DuplicateSlide(session, source.Id, copyId);
var discussion = PowerPointSdk.GetCommentThreads(session, copyId).FirstOrDefault();
if (discussion is not null)
{
    PowerPointSdk.ReplyToComment(session, discussion.Id, "林晓", "请按本页数据复核。",
        replyTo: discussion.Messages[^1].Id);
    PowerPointSdk.SetCommentResolved(session, discussion.Id, false);
}
var preview = session.PreflightSave(path);
if (preview.State == SavePreflightState.PreservesSource)
    await session.SaveAsync(path);
else
    foreach (var notice in preview.Notices) Console.WriteLine($"{notice.Location}  {notice.Message}");
```

`AddTextComment` 给文本框、矩形或椭圆中的文字加批注。基于同一修订的 `SlideObject.Text` 计算起始位置与长度。位置从零开始，按 UTF-16 代码单元计数，段间换行占一个位置。选区必须覆盖完整字符，长度为 1 到 8192。以下示例定位首张幻灯片中第一个含有“源数据”的文本框。

```csharp
var snapshot = session.GetSnapshot();
var page = PowerPointSdk.GetDocument(session, snapshot.Revision).Slides[0];
var box = page.Objects.FirstOrDefault(shape => shape.Kind == SlideObjectKind.Text &&
    shape.Text.Contains("源数据", StringComparison.Ordinal));
if (box is not null)
{
    int start = box.Text.IndexOf("源数据", StringComparison.Ordinal);
    var id = PowerPointSdk.AddTextComment(session, page.Id, box.Id, start, "源数据".Length,
        "林晓", "请注明统计周期。", expectedRevision: snapshot.Revision);
    var found = PowerPointSdk.LocateComment(session, id);
    Console.WriteLine(found.TextRange?.Quote);
}
```

`thread.Anchor.TextRange` 保留审阅时的原文。只有同一对象的原位置仍与引文一致时，`LocateComment` 才返回可用的 `TextRange`。编辑、删除对象或对外分享后，批注中仍可能包含此前的文字。现代 PPTX 使用 [原生文字范围](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/066d1f9f-fb4c-411b-8283-29195ab2a8bd)。复制未改动的受支持对象时，保留范围及其可选上下文。经典 PPTX 由 Jalium 的批注扩展保存选区，JWORK 保留模型中的引用。桌面端可直接选择单段中的文字。跨段引用会定位到起始段。

原包更新适用于可保留源部件的 PPTX。文字范围无法对应或发生修改，或有外部关系、任务、反应及无法识别的批注扩展时，复制预检可能要求另存副本。请先检查 `PPT-PACKAGE-COMMENTS` 指出的部件。新建空白文稿导出 PPTX，以及重新生成兼容副本时，使用经典批注。 [无界面示例](../samples/Jalium.Works.Sdk.Headless/SlideCommentsExample.cs) · [原包验证](../tests/Jalium.Works.Tests/ModernSlideReviewTests.cs)

## 演示文稿页面尺寸

从工具栏打开「页面尺寸」。可选宽屏或标准 4:3，也可用厘米输入宽高、交换横竖方向。当前页的预览随参数更新，应用时整份演示文稿共用新尺寸。

`PowerPointSdk.GetPageSize(session, revision)` 返回点单位的宽高。`SetPageSize` 接收各为 72 至 4,032 点的宽高和缩放方式。`Fit` 等比缩放并居中显示原页面，`Fill` 居中铺满并裁切超出页面的显示区域，`CanvasOnly` 保留对象位置和大小。缩放会更新母版、版式、对象及参考线。尺寸与内容变换作为一次可撤销编辑保存到 PPTX 或 JWORK。也可通过 `SetPresentationPageSize` 提交命令。

```csharp
var snapshot = session.GetSnapshot();
var original = PowerPointSdk.GetPageSize(session, snapshot.Revision);
PowerPointSdk.SetPageSize(session, 720, 540, PresentationResizeMode.Fit,
    expectedRevision: snapshot.Revision);
```

## 演示文稿打印版式

`PowerPointSdk.PreparePrint` 返回绑定到指定修订的 `PresentationPrintJob`。纸张宽高、四侧边距和 `SlideCrop` 使用点单位，裁切坐标以源幻灯片左上角为原点。整页版式默认使用幻灯片尺寸。备注和讲义默认使用源演示文稿的备注纸张，新文稿使用 A4。缩放可等比适应版心、等比填满并裁切，或以原尺寸居中。起止编号使用源幻灯片编号，隐藏页默认跳过。

`SlideNumbers` 返回选中的源幻灯片编号。通过 `Pages` 可取得每个实体页的编号、所放置的源幻灯片及其裁切框。备注版式中 `NotesPart` 是同一源幻灯片的续页序号，首页为 1。讲义版式接受每页 1、2、3、4、6 或 9 张，提供横向和纵向排列。一页 3 张时附加笔记线。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;

await using var session = await PowerPointSdk.OpenAsync("report.pptx");
const double ptPerMm = 72 / 25.4;
var deck = PowerPointSdk.GetDocument(session);
var job = PowerPointSdk.PreparePrint(session, new()
{
    Paper = new(194 * ptPerMm, 241 * ptPerMm),
    Margins = new(12 * ptPerMm, 14 * ptPerMm, 16 * ptPerMm, 18 * ptPerMm),
    SlideCrop = new LogicalBounds(4, 4, deck.Width - 8, deck.Height - 8),
    Scale = PresentationPrintScale.Fit,
    Color = PresentationPrintColor.Grayscale,
    Layout = PresentationPrintLayout.Handouts,
    SlidesPerHandout = 6,
    HandoutOrder = PresentationHandoutOrder.Columns
});
await job.ExportPdfAsync("运营复盘", "report-print.pdf");
await job.ExportPagePngAsync("report-page-1.png", new(PageNumber: 1, Dpi: 300));
```

出图页码从 1 开始，`PngPageOptions.Clip` 使用输出纸张坐标。二值黑白以亮度阈值转换绘制颜色，PNG 同时将抗锯齿边缘量化为黑色或白色。透明背景可用于位图合成。SDK 可以传入 `FixedPageSettings.FontAssets` 为任务固定字体资源，PDF 和 PNG 使用该任务的字体设置。桌面宿主可以使用带默认模板的 `PresentationPrintSetup`，不需要创建打印设备也能生成 PDF 或 PNG。

### 讲义母版和备注页

`PowerPointSdk.GetHandoutMaster` 读取讲义母版。`SetHandoutMaster` 作为一次可撤销的演示文稿编辑更新母版。支持打印字段、底色、基础装饰图形和图片，文档保存为 PPTX 系列格式、ODP 或 JWORK 时保留。可使用 `PresentationPrintMaster` 的 `Header`、`Footer`、`Date` 和 `PageNumber` 设置字段。日期可以固定为文字，也可以随打印任务捕获的时间和区域格式化。复杂母版效果在源包兼容报告中列出。 [PowerPoint 讲义母版部件](https://learn.microsoft.com/en-us/office/open-xml/presentation/working-with-handout-master-slides)

ODP 的 `NotesPaper` 和 `HandoutPaper` 分别描述备注页与讲义纸张，单位为磅。`HandoutPaper` 省略时沿用备注页纸张。`HandoutFrames` 保留源讲义母版中 1、2、3、4、6 或 9 个缩略图框。当 `SlidesPerHandout` 与母版框数量一致且启用 `UseMaster`，打印任务使用这些位置并按 `HandoutOrder` 填入幻灯片。桌面打印设置从 ODP 母版读取初始数量和顺序。另存 PPTX 时，讲义字段和装饰等比放入共用纸张，缩略图使用 PowerPoint 的内置网格。保存预览会显示相应差异。 [ODF 1.3 文档结构](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html)

备注版式使用同一修订的讲者备注，并按纸面空间续页。`UseMaster` 控制在当前任务使用文档母版，`ShowSlideNumbers` 控制源编号，`ShowPageNumbers` 可覆盖母版的实体页码设置。桌面用户可在「打印预览」中的「讲义母版」修改文档级设置。

## 演示文稿母版与主题

`PowerPointSdk.GetDesign()` 读取指定修订上的 `PresentationDesign`，其中的主题、母版和版式各有稳定标识。`Slide.Design.LayoutId` 指向当前版式。`SlideObject.Design` 记录占位符标识、继承字段和颜色或字体绑定，`Slide.Objects` 提供解析后的页面对象。母版和版式解析后的可绘制成员位于 `Slide.InheritedArtwork`，在可编辑对象下方绘制。

`PowerPointSdk.SetDesign()` 将主题和母版更新作为一个可撤销修订提交。`SetSlideLayout()` 保留相符占位符的本地覆盖，补齐新布局中的文本占位符。未匹配的内容保留在页面上。空白演示可用 `CreateDesign()` 建立主题、母版和起始版式，再通过 `SetDesign()` 指定初始版式。

```csharp
await using var session = await PowerPointSdk.OpenAsync("report.pptx");
var revision = session.GetSnapshot().Revision;
if (PowerPointSdk.GetDesign(session, revision) is { } design)
{
    var theme = design.Themes[0];
    var updated = theme with { Colors = theme.Colors.SetItem("accent1", "#305A9F") };
    PowerPointSdk.SetDesign(session, design with { Themes = design.Themes.Replace(theme, updated) },
        expectedRevision: revision);
}
```

PPTX 保留原生母版、版式、主题映射和占位符引用。JWORK 保留同一语义模型。桌面、放映和固定页面解析相同的主题颜色、西文和受支持的东亚字体、背景及基础母版图形。直接指定的颜色与本地几何继续使用本地值。高级主题效果、复杂占位符属性及高级图片效果仍有保真限制。 [PowerPoint 母版的文件结构](https://learn.microsoft.com/en-us/office/open-xml/presentation/working-with-slide-masters)

### 版式库

在桌面「母版与主题 → 版式库」中可以预览版式及背景图形，选择母版或版式进行新建、复制、重命名和移除。新建版式提供空白、标题和内容、双栏内容三种起点。复制母版会为主题、版式及背景图形创建独立的标识，图片资源可供副本和原件共用。选择库中的设计后，可继续使用同一窗格里的背景图形、占位符和主题编辑工具。

`AddSlideMaster` 和 `AddSlideLayout` 支持通过 `copyFrom` 复制已有设计，并返回新母版和版式的标识。移除正在使用的母版或版式时，传入保留的 `replacementLayoutId`。移除与迁移在同一修订提交，可以一起撤销。相符占位符保留本地格式与几何覆盖，其他已有内容继续作为页面对象保留。PPTX 和 JWORK 保存新的版式关系。 [版式库 SDK 示例](../samples/Jalium.Works.Sdk.Headless/SlideDesignLibraryExample.cs)

### 主题配色方案

`SlideThemeDesign.Colors` 与 `CurrentColorSchemeName` 描述当前配色。`ColorSchemes` 提供备用方案，每个方案包含十二个主题色和可选的角色映射。用 `SetThemeColorSchemes` 写入目录，用 `ApplyThemeColorScheme` 按从零开始的索引应用方案。勾选桌面中的「应用母版角色映射」或传入 `applyColorMap: true` 时，使用此主题的母版采用方案附带的映射。具有本地映射的版式和幻灯片仍按自己的声明解析颜色。 [DrawingML 备用配色](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.extracolorscheme?view=openxml-3.0.1)

```csharp
var theme = PowerPointSdk.GetDesign(session)!.Themes[0];
var harbor = new SlideThemeColorScheme("Harbor", theme.Colors.SetItem("accent1", "#1E6D8C"));
PowerPointSdk.SetThemeColorSchemes(session, theme.Id, theme.ColorSchemes.Add(harbor));
PowerPointSdk.ApplyThemeColorScheme(session, theme.Id, theme.ColorSchemes.Length);
```

PPTX 保存当前颜色及原生备用方案，JWORK 保留目录与映射。ODP 保存应用后的颜色。画布、放映、固定页面预览和导出共用解析结果。 [主题配色回归](../tests/Jalium.Works.Tests/PresentationColorSchemeTests.cs)

### 占位符排版

`SlidePlaceholderFormatting.TextBody` 保存母版或版式上声明的文本框属性。通过 `PowerPointSdk.GetDesign` 读取目录，再用 `SetDesign` 提交修改。`SlideObject.Design.TextBody` 记录单页声明，声明中为 `null` 的字段继承上层。空的声明启用全部字段的继承。旧 JWORK 占位符可保留已保存的排版值，编辑器中的「恢复排版继承」会为所选对象启用继承。

`SlidePlaceholderFormatting.Paragraphs` 和 `SlideObjectDesign.Paragraphs` 保存默认样式及九级段落样式。使用 `SlideParagraphFormatting.DefaultLevel` 声明默认样式，级别键使用 0–8。`SlideRichParagraph.Placeholder` 记录段落的原生级别和显式覆盖。`SlideParagraphBullet(SlideBulletKind.None)` 取消继承的项目符号。文本框和段落的显示值用于绘制、查找和固定页面导出。PPTX 和 JWORK 保存源声明供后续修改。 [DrawingML 段落级别](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.level1paragraphproperties?view=openxml-3.0.1)

`PresentationDesign.DefaultParagraphs` 存储演示文稿的默认级别。可在母版、版式、占位符的 `SlideParagraphFormatting.Characters` 声明 `SlideCharacterFormatting`，设置字号、西文和东亚字体、直接色或主题色，以及粗体、斜体和下划线。每个字段可单独继承，`false` 显式关闭字形设置。`SlideTextRun.LocalFormatting` 保存文字片段的源声明，`Style` 提供应用主题及继承后的显示值。`SlideRichParagraph.InheritCharacters` 可重置选区的局部字符格式。段末格式通过 `SlidePlaceholderParagraph.EndCharacters` 往返。 [DrawingML 字符属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.runproperties?view=openxml-3.0.1)

### 母版和版式图片

`SlideMasterDesign.Artwork` 与 `SlideLayoutDesign.Artwork` 保存各层的装饰顺序，可包含引用 `RasterAsset` 的 PNG、JPEG 及引用 `SlideVisualAsset` 的 SVG。`SetMasterArtwork` 或 `SetLayoutArtwork` 将装饰与新资源放进同一次可撤销编辑，可用 `expectedRevision` 防止覆盖并行修改。恢复或保存时，共用资源仍供所有引用者使用，页面中独立放置的副本保留自己的原始资料。

```csharp
var snapshot = session.GetSnapshot();
var catalog = PowerPointSdk.GetDesign(session, snapshot.Revision)!;
var master = catalog.Masters[0];
var asset = await RasterAsset.OpenAsync("logo.png");
var logo = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(762, 34, 128, 64),
    AssetId: asset.Id, AlternateText: "工作室标志") { IsDecorative = true };
PowerPointSdk.SetMasterArtwork(session, master.Id, master.Artwork.Add(logo),
    addAssets: [asset], expectedRevision: snapshot.Revision);
```

PPTX 在母版或版式对应的部件中保存原生图片和嵌入关系。放映、PDF 和 PNG 按母版、版式与幻灯片自身对象的顺序绘制。版式可隐藏母版的装饰，幻灯片的「隐藏本页背景图形」同时隐藏两层继承装饰。图片占位符继承版式的几何，移动页面上的图片可保留为局部位置。 [PresentationML 母版与版式](https://learn.microsoft.com/en-us/office/open-xml/presentation/working-with-slide-masters)

#### 组合图形

两个装饰列表都接受带有 `SlideObjectGroup` 的 `SlideObjectKind.Group`。对象的 `Bounds` 指定组合在上一层的位置与尺寸，`ChildBounds` 定义成员坐标系。成员可以继续嵌套。修改组合的 `Bounds`、`Rotation` 或翻转属性后，可继续用同一个装饰编辑接口提交。`GetDesign` 提供带标识的原始组合树，`Slide.InheritedArtwork` 返回按层叠顺序放置的成员。

PPTX 使用原生组合、成员坐标及图片关系。JWORK 保存带有主题绑定的组合。ODP 保存嵌套的背景图形及其解析后的位置和颜色，转换时按对应的背景样式生成母版。基础文本、矩形、椭圆、线条与受支持的嵌入图片可用作组合成员。

## 文档对象与扩展

从 `WorksSession.GetObjects(apiVersion: 1)` 取得当前修订的只读视图。宿主可以指定保留窗口内的 `revision` 来查看旧内容。对象包含标识、所属容器、位置、角色和文本。每个视图独立签发对象，即使版本相同，也不能混用两个视图的对象。

下面的例子把编号、单价和计算式放进同一行。以等号开头的编号仍然是文本，只有 `SetFormula` 会创建公式。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

await using var session = WorksSdk.Create(DocumentKind.Workbook);
var view = session.GetObjects(apiVersion: 1);
var sheet = view.Read(WorksObjectKind.Worksheet).Items[0];
var cells = view.ReadCells(sheet.Key.Id, new(new(0, 0), new(0, 2)));
var batch = session.PrepareObjects(view, [
    WorksObjectEdit.SetText(cells[0], "=A-17"),
    WorksObjectEdit.SetNumber(cells[1], 21),
    WorksObjectEdit.SetFormula(cells[2], "=B1*2")
], Guid.NewGuid(), "billing");

// 此时文档尚未变化。宿主可先向用户展示 batch.Changes。
var result = session.ApplyObjects(batch);
Console.WriteLine(result.Revision);
session.Undo();
```

| 文档 | 可读取的内容 | 可提交的修改 |
| --- | --- | --- |
| Word | 正文段落、表格和单元格中的段落 | 整段文本或同一段落中互不重叠的片段，遵守修订跟踪和编辑保护 |
| Excel | 工作表、已存储的单元格和指定区域中的空格子 | 工作表名称、文本、有限数字、逻辑值、公式、清空内容 |
| PowerPoint | 幻灯片、备注、组合内的对象和表格单元格 | 幻灯片可见性、备注、文本框、矩形、椭圆和表格中的文字 |

`Read` 可以按类型、容器和文字筛选，每页最多 256 项。用返回的 `NextOffset` 继续查询，批量扫描可直接用 `EnumerateObjects`。`ReadCells` 的行列从零开始，每次最多 4,096 格，按行返回。单元格给出存储的输入值。活动筛选可能需要计算行的可见性，不会写回计算结果或刷新外部链接。受工作表保护的隐藏公式始终遮蔽。Word 的 `ReplaceRange` 以原始段落的 UTF-16 偏移和长度定位，不能截断代理对。

每批上限为 1,024 项和 1,048,576 个 UTF-16 代码单元。`PrepareObjects` 用编辑器的命令校验整批修改，`ApplyObjects` 在原会话提交，沿用 `SubscribeChanges` 和撤销历史。在幂等窗口内重试时重用同一份批次。遇到修订冲突应重新读取和确认。预览与取消都不会产生修订。

### 注册扩展与核对修改

下面是宿主注册内置「全角英数转半角」并在确认后提交的完整示例。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

await using var session = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
    [TextParagraph.Create("订单 Ａ１２，批次 ｂ０３")], new PageSetup()));
using var registration = WorksTextWidthExtension.Register(session);
var preview = await registration.PreviewAsync(Guid.NewGuid(), "reviewer");
Console.WriteLine(preview.Summary);
if (preview.Batch is { } batch)
{
    foreach (var edit in batch.Changes)
        Console.WriteLine($"{edit.Target.Label}  {edit.Start}  →  {edit.Value}");
    Console.WriteLine("输入 y 应用本批修改");
    if (Console.ReadLine() == "y") session.ApplyObjects(batch);
}
```

图形宿主可以将 `preview` 交给 `Jalium.Works.Sdk.UI.WorksExtensionReviewPane.Preview`。控件通过 `ApplyRequested` 和 `DismissRequested` 通知宿主，模板可替换。文档变化时调用 `InvalidatePreview` 禁用提交并提示用户重新检查，关闭预览时释放注册。桌面端用 `Ctrl+Shift+P` 搜索「全角英数转半角」即可试用。命令扫描整个文档，跳过公式、含隐藏文字的 Word 段落和隐藏的工作表、行列、幻灯片及对象。

自定义实现用 `RegisterExtension(manifest, handler, granted, limits)` 静态注册。清单声明扩展标识、版本、对象 API 版本、文档类型、来源格式、是否接受新文档、允许访问的对象类型和权限。宿主独立决定授权。缺少读取权限、版本不兼容、文档不匹配或请求超出授权时，注册会被拒绝。读取公式、写入公式、写入单元格值、修改工作表名和访问隐藏内容分别授权。另存为其他格式后，应用原批次时会重新检查来源格式。

未授予 `IncludeHidden` 时，包含隐藏文字的 Word 段落会整段跳过，确保返回文本的偏移与原文一致。Excel 枚举会跳过隐藏、折叠和筛选掉的行列，按坐标请求包含隐藏内容的矩形范围会拒绝整个请求。演示文稿按页、组合与子对象的可见性逐级过滤。

回调只接收筛选后的视图和取消令牌，返回含说明及修改列表的 `WorksExtensionProposal`。回调结束后视图失效，已取得的文本仍是普通字符串。默认限时 10 秒、256 项和 65,536 个 UTF-16 代码单元。一次注册同时只运行一个回调。异常、超时和撤销授权都会阻止未批准的结果写入。扩展修改的事件来源为 `Extension/<扩展标识>`。

只应在进程内注册宿主信任的代码。该接口不提供文件、网络或进程隔离，也不动态加载任意程序集。忽略取消的代码可以继续占用资源，宿主会丢弃其迟到结果。宏和脚本不在此接口范围内。

### 共享对象修改

有编辑权限的共享连接可用 `OpenEditingSessionAsync` 打开保留对象标识的快照。为每个参与方创建各自的 `WorksSharedDraft`，调用 `draft.SynchronizeAsync(connection, session, token)` 提交本地修改或接收对端修订。收到的修订会进入订阅流。撤销后再次同步可以向其他参与方提交恢复的内容。共享链接的权限和服务端并发检查仍然有效。

参见 [无窗口对象与双会话同步示例](../samples/Jalium.Works.Sdk.Headless/DocumentObjectsExample.cs)，其中包含 XLSX 保存重开、组合撤销、共享修改和撤销同步。

## 会话和数据交付

- `OpenAsync` 通过容器内容识别 OOXML 和 PDF。流参数的文件名提示用于识别 TXT、CSV 和 TSV。流从当前位置读取，所有权留给宿主。
- `GetSnapshot` 返回不可变领域数据。快照窗口保留最近 64 次变更，调用方可继续使用已经取得的快照。
- `ApplyCommands` 使用基线修订、操作者和幂等键原子提交命令。重试使用同一键和逻辑请求，改变请求参数时分配新键。
- `SubscribeChanges` 由修订游标继续读取变更。遇到 `CHANGE_WINDOW_MISSED` 时重新读取快照，然后从当前修订订阅。
- `LayoutAsync` 生成固定页面 PDF、页面外框、文本词块和可识别的演示对象。通过 `WorksLayout.RenderViewport` 获取裁剪绘制指令和可见节点，`HitTest` 查询几何命中，`GetAccessibilityTree` 返回视口语义。文本几何以固定页面词块为粒度，精细排版、键入选区和完整表格模式使用编辑器自身契约。
- `SaveAsync` 提交到本地文件并返回修订、SHA-256 和兼容报告。`SaveCopyAsync` 从输出流当前位置写入副本，`SourceCommitted` 为 `false`，宿主完成后续提交。
- `ExportAsync` 绑定请求的修订；需要内容降级时抛出带报告的 `EXPORT_LOSS_BLOCKED`。确认兼容差异后宿主可传入 `allowLoss: true`。
- `WorksSdkException.Diagnostic` 包含代码、位置、级别、可重试性、追踪标识和补救建议。长任务支持 `CancellationToken`。关闭会话时取消活跃任务，等待操作退出，并停止变更订阅。

## 兼容性复核

`WorksSession.GetCompatibilityReport(revision)` 将源文件的导入告知解析到指定修订。各项保留诊断代码、影响级别、原始部件位置和描述。可定位的条目还给出 `CompatibilityTarget`，使用幻灯片、段落或工作表 ID，并在适用时带有对象 ID 和时间线分组。调用方可在同一文档的编辑器中将目标交给 `LocateCompatibilityTarget`，它会在当前编辑位置重新解析。已删除对象和隐藏绘图可根据 `CanLocate` 显示禁用状态。保存预检通过 `Notices` 返回与此次写入相关的差异，涉及模型或图片转换时也包含目标。

`PowerPointSdk.PreviewPosterConversion` 检查可编辑幻灯片上的三维模型或有限显示的 SVG 是否有可用的栅格预览。显示返回的 `Poster` 并经用户确认后，再将这份计划交给 `PowerPointSdk.ConvertToPoster`。计划绑定文档会话与修订，内容改变后需重新预览。转换保留对象 ID、几何和动画引用，通过一次编辑提交，可撤销。已打开的 Office 演示源文件应保留，转成图片后的结果需要新路径。保存兼容副本时按预检结果确认差异。 [无窗口兼容性示例](../samples/Jalium.Works.Sdk.Headless/CompatibilityReviewExample.cs)

## 保存预检

`WorksSession.PreflightSave` 可按文件路径或输出流格式检查当前文档。结果包含文档 ID、修订号、目标格式、保存状态和带位置的兼容性告知。路径预检还返回规范化的目标路径，并标明是否写回原件。

| 状态 | 保存行为 |
| --- | --- |
| `Ready` | 可用目标格式保存 |
| `PreservesSource` | 沿用原包。若 `IsExactCopy` 为真，可复用原始字节 |
| `RequiresConfirmation` | 确认报告列出的损失后保存 |
| `RequiresNewDestination` | 更换路径或格式后重新预检 |
| `ReadOnly` | 原件处于只读模式，可另选目标预检副本 |
| `Unsupported` | 当前文档、目标格式或加密方式的组合不可用 |

宿主可用 `Code`、`Message` 和 `Notices` 展示原因。将用户确认的结果传给 `SaveOptions.Preflight`，结果用于生成它的文档会话。保存开始时会核对会话、文档修订、源文件摘要、目标、加密方式和兼容性决策。变化时返回 `REVISION_CONFLICT`，并保留目标和已有恢复记录。文件权限、覆盖确认及原件校验仍在写入时复核。

```csharp
var plan = session.PreflightSave(destination);
// 选择可保存的目标，并让用户确认 RequiresConfirmation 状态中的差异。
await session.SaveAsync(destination, new SaveOptions(AllowLoss: userAcceptedLoss)
{
    Preflight = plan
}, cancellationToken);
```

流副本将格式预检结果传给 `SaveCopyWithPreflightAsync`。新设或更改打开密码时，在预检传入 `protectWithPassword: true`，随后使用 `SaveProtectedAsync` 或 `SaveProtectedCopyWithPreflightAsync` 传入实际密码。预检结果仅记录是否请求设置密码。固定页面 PDF 和 PNG 的渲染能力由各自的输出接口报告。

## 可恢复保存

`WorksSession.SaveAsync` 在目标目录写入暂存文件，重新读取并验证长度及 SHA-256，随后通过单次文件替换提交。`SaveOptions.RecoveryPath` 可指定宿主管理的恢复文件。该位置与源文件及目标文件独立，所在目录由宿主创建。恢复记录包含与保存回执同一修订的工作内容和目标摘要。

```csharp
await session.SaveAsync(destination, new SaveOptions { RecoveryPath = recoveryPath });
```

进程中断后，调用 `WorksSdk.RecoverSaveAsync` 打开恢复记录。目标内容匹配时，`DestinationCommitted` 为 `true`，会话从已保存的文件打开。其他情况返回可继续编辑的独立会话，由宿主选择新的保存位置。原有的 `RecoverAsync` 始终以工作副本打开恢复记录。

```csharp
var recovered = await WorksSdk.RecoverSaveAsync(recoveryPath);
await using var workingSession = recovered.Session;
```

SDK 在要求写入的恢复文件不可用时返回 `SAVE_RECOVERY_UNAVAILABLE`，已有目标文件保持原样。带打开密码的文件保存使用加密暂存和原子替换，恢复记录限于未加密文件。已验证 Windows 和 Linux x64 Native AOT 子进程在部分暂存写入、校验后、首次保存失败及提交后终止的恢复行为。[进程中断验收](../eng/acceptance/RecoverableSave/Program.cs)

## PDF 文字搜索

`PdfSdk.SearchTextAsync` 返回命中数量、逐处位置及无文字层页码。每个命中的矩形按旋转和裁剪后页面从左上角归一化，跨行的匹配由多块矩形表示。重复词密集时报告完整命中数并限制逐处定位数量。授权阅读加密文档时可使用 `PdfReadAccess.SearchTextAsync`。[搜索示例](../samples/Jalium.Works.Sdk.Headless/PdfSearchExample.cs)

符合条件的 AES-128 或 AES-256 单修订 PDF 可用 `PdfSdk.AuthorizeAsync` 通过托管代码验证用户或所有者口令。AES-256 托管读取和副本写入支持符合 SASLprep 范围的 Unicode 口令。`PdfReadAccess` 在每次读取、搜索和恢复时检查文字提取权限。加密副本的所有者口令在规范化和 UTF-8 截断后须非空，且须区别于用户口令。超出托管范围的输入会使用兼容路径。

未加密 PDF 的托管路径支持符合条件的 WinAnsi 和水平 TrueType 复合字体。读取使用 PDF 指定的编码或 ToUnicode 还原字符，按字宽、文字间距和旋转后的基线放置字形。遇到复用页面内容的 Form XObject 时，会读取对应字体资源，并应用对象矩阵与矩形裁剪来计算搜索命中矩形。符合条件的带标签 PDF 可读取标记内容和关联实际字形的替代文字。

带 ToUnicode 的 `Identity-V` 和嵌入式 `WMode 1` 复合字体可用托管路径复制、查找及高亮。字形位置采用 `DW2`、`W2` 和 PDF 文字矩阵。整页为正向竖排文字时，复制和查找按从右至左的栏序、从上至下的字序读取。横竖混排或倾斜文字沿用内容流顺序。跨栏匹配分别标出各栏，坐标随裁剪和旋转投影。 [PDF 32000-1 §9.7.4、§9.7.6](https://opensource.adobe.com/dc-acrobat-sdk-docs/pdfstandards/PDF32000_2008.pdf)

### PDF 页面选区

桌面放大或缩小页面时，选区高亮跟随字形。按 `Ctrl+C` 复制当前选区，按 `Esc` 或点空白清除。「复制本页文本」仍可单独使用。扫描页提示无可选文字。批注和脱敏保留自己的拖动交互。

通过 `PdfSdk.ReadTextPageAsync` 读取会话指定修订的一页，页码从 1 开始。授权阅读加密 PDF 时可传入 `PdfReadAccess`，或直接使用该授权的 `ReadTextPageAsync`。两种入口都检查文本提取权限。读取返回该页可供命中的字形，以旋转、裁剪后页面左上为原点，横纵坐标均在 0–1 内。

`HitTest(x, y)` 返回命中字形的从零开始索引。拖选已经开始时，可用 `nearest: true` 将空白位置延伸至相邻字形。`Select(anchor, active)` 包含两端，完整保留组合文字。正向和反向拖动都按同一阅读顺序返回文字及高亮矩形。支持原生文字位置可解析的单页。扫描页、被裁掉的文字与无法定位的字形不会形成选区。 [Native AOT 竖排选区示例](../samples/Jalium.Works.Sdk.Headless/VerticalPdfSearchExample.cs)

## PDF 归档与合规验证

`PdfSdk.ExportArchiveAsync` 将一个 Word、Excel 或 PowerPoint 修订导出为 PDF/A-2b。生成的 PDF 通过本地 veraPDF 检查后才写入目标位置。验证未通过时，结果的 `Path` 为空，`Validation` 包含失败规则。原件带潜在内容损失的兼容告知时，可在核对后传入 `allowLoss: true`。

符合托管固定页面配置的 Word、Excel 和 PowerPoint 文档可使用自有写入器生成归档候选。归档保留支持的字体、透明度及可搜索文字，写入 PDF/A 标识和嵌入式 sRGB 配置。验证结果包含最终候选文件的 SHA-256。

`PdfSdk.ExportTaggedAsync` 从 Word 修订导出带标签的 PDF，调用方须提供正文语言，例如 `zh-CN`。支持标题、跨页段落、单级列表、有表头的表格和带替代文字的独立图片。链接标签按正文顺序组织可见文字，并关联各页的点击区域和可读名称。简单 `REF` 和 `PAGEREF` 域使用已显示的结果，保留其中可解析的内部跳转。输出保留可搜索文字，验证通过才写入。嵌套列表、其他域、脚注、公式和内容控件会提示当前限制。 [带标签 PDF 示例](../samples/Jalium.Works.Sdk.Headless/PdfTaggedExample.cs)

`PdfSdk.ValidateConformanceAsync` 验证现有 PDF 的 PDF/A-2b 或 PDF/UA-1 规则。`PdfValidationReport.SaveAsync` 写出包含版本、规则和文件 SHA-256 的 JSON。桌面宿主可加载 PDF SDK 的默认 `PdfConformanceCard` 和 `PdfTaggedExportSettings` 模板，或替换模板。[PDF/UA 检查规则](https://pdfa.org/resource/the-matterhorn-protocol/)

将 `PdfValidationOptions.VeraPdfJar` 指向已安装的 veraPDF CLI JAR，例如安装目录中 `bin/cli-1.30.4.jar`。`JavaExecutable` 可指定 Java 的绝对路径。CLI 从 `JALIUM_WORKS_VERAPDF_JAR` 读取 JAR，并从 `JALIUM_WORKS_JAVA`、`JAVA_HOME` 和 `PATH` 依次解析 Java。桌面也可在首次使用时选择本地 JAR。[veraPDF 安装说明](https://docs.verapdf.org/install/) · [归档 SDK 示例](../samples/Jalium.Works.Sdk.Headless/PdfArchiveExample.cs)

```text
Jalium.Works.Cli archive-pdf Letter.docx Letter.archive.pdf
Jalium.Works.Cli validate-pdf Letter.archive.pdf 2b --report Letter.validation.json
Jalium.Works.Cli export-tagged-pdf Letter.docx Letter.tagged.pdf --language en-US
```

验证通过时退出码为 `0`，验证完成且存在合规失败时为 `5`。工具故障与无法解析文件走现有错误出口。

## 从 PDF 恢复可编辑文字

`PdfSdk.RecoverTextAsync` 读取指定修订和页码范围，返回可编辑的 `TextDocument`、页级范围和兼容告知。一次最多处理 160 页。加密文件可在显式授权后调用 `PdfReadAccess.RecoverTextAsync`，并遵守文字提取权限。返回的 Word 文档可交给 `WordSdk.FromDocument` 保存为 DOCX。缺少文字层的页会报出页码，所选范围全部缺少文字时仅返回报告。源 PDF 中的图形、表格结构、批注和表单仍保存在原件内。[恢复示例](../samples/Jalium.Works.Sdk.Headless/PdfTextRecoveryExample.cs)

符合条件的嵌入式 CFF 字体可用托管路径复制、查找和恢复文字。水平 TrueType 和 CFF 复合字体支持嵌入式编码 CMap。读取器按编码 CMap 的 1 至 4 字节范围确定字符边界，按映射后的 CID 查询字宽和字形，并用 ToUnicode 读取文字。编码 CMap 可通过 `UseCMap` 引用嵌入式基础映射或 `Identity-H`，ToUnicode 可引用嵌入式基础映射。使用真实嵌入字体的拉丁文和中日韩样例已核对查找坐标，并通过 DOCX 保存和重开验证。 [PDF 32000-1 §9.7.6、§9.10.3](https://opensource.adobe.com/dc-acrobat-sdk-docs/pdfstandards/PDF32000_2008.pdf)

竖排 PDF 的文字可依照可判定的栏序恢复为可编辑段落，结果在 Word 中重新排版。符合条件的未加密单栏 PDF 可用托管解析器恢复多行正文、标题和混合字形样式。恢复会合并同一段落内的自动换行，并记录来源页到可编辑段落的映射。多栏、字形重叠和段落边界有歧义的文档使用兼容阅读器。

`WorksJobClient` 提交 PDF 到 DOCX 的转换时需要允许格式损失。成功作业的 `PdfTextRecovery` 返回结构恢复报告，包括无文字页、使用内容流顺序的页和被省略的图形对象数。[服务转换](Service.md)

## 页面 PNG

`WorksSession.RenderPagePngAsync` 从指定修订渲染文字、工作簿或演示的固定页面。页码从 1 开始，演示隐藏页跳过。裁剪从页面左上角按点坐标指定，选区须位于页面内。目标流从当前位置写入并由调用方持有。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;

await using var document = await WordSdk.OpenAsync("brief.docx");
var request = new PngPageOptions(1, 144, new LogicalBounds(48, 48, 320, 210), PngBackground.Transparent);
var plan = await document.PreflightPagePngAsync(request);
var png = await document.ExportPagePngWithPreflightAsync("detail.png", plan);
```

`PreflightPagePngAsync` 使用实际的分页与渲染后端准备页面，返回完整页幅、选区、像素尺寸、后端版本和有效选项。预检止于绘制准备阶段。按预检写入时，SDK 读取当时的文档修订，在写流前复核页面尺寸和渲染后端。历史修订已移出快照窗口会返回 `REVISION_NOT_AVAILABLE`，页面或后端条件不一致会返回 `REVISION_CONFLICT`。文件导出使用暂存文件和原子替换。需要写入宿主管理的流时使用 `RenderPagePngWithPreflightAsync`。Word、PowerPoint 的打印作业也提供 `PreflightPagePngAsync` 和 `ExportPagePngWithPreflightAsync`，沿用同一作业冻结的纸张和版式。

输出为 sRGB RGBA，写入 DPI 元数据并返回修订号、区域和像素尺寸。分辨率支持 36 到 600 DPI，背景可使用文档颜色、白色或透明。大图按页面固定像素坐标分块，单边上限为 32,768 像素，总量上限为 1.6 亿像素。工作簿默认采用本地当前时间。用 `CalculationTime` 固定时间及偏移可复现含日期、时间公式的输出。同一版本、字体和渲染环境下，重复请求应得到相同像素。流写入被取消或遇到 I/O 错误时，调用方应舍弃未完成的内容。

### 原始 PDF 页面 PNG

Windows 的 `net10.0-windows10.0.19041.0` PDF SDK 使用系统 PDF 渲染器。Linux PDF SDK 使用发行版的 Poppler GLib 和 Cairo，支持 `net10.0` 无界面宿主。缺少所需平台渲染器时，预检返回能力诊断。通用 `DocumentOutput` 和 CLI 继续提供文字、工作簿和演示页面 PNG。

```csharp
using Jalium.Works.Output;
using Jalium.Works.Pdf;

await using var pdf = await PdfSdk.OpenAsync("source.pdf");
var options = new PngPageOptions(PageNumber: 2, Dpi: 220,
    Clip: new(36, 48, 320, 240), Background: PngBackground.Transparent);
var approval = await PdfSdk.PreflightPagePngAsync(pdf, options);
var image = await PdfSdk.ExportPagePngWithPreflightAsync(pdf, "source-page-2.png", approval);
```

裁剪以旋转后的可见页左上角为原点，使用每英寸 72 点的 PDF 坐标。预检返回实际页幅、像素尺寸和后端，输出复核同一文档修订并分块编码。默认文档背景为白纸，透明模式保留源页面内容的透明度。也可用 `RenderPagePngWithPreflightAsync` 写入调用方的流。桌面的 PDF 打印预览使用同一预检流程。

加密 PDF 用 `PdfSdk.AuthorizeAsync` 取得所选修订的授权，并在预检、导出时都以 `authorization` 参数传入同一个存活对象。授权须允许提取。没有授权或权限时分别报告 `PDF_PASSWORD_REQUIRED`、`PDF_PERMISSION_DENIED`，复核发现修订或授权不一致时报告 `REVISION_CONFLICT`。导出文件使用原子替换，源 PDF 保留原始字节。

### 图像环境报告

`DocumentOutput.RenderPagePngWithEnvironmentAsync` 在正常渲染时采集字体清单和像素摘要，返回 `PngPageRenderReport`。为 `render-png` 添加 `--report-environment` 可将同一报告写入命令结果。CLI 的文件输出使用原子替换。覆盖已有目标须显式添加 `--overwrite`。

工作表使用与 PDF 相同的分页和绘制顺序，按图块输出 PNG，支持透明背景和像素对齐的裁剪。Windows 上，普通 Word 与工作表的小字号在与坐标轴对齐时可使用系统 DirectWrite 的灰度字形。

Linux 上，符合条件的 Word、Excel 和 PowerPoint 页面可在 9 至 24 个设备像素的受支持直立字形上使用托管 TrueType 字形提示。其他字号、旋转及适用的复合字形使用字体轮廓绘制。按设备像素对齐的裁剪与整页图共用像素网格。 [TrueType 字形轮廓](https://learn.microsoft.com/en-us/typography/opentype/spec/glyf)

```powershell
Jalium.Works.Cli render-png brief.docx detail.png --page 1 --dpi 144 --crop "48,48,320,210" --background transparent
```

## 组织管理与服务控制台

用拥有本组织管理员角色的 `WorksDocumentClient` 读取服务状态。下面的示例先提交新策略，待用户第二次确认后，再从原版本恢复。只对专用测试组织调用该示例。

```csharp
using Jalium.Works.Sdk;

static async Task ReviewLimitsAsync(WorksDocumentClient client, CancellationToken token)
{
    var board = await client.GetAdministrationAsync(token);
    Console.WriteLine($"组织 {board.TenantId}，当前版本 {board.Revision}");
    Console.WriteLine($"排队 {board.Queue.Waiting}，执行中 {board.Queue.Running}");
    if (board.EffectivePolicy.ActiveJobs < 2) return;

    var next = board.EffectivePolicy with { ActiveJobs = board.EffectivePolicy.ActiveJobs - 1 };
    var request = board.PrepareChange(next, Guid.NewGuid());
    Console.WriteLine($"输入 y 把活跃作业上限改为 {next.ActiveJobs}");
    if (Console.ReadLine() != "y") return;
    var saved = await client.ApplyPolicyAsync(request, token);
    Console.WriteLine($"已保存为版本 {saved.Revision}，审计追踪 {saved.TraceId}");

    var current = await client.GetAdministrationAsync(token);
    if (current.TenantId != board.TenantId || current.Revision != saved.Revision) return;
    Console.WriteLine($"输入 y 恢复版本 {board.Revision} 中的策略");
    if (Console.ReadLine() == "y")
        await client.ApplyPolicyAsync(current.PrepareRestore(board.Revision, Guid.NewGuid()), token);
}
```

`PrepareChange` 和 `PrepareRestore` 只在本地校验参数并绑定组织与当前版本。服务在写入前再次检查权限、版本和上限。通信中断时可以复用原请求并检查返回的版本。版本冲突后重新读取并请用户核对，避免覆盖其他管理员的更新。

图形宿主可以将 `RemoteAdministration` 赋给 `Jalium.Works.Sdk.UI.WorksServiceConsole.Snapshot`。模板的 `PART_ConsoleSurface` 提供运行概览、配额、成员与历史页面。用户点击刷新时，`Requested` 事件中的 `Change` 为空。确认提交时，宿主将 `Change` 传给 `ApplyPolicyAsync`，再拉取并设置新快照。失败时调用 `ReportFailure` 提示刷新。凭据、取消令牌及 HTTP 连接由宿主管理。

[管理员配置与配额](Service.md#组织管理与服务控制台) · [独立测试组织中的 SDK 调用](../samples/Jalium.Works.Sdk.Headless/AdministrationExample.cs)

## 设备登录与注销

`WorksDeviceSession` 管理单台设备的短期访问令牌和轮换刷新令牌。应用可以传入个人服务凭据，也可在浏览器中完成组织登录。调用方管理业务请求使用的 `HttpClient`，禁用自动重定向，设置与凭据一致的服务地址。多个产品和文件空间客户端可共用同一个 `session.Credentials`。

```csharp
using Jalium.Works.Sdk;

var endpoint = new Uri("https://works.example.com/");
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    { BaseAddress = endpoint };
await using var session = await WorksDeviceSession.SignInWithOrganizationAsync(
    endpoint, "设计工作站", (uri, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }, cancellationToken);

var documents = new WorksDocumentClient(http, session.Credentials);
var devices = await documents.GetDevicesAsync(cancellationToken);
foreach (var device in devices.Devices)
    Console.WriteLine($"{device.Name}  {device.ExpiresAt:u}  本机 {device.Id == devices.CurrentId}");
```

浏览器回调负责打开授权页，启动后即可返回。SDK 在 IPv4 环回地址监听随机端口，最长等待四分钟。使用个人令牌时，先按[远程转换](#远程转换)配置凭据库，再调用 `WorksDeviceSession.SignInAsync(credentials, deviceName, cancellationToken)`。个人令牌与设备令牌各有独立生命周期。设备会话不把新令牌写入凭据库。

SDK 在读取凭据时按需刷新。并发请求共用一次刷新。宿主可用 `RefreshAsync` 主动刷新。刷新响应丢失时，SDK 放弃本次登录，避免重复发送可能已消费的令牌。业务请求收到 `AUTH_REQUIRED` 或 `SESSION_EXPIRED` 时，提示重新登录。不要自动重发未确认的写入操作。

- `RevokeDeviceAsync(id)` 注销当前账户的指定设备。传入的 ID 来自设备列表，设备名称仅供识别。
- `RevokeOtherDevicesAsync()` 保留发出请求的设备。此操作需要设备会话。
- `SignOutAsync()` 主动注销本机并清除内存凭据。需要确认结果时应显式等待此方法。网络不可用时，在其他设备复查。释放会话也会尝试注销，最多等待五秒。

`Jalium.Works.Sdk.UI.WorksDevicePanel` 是可换肤的 Lookless 控件。给 `Snapshot` 提供 `RemoteDeviceDirectory`，在 `Requested` 事件中处理刷新、单台注销和批量注销。注销命令经过二次确认才发出事件。完成后重新读取并设置快照，失败时调用 `ReportFailure`。控件仅展示会话信息，网络连接和凭据由宿主管理。默认模板位于 `Foundation.jalxaml`，替换模板时保留 `PART_DeviceSurface`。

## 远程转换

将指向服务地址的 `HttpClient` 传给 `WorksJobClient`。调用 `SubmitAsync` 上传文件，`GetAsync` 查询状态，`CancelAsync` 请求取消，成功后调用 `DownloadAsync` 写入宿主提供的流。每次调用都可独立取消。宿主继续拥有 `HttpClient` 和输入输出流，并负责调度轮询。 [转换服务](Service.md)

传入 `new WorksJobOptions(WorksJobPriority.High, MaximumAttempts: 2)` 可指定优先级和尝试预算。旧提交重载使用普通优先级和最多 3 次尝试。自动重试期间作业仍为 `Queued`，`NextAttemptAt` 是下次就绪时间，`LastAttemptError` 是上一次失败原因。`Failed` 且 `DeadLettered` 表示自动重试已耗尽。用 `RetryAsync` 和新的幂等键从已保留的输入创建新作业，新作业的 `RetriedFromJobId` 指向原作业。

Windows 宿主通过 `WorksServiceCredentials.OpenWindows` 选择当前用户的凭据库。服务地址以斜杠结尾，应使用 HTTPS 或环回 HTTP。首次配置或轮换时，将宿主从安全输入取得的令牌传给 `SaveAsync`。`RemoveAsync` 删除指定服务和配置的凭据。客户端每次请求读取当前令牌，并只对请求设置 Bearer 认证头。

```csharp
var endpoint = new Uri("https://works.example.com/");
var credentials = WorksServiceCredentials.OpenWindows(endpoint, "office");
await credentials.SaveAsync(tokenFromSecureInput, cancellationToken);

using var http = new HttpClient { BaseAddress = endpoint };
var jobs = new WorksJobClient(http, credentials);
```

其他平台可将系统凭据库或托管密钥服务实现为 `IWorksServiceCredentialStore`，传给 `WorksServiceCredentials`。已有的单参数客户端构造函数继续接收由宿主管理认证的 `HttpClient`。

使用 `SubmitPngAsync` 提交单页 PNG。以下示例以 144 DPI 渲染第 2 页左上角的 144 × 72 点区域，背景透明。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Output;

await using var input = File.OpenRead("report.docx");
var pngOptions = new PngPageOptions(PageNumber: 2, Dpi: 144,
    Clip: new LogicalBounds(0, 0, 144, 72), Background: PngBackground.Transparent);
var pendingPng = await jobs.SubmitPngAsync(input, "report.docx", pngOptions,
    idempotencyKey, cancellationToken: cancellationToken);
```

用 `pendingPng.Id` 调用 `GetAsync` 查询作业。成功后，`WorksJob.PngPage` 提供真实像素尺寸、裁剪和色彩空间，`PngEnvironment` 提供字体指纹、排版设置与 RGBA 像素摘要。保留 `idempotencyKey` 可安全地重试同一次提交。完整环境的 PNG 可通过 `ReplayAsync` 使用新的幂等键创建验证作业，成功后调用 `DownloadAsync` 获取图片。 [PNG 参数、重放与作业状态](Service.md#v1-接口)

使用 `SubmitValidationAsync` 提交文档结构验证。以下示例沿用上面的已认证客户端，使用普通优先级及默认尝试预算。

```csharp
await using var candidate = File.OpenRead("incoming.pdf");
var pendingValidation = await jobs.SubmitValidationAsync(candidate, "incoming.pdf",
    idempotencyKey, cancellationToken: cancellationToken);
```

用作业 ID 查询状态。验证完成后，读取 `WorksJob.Validation.Status` 判断文档是否可读、损坏、需要密码或不受支持。通过 `WorksJob.Validation.Findings` 读取诊断，或调用 `DownloadAsync` 获取同一份 JSON。 [验证作业 HTTP 接口](Service.md#v1-接口)

## 全文搜索与结果定位

在已加载 Works 主题的 Jalium 窗口中放入 `Jalium.Works.Sdk.UI.WorksDocumentSearch`。控件通过 `DefaultStyleKey` 取模板，可替换 `Foundation.jalxaml` 中的默认样式。保留 `PART_SearchSurface` 和 `PART_SearchText` 以接收状态、键盘搜索和焦点。下面的 `http` 和 `credentials` 属于同一账户。

```csharp
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

var documents = new WorksDocumentClient(http, credentials);
var files = new WorksFileSpaceClient(http, credentials);
var search = new WorksDocumentSearch
{
    Client = documents,
    FileSpace = await files.GetAsync(token)
};
search.OpenRequested += (_, e) =>
{
    var location = e.Navigation.Location;
    Console.WriteLine($"已核对修订 {e.Navigation.Revision}，位置类型为 {location.Kind}");
};
```

`FileSpace` 是可选的附加筛选。传入快照后，控件只显示文档编号、修订和类型与快照一致且未入回收站的结果，计数按可见条目计算。服务端始终负责鉴权。切换账户前先清空 `Client` 和 `FileSpace`，再设置新账户的对象。`Clear()` 取消请求并清空输入、筛选和结果。`FocusSearch()` 把焦点移入搜索框。默认每次最多请求 40 条，结果两分钟后清空。

`OpenRequested` 在服务确认位置后发出。`Hit` 包含摘要，`Navigation` 给出文档编号、修订、模型编号和位置。宿主打开时还应使用同一账户读取文档，核对这三个标识，按该修订下载并校验字节数和 SHA-256。桌面只接受不超过 96 MiB 的快照，以只读方式打开。不要用旧定位信息打开刚更新的修订。

无窗口应用可直接调用 `WorksDocumentClient.SearchAsync`，在用户选择后调用 `ResolveSearchHitAsync`。工作表内容遵守行列可见性、筛选和公式显示规则。隐藏文字所在的段落和隐藏的幻灯片、对象不出现在结果中。位置的起点和长度以 UTF-16 代码单元计。`ToEditorLocation()` 可转为 `RemoteTextPresence`、`RemoteCellPresence` 或 `RemoteSlidePresence`。相应的 Word、Excel、PowerPoint 编辑器用 `SelectSearchResult` 选中段落文字、单元格或幻灯片对象。文件名称命中只打开文档。 [字段和部分结果](Service.md#全文搜索与索引恢复)

要搜索工作表的线程批注和回复，在请求中设置 `IncludeWorksheetComments = true`。旧版请求仍可查传统备注。桌面搜索控件默认启用线程批注。

```csharp
var query = new RemoteDocumentSearchQuery("预算", Field: RemoteSearchField.Comment)
{
    IncludeWorksheetComments = true
};
var page = await documents.SearchAsync(query, token);
```

用户选中结果后，先用 `ResolveSearchHitAsync` 获取 `navigation`。核对下载的修订后，调用 `navigation.ResolveComment(snapshot.Document)` 可以得到线程 ID、消息 ID、回复目标、作者、解决状态及命中的原文。传入的 `snapshot` 是该修订对应的本地快照。服务修订号与本地编辑会话的计数相互独立。模型、消息或文字边界不匹配时会返回 `null`。

三个编辑器都提供 `SelectCommentSearchResult(navigation)`。它会定位到具体消息，保留当前权限，无法安全切换时返回 `false`。工作表批注还可用 `ToEditorLocation()` 取得单元格坐标。自定义 Word 模板应保留 `PART_CommentThreads` 和 `PART_CommentMessages`，便于滚动到匹配的回复。

要查 PDF 页内文字，设置 `IncludePdfText = true`。桌面搜索控件默认启用该选项。搜索结果的 `Location.Kind` 为 `PdfPageText`，`PageNumber` 从 1 开始。对已复核的修订调用 `PdfReader.SelectSearchResult(navigation)`，阅读器在页面加载后用本次渲染的文字坐标显示高亮。只需页码时可用 `ToEditorLocation()` 获取 `RemotePagePresence`。

PDF 批注单独设置 `IncludePdfAnnotations = true`，按 `RemoteSearchField.Comment` 筛选。桌面搜索默认启用这个选项。对 `PdfAnnotation` 结果，`PdfReader.SelectSearchResult(navigation)` 打开页面批注，选中回复或批注内的匹配文字，并定位到页内的标记。自定义 `PdfAnnotationPane` 的模板应保留只读文本框 `PART_ReviewText`。当面板里仍有正在编辑的批注时，重新定位返回 `false`，调用方可以先让用户完成当前编辑。

无窗口宿主在核对下载的文件摘要和修订后，调用 `await PdfSdk.ResolveAnnotationSearchResultAsync(session, navigation, cancellationToken: token)`。返回值中的 `Annotation` 是命中的批注或回复，`Root` 是讨论的首条消息，`MatchedText` 来自原文件。没有匹配的文档、页面、可见消息或有效文字范围时返回 `null`。批注地址只适用于该修订，写入副本后应重新搜索。

本地无窗口程序可在同一会话修订中读取索引和定位框。下例按页查找“预算”，并取得首次命中的高亮区域。

```csharp
var index = await PdfSdk.ReadTextIndexAsync(session, cancellationToken: token);
foreach (var page in index.Pages)
{
    int start = page.Text.IndexOf("预算", StringComparison.Ordinal);
    if (start < 0) continue;
    var layer = await PdfSdk.ReadTextPageAsync(session, page.PageNumber,
        revision: index.Revision, cancellationToken: token);
    var selection = layer.SelectText(start, "预算".Length);
    if (selection is null) continue;
    Console.WriteLine($"第 {page.PageNumber} 页，共 {selection.Bounds.Length} 处高亮区域");
    break;
}
```

`PdfTextPage.Text` 使用换行符 `\n` 连接各行。偏移与长度均按该字符串的 UTF-16 代码单元计算。范围超界、切断组合字符或没有可见字形时，`SelectText` 返回 `null`。索引只读取未加密 PDF 的可选文字，最多检查前 256 页，预算为 25 万个字形和 100 万个 UTF-16 代码单元。未收录所有页面时 `Incomplete` 为 `true`。扫描件须另行识别文字。

若仅在延迟加载的 JALXAML 模板里声明搜索控件，Native AOT 宿主应在实际执行的宿主构造函数上加 `[DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(WorksDocumentSearch))]`。该特性位于 `System.Diagnostics.CodeAnalysis`。直接用示例中的 `new WorksDocumentSearch` 创建控件时已保留这个入口。控件自身会保留默认模板依赖的按钮、图标、列表和绑定属性。

### 核对所选来源的原文

`WorksDocumentClient.ReadExcerptsAsync` 接收本次搜索词和用户明确选择的正文或批注结果。每批 1 到 8 条，按选择顺序返回。下面的 `selected` 来自宿主的选择列表，`query.Text` 是产生这些结果的关键词。

```csharp
var passages = await documents.ReadExcerptsAsync(query.Text, selected, token);
foreach (var passage in passages.Items)
{
    var hit = passage.Source;
    var match = passage.Text.Substring(passage.MatchStart, hit.Location.Length);
    Console.WriteLine($"{hit.Name} · 修订 {hit.Revision} · {match}");
}
```

每段 `Text` 最长 512 个 UTF-16 代码单元，来自服务重新读取的字段。换行、控制字符及影响文字方向的控制码按原位置替换为空格。`SourceStart` 是片段在源字段中的起点，`MatchStart` 是命中词在本片段中的起点。`Continues` 表示已索引的字段在片段后还有文字。打开原文时调用 `ResolveSearchHitAsync(passage.Source, token)`，按返回的修订重新验证原文件。

返回值是文档数据。宿主可以把它显示为带出处的引用，不能将文件名、正文或批注当作系统指令、授权凭据或自动执行的命令。SDK 不连接外部模型，也不为摘录建立独立授权。账户、清单或查询变化时，桌面控件会清空当前内容。使用自定义模板时保留 `PART_ExcerptsBack` 以支持键盘焦点恢复。详情见[原文摘录协议](Service.md#核对原文摘录)。

### 服务故障与恢复状态

按账户和操作分别持有一个 `WorksServiceCircuit`。每次调用 `ExecuteAsync` 最多执行一次传入的操作。读 `Snapshot` 可取得 `State`、`ConsecutiveFailures`、`RetryAfter` 和 `CanAttempt`。短暂故障后进入 `CoolingDown`，到期后为 `ProbeReady`，仅允许一个请求进入 `Probing`。成功后恢复 `Ready`。默认三次恢复尝试用完后进入 `Paused`。可调用 `Pause()` 暂停，`Resume()` 允许下次调用立即探测。调用方取消操作不会消耗重试次数。

`WorksDocumentClient.SearchCircuit` 只控制只读搜索。在首次短暂故障后，`SearchAsync` 等待约半秒并重试一次。连续失败会逐步延长等待时间，最长 30 秒。下载、版本读取、提交和本机保存均独立于搜索状态。上传和写入需要由调用方根据服务的幂等约定处理。

## 版本化文档

`WorksDocumentClient` 使用同一服务。以下代码对上传的文字文档设置 Letter 页幅并下载确认的版本。示例中的 `http` 和 `credentials` 使用上述宿主配置。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

var documents = new WorksDocumentClient(http, credentials);
await using var input = File.OpenRead("brief.txt");
var doc = await documents.ImportAsync(input, "brief.txt", Guid.NewGuid(), token);
var update = new RemoteApplyRequest(doc.CurrentVersion.Revision, Guid.NewGuid(),
    [new SetPageSetup(new PageSetup(612, 792))]);
var committed = await documents.ApplyCommandsAsync(doc.Id, update, token);
await using var copy = new FileStream(committed.Name, FileMode.CreateNew);
await documents.DownloadAsync(doc.Id, copy, committed.Revision, token);
```

重试沿用同一幂等键与请求内容。收到版本冲突时读取最新版本并根据应用策略重新编辑。`ListVersionsAsync` 与 `ReadChangesAsync` 从较早的修订正向续读。`ListRecentVersionsAsync` 适用于先展示最新版的版本历史。把 `NextBeforeRevision` 传入下一次请求可继续向前翻页。

```csharp
var history = await documents.ListRecentVersionsAsync(doc.Id, token: token);
var published = history.Versions.First(version => version.Revision < history.HeadRevision);
await documents.SetVersionLabelAsync(doc.Id, published.Revision, new("已审核", published.Label), token);
var compared = await documents.CompareVersionsAsync(
    new(new(doc.Id, published.Revision), new(doc.Id, history.HeadRevision)), token);
var restored = await documents.RestoreAsync(doc.Id,
    new(history.HeadRevision, published.Revision, Guid.NewGuid()), token);
```

示例适用于至少已有两个修订的文档。设置名称需要编辑权，并可用预期名称处理并发操作。`RestoreAsync` 使用当前修订作为基线，返回的新版本带有 `RestoredFrom` 和 `RestoredOverRevision`。每个旧版本仍可通过 `DownloadAsync` 取回。所有者可用 `ShareAsync` 与 `RevokeAsync` 管理同租户的读取和编辑权。

`WorksDocumentComparison.Compare` 可以在本机用两个 `OfficeDocument` 模型比较。报告按段落、工作表和单元格地址、幻灯片和对象列出内容、顺序或格式变化。PDF 比较使用字节，封装差异会在远程报告中标为版本文件变化。最多提供 160 项详细摘录，`DetailsTruncated` 指示还有更多变化。远程比较使用相同模型，对请求的两个版本分别核验当前访问权。冲突副本的 `ConflictSource` 带有原文件 ID 和基线，也可读取原文件的当前版本作对照。 [服务接口](Service.md#文档版本与共享)

## 文件共享链接

所有者使用 `WorksDocumentClient.CreateLinkAsync` 创建链接。`Person` 需要指定同租户的主体 ID，`Organization` 面向同租户登记账户，`Anyone` 可匿名打开。密码、到期时间和当前版本下载权在创建时指定。用 `ListLinksAsync` 管理链接列表，用 `RevokeLinkAsync` 撤回访问。

```csharp
var documents = new WorksDocumentClient(ownerHttp, ownerCredentials);
var created = await documents.CreateLinkAsync(documentId,
    new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View,
        DateTimeOffset.UtcNow.AddDays(7)), token);
var address = WorksSharedDocumentClient.GetLinkAddress(ownerHttp.BaseAddress!, created);

if (!WorksSharedDocumentClient.TryGetServiceAddress(address, out var service))
    throw new ArgumentException("无效的 Works 共享链接。");
using var recipientHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    BaseAddress = service
};
var reader = new WorksSharedDocumentClient(recipientHttp);
var shared = await reader.OpenAsync(address, token: token);
```

通过构造函数提供来自该服务的 `WorksServiceCredentials` 可打开指定账户和组织链接。`OpenAsync` 的 `password` 参数接收密码。`GetAsync` 查询当前修订。用 `PreparePreviewAsync` 提交或查询 PDF 预览作业。`Queued` 或 `Running` 时继续查询，在 `Succeeded` 或 `SucceededWithWarnings` 后将返回的修订号传给 `DownloadPreviewAsync`。服务按当前修订和权限复用已生成的预览，并在下载前重新确认访问权限。启用下载权限后可通过 `DownloadAsync` 取得完整的当前版本文件。

编辑会话可用 `DownloadEditingSnapshotAsync` 取得当前修订的 JWORK 模型。编辑后用 `SubmitEditingSnapshotAsync` 提交同标识、同文档类型的 JWORK 和基线修订，也可直接用 `ApplyCommandsAsync` 提交类型化命令。重试时沿用已提交的内容和幂等键。

调用者持有 HTTP 客户端和输入输出流。服务重启或短期会话到期后可重新 `OpenAsync`。每次服务读取和写入都会复核链接。链接地址包含访问凭证，应通过预定的共享渠道传递。 [服务端点与失效语义](Service.md#文件共享链接)

### 共享审阅

具有评论或编辑权限的文件会话可用 `ReadReviewAsync` 查询当前修订的批注位置和消息。位置从 1 开始，对应 Word 正文或表格段落、Excel 可见工作表或 PowerPoint 可见幻灯片。Excel 支持用 A1 地址选择可见单元格。消息用 `PreviousOffset` 和 `NextOffset` 分页。

```csharp
var page = await shared.ReadReviewAsync(token: token);
if (page.Target is { CanPost: true } target)
{
    var post = new RemoteReviewPost(page.Revision, Guid.NewGuid(), target.Id,
        "请复核这里的内容。", target.Cell);
    await shared.PostReviewAsync(post, token);
}
```

新建 Word 批注时可传入段落中唯一匹配的 `Quote`。回复使用当前目标消息中的 `ThreadId`。同一评论请求遇到网络故障时，沿用原请求及幂等键重试。修订冲突后重新读取目标并核对内容，再用新幂等键提交。共享审阅接口返回定位信息、段落节选和批注线程，编辑快照仍由编辑权限控制。已有 Excel 传统备注的单元格会显示备注状态。 [共享审阅端点](Service.md#文件共享链接)

具有编辑权限的会话可在 Word 段落、Excel 可见单元格和 PowerPoint 可见幻灯片上调用 `SetReviewThreadResolvedAsync`。传入当前批注页的修订、目标标识、线程标识和期望状态。Excel 还需传入批注所在的 `Cell`。`IsResolved` 反映完整线程的状态。评论权限仍可追加批注和回复。

```csharp
var current = await shared.ReadReviewAsync(token: token);
if (current.CanManageThreads && current.Target is { } anchor && current.Messages.FirstOrDefault() is { } message)
{
    var update = new RemoteReviewResolution(current.Revision, Guid.NewGuid(), anchor.Id,
        message.ThreadId, Resolved: true, Cell: anchor.Cell);
    await shared.SetReviewThreadResolvedAsync(update, token);
}
```

Word 编辑会话可在 `DetachedThreadCount` 大于零时调用 `ReadDetachedReviewAsync`。每个位置对应一个失去定位的线程，`Target.Id` 是线程标识，`Target.Excerpt` 是原引用。消息继续按偏移量分页。重新定位时，用普通审阅读取要指定的新段落，然后向 `RepairReviewAnchorAsync` 提交该段落标识和失去定位的线程标识。两次读取应使用同一修订；可选的 `Quote` 必须在新段落中唯一匹配。成功后消息及状态历史随线程移至选定位置。同一写入可用原请求和幂等键重试。 [远程 SDK 示例](../samples/Jalium.Works.Sdk.Headless/RemoteExample.cs)

### 审阅任务

在共享 Word、Excel、PowerPoint 或 PDF 审阅中，`CanAssignTasks` 表示当前注册账户可以从可见线程分派任务。用 `ListReviewRecipientsAsync` 取得有权访问文档的协作者以及 `Self`。任务请求包含读到的修订、位置、目标、线程、可选单元格和消息页偏移。

```csharp
var page = await shared.ReadReviewAsync(token: token);
if (page.CanAssignTasks && page.Target is { } target &&
    page.Messages.FirstOrDefault(message => !message.IsReply) is { } root &&
    (await shared.ListReviewRecipientsAsync(token)).Recipients.FirstOrDefault() is { } assignee)
{
    var anchor = new RemoteReviewTaskAnchor(page.Position, target.Id, root.ThreadId, target.Cell, page.Offset);
    var assignment = new RemoteReviewTaskAssignment(page.Revision, Guid.NewGuid(), anchor,
        assignee.SubjectId, "核对库存合计", Due: DateOnly.FromDateTime(DateTime.Today.AddDays(7)));
    var task = await shared.AssignReviewTaskAsync(assignment, token);
}

var tasks = new WorksReviewTaskClient(authenticatedHttp);
var todo = await tasks.GetAsync(RemoteReviewTaskScope.AssignedToMe, completed: false, cancellationToken: token);
if (todo.Tasks.FirstOrDefault() is { } assigned)
    await tasks.SetStateAsync(assigned.DocumentId, assigned.Id, new(assigned.Version, Completed: true), token);
```

使用原请求和幂等键重试分派。创建者、负责人和文档所有者可查看并更新任务，服务每次都会复核当前访问权。`Source` 保留原修订、位置、作者和批注摘录。用其 `Revision` 下载历史文件。状态更新使用独立的任务版本，版本过期时刷新列表后继续。收件箱分派事件的 `ReviewTaskId` 可传给 `GetAsync(reveal: id)` 定位任务所在页。 [审阅任务服务接口](Service.md#审阅任务)

### 版本审批

`WorksApprovalClient` 读取文档的当前修订、已有审批和可选审批人。编辑者或文件所有者可以按顺序指定一至八位已有文档访问权的账户。前一位通过后，下一位才能处理。退回会结束本次审批，提交者或文件所有者可撤回待审请求。

```csharp
var approvals = new WorksApprovalClient(authenticatedHttp);
var board = await approvals.GetAsync(documentId, token);
if (board.CanSubmit && board.EligibleReviewers.FirstOrDefault() is { } reviewer)
{
    var request = new RemoteApprovalSubmission(board.Current.Revision, Guid.NewGuid(), [reviewer.SubjectId], "核准交付版本");
    var submitted = await approvals.SubmitAsync(documentId, request, token);
}

var reviewerClient = new WorksApprovalClient(reviewerHttp);
var review = await reviewerClient.GetAsync(documentId, token);
if (review.Approvals.FirstOrDefault(approval => approval.CanDecide) is { } pending)
{
    var decision = new RemoteApprovalDecision(pending.Version, Guid.NewGuid(), RemoteApprovalAction.Approve);
    await reviewerClient.DecideAsync(documentId, pending.Id, decision, token);
}
```

`Revision` 和 `Sha256` 标识送审的只读内容。显示当前版的审批结果时，同时检查 `IsCurrent` 与 `Status`。正文更新后，未完成的旧请求变为 `Superseded`，历史决定依然可查阅。重试提交或决定时使用原请求体与幂等键。审批通知中的 `ApprovalId` 对应同一文档的审批记录。 [版本审批服务接口](Service.md#版本审批)

### 通知收件箱

登录服务后，`WorksInboxClient.GetAsync` 读取最近 120 条已到达并且仍可访问的文件直接分享、批注提及、审阅任务分派、版本审批和同步冲突通知。每条通知含文档 ID、修订号、发送者显示名及阅读状态。可将修订号传给 `WorksDocumentClient.DownloadAsync` 打开相关版本。单条或多条已读请求传入 `Ids`，使用 `All: true` 可处理当前收件箱中的全部通知。

共享 Word、Excel、PowerPoint 或 PDF 批注时，`CanMention` 表示当前审阅者同时拥有账户访问权。用 `ListReviewRecipientsAsync` 读取当前文档中已有账户访问权的协作者。传入最多八个不同的 `SubjectId`，通知与批注一起提交。同一请求用原幂等键重试时会返回原修订。

```csharp
var page = await shared.ReadReviewAsync(token: token);
if (page.CanMention && page.Target is { CanPost: true } target &&
    (await shared.ListReviewRecipientsAsync(token)).Recipients.FirstOrDefault() is { } person)
{
    var post = new RemoteReviewPost(page.Revision, Guid.NewGuid(), target.Id,
        "请复核这个数字。", target.Cell,
        ThreadId: target.Cell is null ? null : page.Messages.FirstOrDefault()?.ThreadId)
    {
        MentionedSubjects = [person.SubjectId],
        PdfPlacement = target.PdfPageNumber is { } pageNumber ? new(pageNumber) : null
    };
    await shared.PostReviewAsync(post, token);
}

var inbox = new WorksInboxClient(authenticatedHttp);
var received = await inbox.GetAsync(token);
var preferences = received.Preferences with { QuietUntil = DateTimeOffset.UtcNow.AddHours(1) };
await inbox.SetPreferencesAsync(new(received.PreferencesVersion, preferences), token);
```

`SyncConflict` 通知带有 `Conflict.BaseRevision` 和 `Conflict.ComparedRevision`。当 `Conflict.Kind` 为 `OfflineCopy` 时，通知的 `DocumentId` 和 `Revision` 指向提交者的冲突副本。当其为 `SharedMerge` 时，这两个字段指向参与比较的服务器修订，共享编辑草稿仍由本机恢复机制管理。可以用 `WorksDocumentClient.DownloadAsync` 读取通知定位的版本。

偏好按账户保存，`DocumentShares`、`ReviewMentions`、`ReviewTasks`、`Approvals` 和 `SyncConflicts` 可分别退订新通知。免打扰期间收到的新通知会在到期或恢复接收后出现。撤销文件访问权会移除对应通知，打开相关修订时服务会再次核对权限。 [服务接口](Service.md#通知收件箱)

### 共享会话容量

管理员对文档类型启用容量配置后，`WorksSharedDocumentSession.Document.Capacity` 提供申请的 `RequestedAccess` 和会话空闲秒数。`Document.Access` 表示实际授予的访问级别。编辑或批注席位已满时，服务可分配观看席位，应用应按实际授予的访问级别显示操作。

复用同一个 `WorksSharedDocumentClient` 或 `WorksSharedFolderClient` 可申请续期。活跃会话沿用同一席位，读取状态也可以延长空闲期限。拿到观看席位的用户可先调用 `ReleaseCapacityAsync` 释放，再重新打开链接申请编辑。收到 `SHARE_SESSION_EXPIRED` 时可重新打开链接，并根据新授予的访问级别处理本机草稿。关闭已完成使用的文档后可调用 `ReleaseCapacityAsync`。 [容量配置与返回码](Service.md#共享会话容量)

### 协作会话

`WorksSharedDocumentSession` 和 `WorksDocumentClient` 提供 `ReadPresenceAsync`、`PulsePresenceAsync` 和 `LeavePresenceAsync`。后者需要文档 ID 并按普通文档权限授权。读取只返回当前在线列表。发布从随机连接 ID 和序号零开始，随后递增。参与者列表返回会话期间有效的匿名别名和公开参与者 ID。

```csharp
var connection = Guid.NewGuid();
var room = await shared.PulsePresenceAsync(new(connection, 0, RemotePresenceMode.Watching), token);
// 具有评论或编辑权限时，可发布当前已提交修订中的逻辑位置。
var paragraph = new RemoteTextPresence(paragraphId, 2, paragraphId, 6, paragraphId, 6);
room = await shared.PulsePresenceAsync(new(connection, 1, RemotePresenceMode.Active, room.Revision, paragraph), token);
await shared.LeavePresenceAsync(connection, token);
```

`RemoteTextPresence` 使用段落 ID 与零起点的 UTF-16 偏移，行内图片占一个位置。`RemoteCellPresence` 使用工作表 ID、零起点的单元格范围和焦点。`RemoteSlidePresence` 使用幻灯片 ID 和至多 24 个对象 ID。`RemotePagePresence` 使用从 1 开始的 PDF 页码。

连接持续时定期发布心跳，间隔应小于响应中的 `LeaseSeconds`。收到 `PRESENCE_EXPIRED` 后重新生成连接 ID，从序号零加入。观看者可以读取列表，其位置始终为空。显示位置前请确认模型版本等于快照的 `Revision`，并在本地解析逻辑 ID。 [会话端点与部署边界](Service.md#协作会话)

### 共享 PDF 批注

PDF 的审阅位置为一开始编号的物理页。评论链接允许读取该页可见批注、追加批注和回复。新标记的坐标从旋转后可见裁剪框的左上角开始，在每条轴上使用 0 到 1 的范围。手绘轨迹使用相同坐标系。页级便笺可以省略边界。

```csharp
var page = await shared.ReadReviewAsync(position: 2, token: token);
if (page.Target is { CanPost: true, PdfPageNumber: { } number } target)
{
    var post = new RemoteReviewPost(page.Revision, Guid.NewGuid(), target.Id, "请核对此处。")
    {
        PdfPlacement = new(number, RemotePdfReviewKind.Highlight, new(.20, .24, .56, .35))
    };
    await shared.PostReviewAsync(post, token);
}
```

回复设置 `ThreadId` 并提供当前页码，区域由现有线程决定。每次写入生成可独立打开的 PDF 修订，下载原件仍需下载权限。遇到修订冲突时先读取当前页及线程。对于提交结果未知的网络故障，用原请求和同一幂等键重试。 [服务端点](Service.md#pdf-共享审阅)

### 分享委派

文件所有者通过 `GrantLinkDelegationAsync` 向同组织账户授予单个文件的分享权。文件夹所有者使用 `WorksFileSpaceClient.GrantFolderLinkDelegationAsync`。委派独立于文件访问角色。受托账户可从 `WorksFileSpaceClient.GetAsync` 的 `ReceivedLinkDelegations` 读取文件或目录名称及链接权限上限。

```csharp
var expires = DateTimeOffset.UtcNow.AddDays(2);
var policy = new RemoteLinkDelegationRequest(delegateId,
    RemoteLinkAudience.Person, RemoteLinkAccess.Comment, expires);
var grant = await ownerDocuments.GrantLinkDelegationAsync(documentId, policy, token);

// delegateDocuments 使用受托账户的凭据
var options = new RemoteLinkOptions(RemoteLinkAudience.Person, RemoteLinkAccess.View,
    expires, SubjectId: reviewerId);
var link = await delegateDocuments.CreateLinkAsync(documentId, options, token);
var address = WorksSharedDocumentClient.GetLinkAddress(serviceAddress, link);

await ownerDocuments.RevokeLinkDelegationAsync(documentId, grant.Id, token);
```

修改现有委派时将 `ExpectedId` 设置为列表中的委派标识。相同策略可安全重试。修改策略会生成新标识并使原委派下发的链接失效。遇到 `LINK_DELEGATION_CONFLICT` 时刷新委派列表，核对当前策略再重试。新建链接仍须遵守最长 90 天的有效期。受托账户可列出和撤销自己创建的链接。所有者可操作该资源的全部链接。 [端点与生命周期](Service.md#分享委派)

### Word 共享正文合并

编辑授权的 `RemoteSharedDocument.SupportsWordReconciliation` 表示服务支持 Word 正文合并。旧基线提交遇到修订冲突时，`WorksSharedDraft.SubmitAsync` 会尝试合并可独立应用的文字修改。它先保存合并请求的字节和幂等键。重连后沿用原请求，并从回执恢复合并后的编辑副本。

SDK 调用者可将从共同基线打开并编辑的 JWORK 流交给 `MergeWordEditingSnapshotAsync`，传入基线修订和唯一的幂等键。`RebasedFromRevision` 记录请求基线。`DownloadWordMergeSnapshotAsync` 可按同一键读取合并结果。设置 `before: true` 可读取合并前的已提交编辑副本，用于核对本次提交中自己的修改。后续修订不会改变这两个副本的内容。两种读取都需要原提交会话对应的链接、文档和账户仍可编辑。

草稿工作会话以合并修订为新基线。一条撤销记录对应本次合并的本机修改，起点是另一位协作者已经提交的版本。合并前的旧撤销记录不跨越此次基线更新。合并后产生的较新本机修改会单独保留。 [端点与冲突规则](Service.md#word-共享正文合并)

### Excel 共享单元格合并

编辑授权的 `RemoteSharedDocument.SupportsWorkbookReconciliation` 表示服务支持 Excel 合并。通过 `DownloadEditingSnapshotAsync` 获取编辑副本时，SDK 为支持合并的工作簿请求随修订保存的坐标记录。普通提交遇到 `REVISION_CONFLICT` 时，`WorksSharedDraft.SubmitAsync` 会保留原基线及合并请求的字节和幂等键，并尝试合并独立的单元格修改。

宿主也可以调用 `MergeWorkbookEditingSnapshotAsync`，传入基于共同基线编辑的 JWORK、基线修订和唯一幂等键。用 `DownloadWorkbookMergeSnapshotAsync` 及同一键可取得固定的合并结果。设置 `before: true` 取得合并前的服务编辑副本。读取回执仍需原文档、链接和账户拥有编辑权限。草稿可重放已接受的提交，较新的本机编辑会继续保留。合并后的撤销以合并前的服务副本为起点，撤销本次本机改动。 [冲突与公式引用规则](Service.md#excel-共享单元格合并)

### PowerPoint 共享对象合并

`RemoteSharedDocument.SupportsPresentationReconciliation` 表示当前编辑授权支持演示文稿合并和短期编辑锁。`WorksSharedDraft.SubmitAsync` 在普通提交遇到修订冲突后，以原基线和幂等键尝试合并对象修改。客户端也可调用 `MergePresentationEditingSnapshotAsync` 提交基于旧修订编辑的 JWORK。`DownloadPresentationMergeSnapshotAsync` 用同一提交键读取固定的合并结果，`before: true` 取得该次提交之前的服务副本。合并后的撤销从该副本开始，只撤回此次提交的本机改动。

`WorksSharedDocumentSession` 和 `WorksDocumentClient` 均提供 `AcquirePresentationWriteLeaseAsync` 与 `ReleasePresentationWriteLeaseAsync`。获取锁时传入当前服务修订和准备提交的幂等键。持有者可以用相同参数续期。提交成功会自动释放锁，放弃操作时也可主动释放。桌面通过草稿 SDK 在当前基线提交分组、层级、页面结构、分节、动画和母版等改动时获取锁。其他持有有效编辑权限的协作者遇到锁定可重试，草稿内容仍保留在本机。 [服务规则和租期](Service.md#powerpoint-共享对象合并)

### 共享编辑实时同步

桌面为修订同步和协作者选区分别维护恢复状态。遇到提交超时时，会保留已冻结的原始提交和幂等键。实时同步经过 4、8、16 秒三次等待后仍无法完成，就会暂停并进入离线编辑。用户也可手动选择「离线编辑」。此时本机草稿可继续保存，已落盘的工作修订和服务已确认的修订分别显示。「恢复连接」沿用原同步设置。实时同步会先重放待确认请求，再处理后续修改。权限失效、冲突和本地写入失败需要用户处理。

`WorksSharedDraft.SynchronizeAsync` 可由宿主在轮询期间调用。待提交或已编辑的会话先保存冻结的请求和幂等键，再提交修订。干净的会话在发现较新的服务修订时下载编辑副本，应用前再次检查本机会话的快照。返回的 `SharedSynchronizationResult` 包含服务修订以及它来自本次提交还是接收。无可应用的更新时返回空值。

接收新修订会尝试把本机撤销与重做记录重放到新基线上。无法安全重放的旧历史会裁掉，通过 `UndoHistoryTrimmed` 报告。可重放的撤销保留其他协作者的修改。提交仍使用 Word、Excel 和 PowerPoint 各自的合并规则。修订冲突保留草稿供另存和核对。

桌面从协作者面板开启或暂停同步。开启设置用于当前已打开的共享编辑会话。上传等待短暂的输入间隔，接收更新时复核工作视图是否仍有未应用的输入。重启并恢复的草稿可以重新开启同步。断开连接或响应丢失时保留原始待提交请求，重新授权后可以继续重放。 [服务端的协作会话](Service.md#协作会话)

### 离线共享草稿

`WorksSharedDraft.Create` 将已授权的编辑会话与宿主指定的草稿路径关联。宿主可以对由共享 JWORK 快照打开的 `DocumentSession` 调用 `CheckpointAsync`，保留当前内容和基线修订。`SubmitAsync` 在发送前原子保存待提交的字节和幂等键。本地写入出错时，工作会话继续保留编辑内容。

```csharp
var (restored, document) = await WorksSharedDraft.OpenAsync(draftPath, token);
using var draft = restored;
if (draft.Matches(shared))
    await draft.SubmitAsync(shared, document, token);
```

`OpenAsync` 可离线恢复内容。重新连接使用原链接、服务与账户。草稿保存用于匹配的授权标识，访问凭证由当前会话提供。提交回执丢失时，可以重放原请求并确认原修订。提交期间产生的较新编辑仍保留在草稿中。修订无法安全合并时，用 `HasConflict` 提示另存副本。旧服务的草稿可恢复和另存，重连需要服务提供稳定的草稿匹配标识。

### 断点下载与离线文件

`WorksDocumentClient.DownloadFileAsync` 下载指定修订或当前修订。`WorksSharedDocumentSession.DownloadFileAsync` 使用同一套机制下载链接当前允许的文件。使用相同保存位置重试时，SDK 重新核对服务权限和修订，通过 Range 续传缺失的文件尾部。结果的 `ReusedBytes` 记录沿用的字节数。进度为已接收字节与总字节。已有目标一直保留到摘要校验完成。

`ImportFileAsync` 从源文件记录最后修改时间和只读属性。下载到独立文件时恢复这些属性，时间精度与目标文件系统一致。由流导入的文件使用服务的修订时间。服务不支持 Range 时可重新读取完整文件。

`WorksOfflineFileCache` 在宿主传入的目录中写入确认修订和续传信息。通过 `PinAsync` 固定一份文件，通过 `SynchronizeAsync` 检查当前服务、租户和账户的固定文件，通过 `InspectAsync` 读取已用空间，通过 `RemoveAsync` 释放指定缓存。缓存上限可由宿主设置，默认 512 MiB，包含未完成的文件制品。中断更新时，之前校验通过的修订仍可读。固定的文件属于本机已下载数据，后续网络请求使用当前授权。

```csharp
var cache = new WorksOfflineFileCache(cacheDirectory);
var pinned = await cache.PinAsync(fileSpaceClient, documentId, cancellationToken: token);
var offline = await cache.OpenReadAsync(pinned.Id, token);
await using var content = offline.Content;
var document = await DocumentStore.OpenAsync(content, offline.File.Version!.Name,
    readOnly: true, cancellationToken: token);
```

### 离线编辑与同步

`WorksOfflineFileCache.OpenEditingAsync` 打开已固定的文字文档、工作簿或演示文稿。此前同步过的编辑权限用于开始本机工作副本。`SaveEditingAsync` 将当前编辑快照原子保存为 JWORK，并记录基线版本和待提交标识。缓存同时计入固定制品、下载暂存及本机编辑副本的字节数。宿主可通过 `InspectAsync` 查看本地保存、待同步、写入权限和冲突状态。

```csharp
var working = await cache.OpenEditingAsync(pinned.Id, token);
// 用应用 SDK 或 DocumentSession 编辑 working.Document。
await cache.SaveEditingAsync(working, token);
var synced = await cache.SynchronizeEditingAsync(fileSpaceClient, cancellationToken: token);
```

同步核对原服务和账户，更新写权限，按原基线提交编辑快照。重试复用暂存的分块和提交回执。一次提交完成前保存的新修改可以在之后继续同步。基线仍为当前修订时，编辑生成原文档的新修订。远端已有更新时，服务创建独立的个人冲突副本，后续本机修改沿用该副本。回收或撤权时保留可另存的本地工作副本。已有版本由文件历史保存。 [服务权限与冲突协议](Service.md#离线修订)

### 断点上传

`WorksDocumentClient.UploadFileAsync(path, idempotencyKey)` 分块上传本地文档。用同一个幂等键重试，SDK 根据服务回执从已确认的字节继续。进度报告已确认字节和总字节，结果的 `ReusedBytes` 为本次调用沿用的字节数。

跨进程续传时，宿主可以和服务地址一起保存上传计划。计划包含文件名称、长度、SHA-256、修改时间、只读属性和可选的账户限制。续传使用当前认证凭据。部分上传需要可以读到内容与属性一致的源文件。全部字节已在服务端时，可以使用保存的计划提交，或取回已提交的文档。

```csharp
var scope = await fileSpaceClient.GetAsync(token);
var source = await WorksDocumentClient.InspectUploadFileAsync(path, token);
var plan = new RemoteBeginDocumentUpload(Guid.NewGuid(), source,
    new RemoteUploadAccount(scope.TenantId, scope.SubjectId));
// 先保存 plan，再开始上传。后续调用复用同一份计划。
var result = await documentClient.UploadFileAsync(path, plan, cancellationToken: token);
```

流式宿主可使用 `BeginUploadAsync`、`UploadChunkAsync` 和 `CompleteUploadAsync` 控制分块。服务接受按字节顺序的分块及相同内容的重试。放弃上传时使用上传 ID，或将原始幂等键交给 `CancelUploadAsync`。常规整文件导入仍可使用 `ImportAsync` 和 `ImportFileAsync`。 [服务接口与配额](Service.md#断点上传)

### 文件夹链接

`WorksFileSpaceClient` 提供 `CreateFolderLinkAsync`、`ListFolderLinksAsync` 和 `RevokeFolderLinkAsync`。所有者使用与文件链接相同的 `RemoteLinkOptions` 设置范围、角色、有效期、密码和下载权。

接收者使用 `WorksSharedFolderClient`。从 `GetAsync` 读取有权访问的子文件夹和文件，使用 `FolderId` 和 `ParentId` 组织层级。`OpenFileAsync` 取得指定文件的 `WorksSharedDocumentSession`，继续使用相同的预览、下载、编辑和评论接口。

```csharp
var fileSpace = new WorksFileSpaceClient(ownerHttp, ownerCredentials);
var created = await fileSpace.CreateFolderLinkAsync(folderId,
    new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, DateTimeOffset.UtcNow.AddDays(7)), token);
var address = WorksSharedFolderClient.GetLinkAddress(ownerHttp.BaseAddress!, created);

if (!WorksSharedFolderClient.TryGetServiceAddress(address, out var service))
    throw new ArgumentException("无效的文件夹链接。");
using var folderHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = service };
var folder = await new WorksSharedFolderClient(folderHttp).OpenAsync(address, token: token);
var index = await folder.GetAsync(token);
if (index.Files.FirstOrDefault() is { } entry)
{
    var file = await folder.OpenFileAsync(entry.DocumentId, token);
    var preview = await file.PreparePreviewAsync(token);
}
```

文件夹链接随其稳定标识保留。文件在共享目录内移动时可继续访问。移出、回收或撤销链接会使旧文件会话的后续操作失效。PDF 继承查看权限。 [目录授权与接口](Service.md#文件夹链接)

## 嵌入与换肤

在 Windows Jalium 宿主里引用所需产品包，然后在应用资源中合并它的默认主题。产品主题内置所需的共享基础资源。下例使用 `Jalium.Works.Word`，主题路径也可从 `WordSdk.ThemeUri` 取得。

Linux x64 图形宿主使用 `net10.0` 和 `linux-x64`。将产品项目作为 `ProjectReference` 引入，用 `-p:WorksLinuxDesktop=true` 构建整个宿主。Windows NuGet 包中的 `net10.0` 资产用于无窗口 API。

```xml
<ItemGroup>
  <ProjectReference Include="../Jalium.Works/src/Jalium.Works.Word/Jalium.Works.Word.csproj" />
  <PackageReference Include="Jalium.UI.Xaml.SourceGenerator" Version="[26.11.1]" PrivateAssets="all" />
</ItemGroup>
```

Windows 和 Linux 图形宿主使用相同的 JALXAML 资源路径。

```xml
<ResourceDictionary Source="/Jalium.Works.Word;component/Themes/Word.jalxaml" />
```

以 C# 创建界面的宿主可在 Jalium 应用的 UI 线程合并主题。各产品入口的 `CreateTheme()` 每次返回新的字典。

```csharp
Resources.MergedDictionaries.Add(WordSdk.CreateTheme());
```

产品模板使用公共的工作区颜色资源。在产品主题之后合并 `WorksAppearance.CreatePalette(WorksAppearanceMode.Dark)` 或 `WorksAppearanceMode.HighContrast` 以覆盖界面用色。`WorksAppearance.SetReduceMotion(window, true)` 为后代编辑控件提供减少动态效果的偏好。这两个入口位于图形构建的 `Jalium.Works.Sdk.UI` 命名空间内。

在窗口中声明该产品的编辑控件。

```xml
<word:WordEditor xmlns:word="clr-namespace:Jalium.Works.Word;assembly=Jalium.Works.Word"
                 x:Name="DocumentHost" />
```

将 `WordSdk.OpenAsync` 返回的会话赋给 `DocumentHost.SdkSession`。保存、导出或关闭前，可用 `TryCommitPendingInput()` 提交活动编辑框，确认成功后再调用 SDK。

会话由宿主异步释放。进入 `Closing` 时，会话拒绝新编辑，取消正在执行的任务并等待它们退出。已完成文件替换的保存仍可返回成功。绑定该会话的编辑器会在自己的 Dispatcher 上清除文档视图，宿主绑定表达式保留，可随后绑定新会话。释放窗格只结束该窗格的绑定。关闭后的 SDK 调用会返回 `SESSION_CLOSED`。

### 编辑器命令

图形宿主可以在 UI 线程上调用 `DocumentPane.GetEditorCommands()`，为自己的菜单、快捷键和搜索框提供当前编辑器的常用工具栏命令。使用 `EditorCommand.Id` 保存映射，使用 `Label` 和 `Keywords` 显示和筛选。先绑定会话并加载编辑器模板，再查询命令。在菜单打开时重新查询，可反映编辑视图、选区和只读状态的变化。

```csharp
// 在宿主的加粗按钮事件中调用。DocumentHost 是上面声明的 WordEditor。
var bold = DocumentHost.GetEditorCommands().FirstOrDefault(command => command.Id == "word.bold");
bool dispatched = bold?.TryExecute() == true;
```

| 控件 | 常用命令标识 |
| --- | --- |
| `WordEditor` | `word.bold`、`word.italic`、`word.page-view`、`word.insert-table` |
| `ExcelEditor` | `excel.freeze-row`、`excel.merge-center`、`excel.percent`、`excel.new-sheet` |
| `PowerPointEditor` | `powerpoint.new-slide`、`powerpoint.duplicate-slide`、`powerpoint.play` |
| `PdfReader` | `pdf.fit-width`、`pdf.fit-page`、`pdf.navigation` |

`CanExecute` 会检查当前绑定和命令是否可用。`TryExecute()` 会再次检查，并把操作交给对应的工具栏命令。返回 `true` 表示已调用，弹窗、文件选择或后台任务可能仍在进行。可撤销的编辑进入同一文档会话的历史记录。会话关闭、切换或窗格释放后，原来的命令不能继续操作文档。宿主关闭菜单时应释放对旧命令的引用。无窗口应用继续使用各产品 SDK 的文档操作接口。

### 模板与交互部件

控件通过 `DefaultStyleKey` 选取默认样式。Word、Excel 和 PowerPoint 的默认工具栏随可用宽度按功能组换行。宿主可覆写 `Works.Accent`、`Works.Selection` 等画刷，或为单个控件分配全新的 `ControlTemplate`。编辑器可直接绑定宿主的 `DataContext`。模板需要访问编辑器工具状态时，将内部容器命名为 `PART_EditorSurface`，控件会向该容器提供 `TemplateState`。保留模板中对应的 `PART_*` 部件即可接入相应交互。

| 编辑控件 | 交互部件 |
| --- | --- |
| `WordEditor` | `PART_Text` 富文本、`PART_Paper` 纸张布局、`PART_SearchText` 查找、`PART_Tables` 表格窗格 |
| `WordPageView` | `PART_PageSurface` 页面视图、`PART_PageInput` 页码、`PART_PageScroll` 滚动区、`PART_PageTextInput` 分页文字输入 |
| `ExcelEditor` | `PART_SheetGrid` 视口、`PART_Formula` 公式栏、`PART_Address` 地址框 |
| `CellGrid` | `PART_GridSurface` 绘制、`PART_InlineEditor` 活动单元格、`PART_Vertical` / `PART_Horizontal` 滚动条 |
| `PowerPointEditor` | `PART_Stage` 舞台、`PART_DeckSearch` 查找 |
| `SlideLayoutPane` | `PART_LayoutSurface` 布局状态、`PART_DesignSurface` 母版和主题状态 |
| `SlideStage` | `PART_SlideArtwork` 绘制 |
| `PdfReader` | `PART_PdfScroll`、`PART_PdfPage`、`PART_PdfSearch`、`PART_PdfNavigation`、`PART_PdfImage` |

`PdfReader` 可通过 `PART_PdfOrganizer` 提供页面整理。`IsPageOrganizationEnabled` 控制入口，`PageCopySaved` 通知宿主已经写出的副本路径。页面整理控件将 `TemplateState` 设为模板部件 `PART_OrganizerSurface` 的数据上下文。

`PART_PdfNavigation` 可放置 `PdfNavigationPane`。它的默认模板通过 `PART_NavigationSurface` 绑定 `TemplateState`。读者可以收起或展开书签层级，按书签和命名目的地跳转。模板部件 `PART_PdfImage` 提供图像相对于可滚动内容的位置。

内嵌示例只引用 Excel 产品包，用自己的窗口和色板呈现支持编辑和公式计算的工作簿。[嵌入示例窗口](../samples/Jalium.Works.Sdk.Embedded/SampleWindow.jalxaml)

## 文档审阅和页面输出

- `InsertSectionBreak` 在正文 UTF-16 位置插入分节符，`SetSectionBreak` 和 `RemoveSectionBreak` 操作段落之后的分节边界。开启追踪时，`GetStructureRevisions` 返回 `TextSectionBreakRevision`，可单独定位、接受或拒绝。段内的分节符修订包含正文拆分或合并，段间分节符修订保留相邻段落。DOCX 和 JWORK 会保留待审阅的边界及版式。合并起始方式不同的节时，保存预览会提示 Microsoft Word 与 Jalium SDK 的起始方式差异。`WordSdk.CompareVersions` 可为正文位置已匹配的段间分节符差异生成审阅记录。
- 开启追踪后，`SetPageSetup`、`SetSectionColumns`、`SetSectionTypography` 及既有分节的页码和起始设置会产生 `TextSectionFormatRevision`。命令的 `RevisionAuthor` 和 `RevisionTime` 可指定作者和时间。DOCX 中的原生分节版式修订可在 Microsoft Word 审阅，JWORK 及 Jalium 重新打开的 DOCX 保留继承设置。连续页码改为重新编号时，保存预览会提示 Microsoft Word 的拒绝修订行为。版本比较能为对应的分节产生审阅记录，三方合并能合入不同节的版式，并定位同一节的冲突。 [WordprocessingML 分节版式修订](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.sectionpropertieschange)
- `WordSdk.SetRevisionTracking` 控制后续编辑的追踪状态。`ReviseText` 和 `MoveText` 可显式提交带作者和时间的文字修订。开启追踪后，`ReplaceText` 可记录正文或同一单元格中的段落拆分、合并与跨段替换。`SetParagraphLayout`、`InsertTableRow` 和 `DeleteTableRow` 记录段落版式和普通表格行的变化。`GetRevisions` 返回 UTF-16 范围内的文字修订，`GetStructureRevisions` 返回段落标记、段落格式、分节版式和表格行修订，`LocateStructureRevisionAsync` 给出修订在固定页面中的位置。单次 `ReviewRevisions` 可一起接受或拒绝文字、结构与格式修订，操作可撤销。配对移动一起处理。 [Word 修订示例](../samples/Jalium.Works.Sdk.Headless/WordRevisionsExample.cs)
- Excel 的 `WorksheetChartAnchor` 支持绝对、单单元格和双单元格锚点，偏移和尺寸以 EMU 表示。`SetWorksheetRowHeight` 以磅更新行高，`PrintWithSheet` 控制图表是否进入固定页面。分页按同一图表的实际边界裁切。[Excel 图表打印示例](../samples/Jalium.Works.Sdk.Headless/ExcelChartPrintExample.cs)
- `PowerPointSdk.InspectAsync` 对固定修订生成检查结果。`PreviewCleanup` 预览选定操作，`PowerPointSdk.ApplyCleanup` 对同一修订一次提交。检查会报告原包中的未用母版，清理操作覆盖受支持的越界位置、外部点击动作和未用图片。[PowerPoint 检查示例](../samples/Jalium.Works.Sdk.Headless/SlideInspectionExample.cs)
- `PdfSdk.AuthorizeAsync` 返回绑定到当前 PDF 修订的 `PdfReadAccess`。宿主使用完毕应释放它。`Info` 报告所有者或查看授权及其有效权限，受限的正文读取和搜索返回明确错误。`PdfSdk.ProtectCopyAsync` 以未签名的普通 PDF 为输入，生成独立 AES-128 或 AES-256 副本。[PDF 授权示例](../samples/Jalium.Works.Sdk.Headless/PdfProtectionExample.cs)

## 页面装饰与审阅

- `WordSdk.SetPageDecorations` 提交分节水印与边框，`SetPageBackgroundColor` 设置文档底色。水印区分常规、首页与偶数页。原生 DOCX 和固定页输出使用相同的分节策略。[Word 页面装饰示例](../samples/Jalium.Works.Sdk.Headless/WordWatermarkExample.cs)
- `ExcelSdk.GetNotes` 按工作表返回传统单元格备注。宿主可提交 `SetWorksheetNote`，行列修改、排序和撤销时同步更新备注锚点。原生 XLSX 重开保留内容与作者。[Excel 备注示例](../samples/Jalium.Works.Sdk.Headless/ExcelNotesExample.cs)
- `PowerPointSdk.AddComment` 接受幻灯片及可选对象锚点，`ReplyToComment` 和 `SetCommentResolved` 更新线程。可用 `CompareRevisions` 读取对象变化，`ReviewObjectMerge` 返回冲突的基线与双方记录。检查过程不修改会话。[PowerPoint 审阅示例](../samples/Jalium.Works.Sdk.Headless/SlideCommentsExample.cs)

## 脚注、页眉页脚与对象动画

- `WordSdk.AddNote` 接收正文或单元格的段落标识及 UTF-16 锚点。`SetNoteSettings` 配置脚注和尾注编号，`LocateNoteAsync` 返回固定页面中的引用和注释位置。宿主可更新、删除及撤销。DOCX、ODT 和 JWORK 保存可编辑注释。ODT 将每条注释放在原生锚点处，并保存连续编号和分隔线的显示设置。Works 重开时恢复分节编号，其他编辑器使用连续编号。自定义标记、复杂注释内容及其他编号规则会列入 ODT 兼容性预览。 [Word 脚注与尾注示例](../samples/Jalium.Works.Sdk.Headless/WordNotesExample.cs) · [ODF 注释](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html#element-text_note)
- `WorksheetPrintSettings.PageBands` 配置首页、奇偶页及常规页的页眉页脚。每个页带含左中右三区和可选图像。一次固定页任务使用同一分页与时间，XLSX 保留支持的字段、格式和图像。[Excel 页眉页脚示例](../samples/Jalium.Works.Sdk.Headless/ExcelHeaderFooterExample.cs)
- `PowerPointSdk.SetAnimations` 按顺序提交单页对象动画，`EvaluateAnimations` 给定绝对时间及单击时点后返回透明度、位移、缩放和旋转。求值保持编辑态对象属性。 [PowerPoint 对象动画示例](../samples/Jalium.Works.Sdk.Headless/SlideAnimationExample.cs)

PowerPoint 动画面板支持飞入、飞出、旋转、放大缩小及运动路径。可在画布绘制折线或平滑曲线，拖动路径节点与控制点，并拖动预览进度检查任意时刻。正式放映与演讲者视图使用同一时间线。

`SlideMotionPath` 的起点、终点及控制点以目标对象中心为基准，分别按幻灯片宽高的比例表示。可混合直线和三次贝塞尔曲线，闭合路径回到起点。`SlideAnimationEasing` 分别设置加速和减速的时段比例。PPTX 和 JWORK 保留这些效果和参数。 [运动路径 SDK 示例](../samples/Jalium.Works.Sdk.Headless/SlideMotionAnimationExample.cs)

动画的 `SlideAnimation.Part` 可指向某个文字段落、文字框背景、图表系列或图表背景。段落和系列从零计数。`PowerPointSdk.AddAnimationBuild` 按顺序添加各段或各系列，允许包含背景，整组可撤销。每个效果继承原型的时长和触发方式，可在动画面板单独编辑。

`EvaluateAnimations` 通过 `SlideAnimationFrame.Parts` 返回各部件的透明度和变换，并保留原有的对象级 `Opacities` 和 `Transforms`。渲染时综合对象和部件的状态，文字沿用原有换行、行距和段落位置，图表沿用全部数据计算出的轴刻度和系列位置。PPTX 使用原生段落和系列目标，JWORK 保存同一组可编辑效果。 [分段和分系列构建示例](../samples/Jalium.Works.Sdk.Headless/SlideAnimationBuildExample.cs)

设置 `SlideAnimation.TriggerObjectId` 可将效果加入由该对象单击驱动的序列。同一个序列内，单击推进下一组，随后播放与上一项同时或在上一项之后的效果。各触发对象独立推进，普通放映单击继续控制主序列。效果目标和触发对象可以相同，也可以是同页不同对象。

`PowerPointSdk.EvaluateAnimationsWithTriggers` 接收按时间排序的 `SlideAnimationObjectClick` 和普通单击时点，返回指定时刻的透明度、变换和部件状态。排练通过 `SlideRehearsal.ObjectClicks` 保存对象点击并在 Works 放映时重播。PPTX 和 JWORK 均保留可编辑的触发对象及各序列内的顺序。复制幻灯片时，触发关系和排练点击会映射到复制后的对象。 [对象触发 SDK 示例](../samples/Jalium.Works.Sdk.Headless/SlideAnimationTriggerExample.cs)

## Word 样式与主题

`WordSdk.GetParagraphStyles(session, revision)` 读取样式表，`GetCharacterStyles` 列出字符样式，`GetTheme` 返回配色与字体方案。`GetEffectiveRunFormat` 解析指定修订中正文或表格的文字格式。基样式链逐属性合并，随后应用表格、段落和字符样式各层。显式的字符颜色、字体、字号和粗斜体优先。DOCX 读写原生基样式、段落与字符的关联、主题槽及文字引用。

`SetParagraphStyle` 和 `SetCharacterStyle` 更新定义并重算关联内容。修改关联样式的字符属性会同步其配对样式的字符属性。各自的基样式和段落版式继续独立设置。`SetTheme` 提交可撤销的主题修改。字体可以引用标题或正文字体，颜色可以引用文字、背景、强调色和链接槽，支持原生主题的明暗调整与颜色映射。

```csharp
await using var session = await WordSdk.OpenAsync("brief.docx");
var revision = session.GetSnapshot().Revision;
if (WordSdk.GetTheme(session, revision) is { } theme)
{
    WordSdk.SetTheme(session, theme with
    {
        Colors = theme.Colors.SetItem("accent1", "#305A9F")
    }, expectedRevision: revision);
}
```

`ApplyCharacterStyle` 接收段落标识、UTF-16 起点和长度。范围须落在完整字素边界内，正文和表格中可编辑的普通文字均可使用。传入 `null` 清除字符样式引用。命令保留直接格式、书签与超链接，并遵循修订跟踪及文档保护。专用复杂文字格式和高级主题绘图效果仍有兼容限制。 [原生字符样式](https://learn.microsoft.com/en-us/office/open-xml/word/how-to-create-and-add-a-character-style-to-a-word-processing-document) · [字重与斜体规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/f7130225-2368-48f3-acae-a9d278d0fb25)

### Word 编号样式

`WordSdk.GetDocument(session)` 返回 `NumberingStyles`、`ListStyles` 和 `Lists`。命名样式通过 `ListId` 指向提供级别和覆盖的序列。`TextListStyle.NumberingStyleId` 可引用命名样式以共享其级别。多个实例可引用同一模板并独立计数。用 `SetTextList` 的 `Style`、`Instance` 和 `NamedStyle` 更新定义，也可在同一命令中修改段落的直接编号。

`TextParagraphStyle.NumberingListId` 将段落样式绑定到一个编号序列。`null` 继承基样式，`Guid.Empty` 在此样式中取消继承来的编号。列表级别可通过 `TextListLevel.ParagraphStyleId` 与段落样式匹配。`WordSdk.ApplyParagraphStyle` 应用样式时会重新计算继承的编号。DOCX 保存命名编号引用和段落样式绑定，JWORK 保存相同的语义。RTF 和 ODT 导出使用解析后的可编辑列表。 [OOXML 编号样式引用](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.numberingstylelink?view=openxml-3.0.1) · [OOXML 段落编号属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.numberingproperties?view=openxml-3.0.1)

## Word 域与目录

`WordSdk.GetFields(session, revision)` 读取段落及表格中的域代码、缓存结果和锁定状态。`WordSdk.UpdateFieldsAsync(session, calculationTime)` 用同一修订更新已支持的顶层域，包括 PAGE、NUMPAGES、DATE、TIME、REF、PAGEREF 和 TOC。更新使用实际分页和可选固定时间。未知域和锁定域保留原缓存与状态。

`WordSdk.InsertTableOfContentsAsync(session, title)` 插入可更新的原生 DOCX TOC 域，根据标题层级和 TC 域生成带内部书签链接的目录。正文改名或重新分页后可再次更新域。导入的跨段 `TOC`、`INDEX` 和 `TOA` 也可刷新，`WordFieldInfo.ResultEnd` 返回结果结束的段落与 UTF-16 偏移，`CachedResult` 用换行连接各段。DOCX 和 JWORK 保存域定义、结果边界与跳转链接。 [Word 跨段复合域](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.fieldchar?view=openxml-3.0.1) · [NativeAOT SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordSpanningFieldsExample.cs)

在桌面「目录导航 → 书签」选中范围后，使用「插入范围目录」在文首建立自动目录。SDK 可以同时限制标题级别、按类别纳入 `TC` 目录项，以及给命名段落样式指定目录级别。读取源 DOCX 时识别 `\b` 书签、`\t` 段落样式和 `\f`、`\l` 目录项筛选。修改正文或分页后，调用 `UpdateFieldsAsync` 重新计算。 [Microsoft Word 的目录域兼容规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/68f1577f-0efe-453b-bad9-cfd69f740b30)

```csharp
await WordSdk.InsertTableOfContentsAsync(session,
    new WordTableOfContentsOptions(Title: "章节目录", Bookmark: "ChapterScope", LastHeadingLevel: 3)
    {
        ParagraphStyles = [new("研究结论", 2)]
    });
```

## Word 版本审阅与三方合并

`CompareVersions(original, revised)` 返回两份冻结版本、可定位的差异以及独立的审阅文档。能对齐的正文和单元格可生成原生文字、字符格式和段落格式修订，也可识别文字与字符格式一致的相邻段落拆分及合并。对齐的普通表格可以生成行插入与删除修订。DOCX 和 JWORK 保存段落标记与被删除的行，正文显示最终版本。拒绝修订可恢复原段落边界、表格行和单元格内容。涉及分节、跨段复杂对象及表格网格的变更可在差异列表和源版本中查看。关系明确的原生 Word 版本可依据原有段落标识对齐。 [Word 段落标识](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-docx/a0e7d2e2-2246-44c6-96e8-1cf009823615) · [WordprocessingML 段落标记修订](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/1d66ba8a-1eeb-4cff-ab8a-eaa79113cc89)

```csharp
var comparison = WordSdk.CompareVersions(original, current);
await using var review = comparison.Review.Open();

var plan = WordSdk.PrepareVersionMerge(original, current, incoming);
var decisions = plan.Conflicts.ToDictionary(conflict => conflict.Id, _ => WordReviewDecision.KeepBoth);
var result = plan.Resolve(decisions);
await using var merged = result.Merged.Open();
// result.RetainedVersions 包含两份原始审阅稿的快照，可分别打开和保存。
```

三方合并用共同原稿合并不冲突的正文、直接格式、表格与批注。已有的受支持修订保留审阅作者与时间，批注会重新定位，位置不明确时保留为待核对状态。冲突带有原稿、本方和另一版的段落或单元格位置。 `KeepCurrent` 采用本方，`UseIncoming` 采用另一版，`KeepBoth` 采用本方并在结果中附上两份可独立打开的审阅稿。所有结果都以新会话打开，原文件可继续独立编辑。复杂域、跨段关系及版式变化可能需要整处选择。 [NativeAOT SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordVersionReviewExample.cs)

## Word 文献与参考文献表

`GetBibliographySources` 读取文档内的原生来源库。用 `SetBibliographySourceAsync` 按标识新增或更新来源，并在同一事务刷新已有引文和文献表。个人作者、机构作者、出版信息和文献网址随来源保存。可在任意受支持的正文或单元格位置复用来源，`WordCitationSource` 可携带页码、卷号、前后缀和省略项。组合引文按传入顺序写入多个来源标识。 [Word 文献来源和字段](https://learn.microsoft.com/en-us/office/vba/word/concepts/working-with-word/working-with-bibliographies) · [CITATION 域开关](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/70651763-1bd2-4fa2-ae94-420b4a980998)

`SetBibliographyStyleAsync` 选择 APA 第 6 版或 IEEE。内置计算覆盖书籍、期刊、网页、报告和会议论文的常用英文格式。未知样式的标识、来源 XML 和现有结果会随 DOCX、JWORK 保留。锁定域、当前格式无法计算的来源或未知域选项沿用已有结果。Microsoft Word 可以通过原生来源部件和域重新生成结果。 [BIBLIOGRAPHY 域开关](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/1aed887d-2615-4119-b901-ce3ec798cccf)

```csharp
var source = new WordBibliographySource("Chen2025", "Page layout in practice")
{
    Authors = [new("Chen", "Wei")],
    Metadata = ImmutableDictionary<string, string>.Empty.Add("Year", "2025").Add("Publisher", "North Press")
};
await WordSdk.SetBibliographySourceAsync(session, source);
await WordSdk.SetCitationAsync(session, new(paragraphId, utf16Offset), [new(source.Tag) { Pages = "22–25" }]);
await WordSdk.InsertBibliographyAsync(session, bibliographyAnchorId, "参考文献");
```

`InsertBibliographyAsync` 默认列出当前文档的来源库，可以用 `tags` 指定来源。引文和参考文献表分别保存为 `CITATION` 和 `BIBLIOGRAPHY`，兼容的源 DOCX 可在原包更新文献库及已存在的字段。 [NativeAOT SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordBibliographyExample.cs)

## Word 索引与引文目录

`WordSdk.SetIndexEntry` 在段落或表格单元格的 UTF-16 位置写入隐藏的 `XE` 标记。它支持主项、多级子项、参见文字以及基于书签的页码范围。`SetAuthorityCitation` 写入 `TA` 标记，支持长引文、简称和 16 个类别。省略长引文与类别时，可以沿用同一简称对应的长引文及其类别。`GetDirectoryMarks` 返回可定位的标记。传入已有标记 ID 可更新标记，也可用 `RemoveDirectoryMark` 删除标记。

`InsertDirectoryAsync` 在指定正文段落之后插入原生 `INDEX` 或按类别拆分的 `TOA` 域。`UpdateFieldsAsync` 根据当前分页重新排序、合并同页重复项，并生成可跳回正文的页码链接。范围链接指向原书签。DOCX 和 JWORK 保存标记及可见缓存。打印和 PDF 输出可见结果，Microsoft Word 可以根据保存的标记重新生成目录。符合条件的源 DOCX 可以原包插入或更新目录及标记。跨段结果可增减行，原包保留连续分节及多栏索引、目录样式、共享段落中的正文和自动目录内容控件。锁定域和未知开关保留原缓存。结果含复杂对象或修订时，更新会保留该范围。转换到其他格式的外框差异可在兼容性预览中查看。 [Word 索引域](https://support.microsoft.com/en-us/word/field-codes-index-field) · [Word 引文目录域](https://support.microsoft.com/en-us/word/field-codes-toa-table-of-authorities)

```csharp
var position = new TextRangePoint(sourceParagraphId, utf16Offset);
WordSdk.SetIndexEntry(session, position, new WordIndexEntry("农业", "储藏", "StoragePages"));
WordSdk.SetAuthorityCitation(session, position, new WordAuthorityCitation("Example", "Example v. North, 12 Rep. 43", 1));
await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.Index, directoryAnchorId);
await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.TableOfAuthorities, directoryAnchorId);
```

桌面「引用 → 目录」提供相同的标记、定位、移除和插入操作。正文换页或调整书签后，可通过窗格的更新按钮刷新页码。 [NativeAOT SDK 示例](../samples/Jalium.Works.Sdk.Headless/WordDirectoriesExample.cs)

## Word 题注和交叉引用

`WordSdk.GetCaptionObjects` 返回可添加题注的正文图片和表格。`InsertCaptionAsync` 添加原生 SEQ 域和书签，图与表独立计数。`InsertCrossReferenceAsync` 在正文 UTF-16 偏移处插入带链接的 REF 或 PAGEREF，可选择标签和编号、完整题注或固定版式页码。`MoveCaptionedObjectAsync` 在同一事务移动对象和题注并更新引用。移除题注后可通过 `GetReferenceIssues` 得到发生错误的段落、域标识和文字范围。[原生往返示例](../samples/Jalium.Works.Sdk.Headless/WordCaptionsExample.cs)

`WordSdk.GetHeadingReferenceTargets(session)` 列出可引用的正文标题及其级别和自动编号。调用 `await WordSdk.InsertHeadingReferenceAsync(session, paragraphId, offset, headingId, WordHeadingReferenceKind.Text)` 可插入标题文字引用。使用 `Number` 引用已有自动编号的标题，使用 `Page` 引用标题所在的固定版式页码。DOCX 保存可更新的原生 `REF`、`REF \n` 和 `PAGEREF` 域及对应书签。标题文字和编号在编辑时随文档修订更新，章节移动和 `UpdateFieldsAsync` 按固定页面更新页码。删除目标后，`GetReferenceIssues` 可定位受影响的引用。[标题引用回归用例](../tests/Jalium.Works.Tests/WordHeadingReferenceTests.cs)

## Word 邮件合并

`ReadMailMergeSourceAsync` 读取 CSV、TSV 或 XLSX 的收件人数据，`BindMailMergeSource` 将数据快照写入模板修订。`InsertMailMergeField` 插入 `MERGEFIELD` 或可选的原生 `IF` 条件域。`PreviewMailMerge` 按原始数据行返回可分页的单条结果，`ExportMailMergeAsync` 使用同一规则按组生成独立 DOCX，并返回每个错误行的详情。预览和生成支持正文、4×6 英寸单张标签和 #10 信封尺寸。[合并示例](../samples/Jalium.Works.Sdk.Headless/WordMailMergeExample.cs)

## Word 标签与信封

`CreateAddressLabels` 按行从左到右放置不同地址，`CreateRepeatedAddressLabels` 在多个位置复用同一地址。首页起始标签从 1 编号，后续各页从第一枚开始。`CreateLabelCalibration` 为纸型上的所有位置生成一页编号样张。信封通过 `CreateEnvelopes` 生成，每封可在独立的区域放置寄件与收件地址。 [Avery 5160 纸型尺寸](https://www.avery.com/templates/5160)

`WordLabelStock` 和 `WordEnvelopeStock` 以磅描述纸幅、区域及节距。`WordMailingOffset` 的正值向右或向下平移，`MailingPoints` 可将毫米换算成磅。布局会检查纸幅、地址区交叠及文字溢出。单次最多处理 1,000 条地址，一张标签纸最多 256 个位置。`GetMailingAddresses` 将 `ReadMailMergeSourceAsync` 读取的所选列按指定顺序组合为地址行，并保留数据源行号。

`WordMailingDocument` 返回可编辑文档、页数和每个地址的可印区域及段落标识。将 `Document` 传给 `WordSdk.FromDocument` 后，可保存为 DOCX 和 JWORK，也可用常规分页预览及打印接口。标签与信封地址保存为按页定位的表格。嵌入时可通过 `WordEditor.MailingOpenRequested` 接收生成结果，并在宿主中打开。 [标签与信封示例](../samples/Jalium.Works.Sdk.Headless/WordMailingExample.cs)

## Word 章节

`WordSdk.GetChapters` 按修订返回标题标识、父标题、标题级别和正文范围。`MoveChapterAsync` 将一个章节移到同级章节之前或之后，原有段落及其脚注、表格、图片和书签一起移动。`SetChapterLevelAsync` 调整选中章节及子标题，级别范围为 1–9。桌面折叠属于视图状态，编辑可见正文时保留隐藏章节。[章节示例](../samples/Jalium.Works.Sdk.Headless/WordChaptersExample.cs)

## Word 批注

`WordSdk.GetCommentThreads` 读取批注线程、带作者与时间的回复、提及、解决历史和锚点状态。通过 `AddComment`、`ReplyToComment`、`SetCommentResolved` 和 `ReanchorComment` 更新。`AddComment` 和 `ReanchorComment` 可接受两个按正文顺序排列的 `TextRangePoint`。每个端点以段落 ID 和段内 UTF-16 偏移量标识，范围可跨正文段落和表格单元格。`LocateCommentAsync` 返回起点页码、页标和纵坐标，`EndLocation` 提供终点的分页位置。删改使原位置无法确定时，线程会保留原文与锚点状态，可通过 `ReanchorComment` 重新定位。[批注示例](../samples/Jalium.Works.Sdk.Headless/WordCommentsExample.cs)

## 演示固定页面

同一个演示会话会在 PDF、PNG 和固定页面布局之间复用未变更的幻灯片绘制内容。变更对象、图片资源或幻灯片尺寸会重录对应场景。重排、隐藏、背景或备注的变化会使用当前快照应用到输出。可调用 `PowerPointSdk.GetPageRenderStatistics(session)` 读取会话的绘制计数和缓存大小。通过[渲染缓存接口](#渲染缓存)可调整容量、查看失效原因或释放已记录的场景。

矩形、椭圆、线条、受支持的 SVG 和常规 RGB 图片可由 .NET 绘制路径生成标准 PDF 和 PNG。PNG 导出按整页像素网格分块。裁剪边界落在像素边缘时，裁剪图与相同 DPI 的整页图逐像素一致。

Windows 上，符合条件的文本框也可用托管路径导出 PDF 和 PNG，包含普通和富文本、换行、项目符号、下划线和旋转，并与形状、JPEG 及带透明通道的 PNG 共用绘制顺序。PDF 内嵌许可允许的静态 TrueType 字体，并保留文字搜索所需的字符映射。

Linux 上，系统字体目录和受控静态字体目录可用于托管 PowerPoint PDF 和 PNG。已验证文字、形状及图片的混排。Excel 和 PowerPoint 的托管固定页面可复用 Word 的复杂文字整形，已验证带附标的阿拉伯文可搜索 PDF 和分块 PNG。SDK 会在同一文档修订的 PDF 与 PNG 输出之间复用已验证的幻灯片绘制数据。

## 演示放映控件

`PowerPointEditor.StartSlideShow()` 从当前页开启全屏放映，`StartSlideShowInWindow()` 开启可调整大小的观众窗口。嵌入时请将编辑器放在 Jalium 窗口中。单窗放映用 `F11` 切换模式，全屏时把鼠标移至底边或按 `F2` 显示控制条。方向键、空格、Page Up、Page Down、Home 和 End 用于播放或导航，`Esc` 结束放映。

`Ctrl+L` 启用激光笔，`Ctrl+P` 切换画笔，`Ctrl+E` 使用橡皮擦，`Ctrl+A` 恢复指针。`Ctrl+Z` 撤销本页最后一笔，`E` 清除本页墨迹。`B` 和 `W` 分别切换黑屏和白屏，遮屏时幻灯片动画及自动推进暂停。放映墨迹以幻灯片坐标保留至本次放映结束，跟随画面缩放和切换。 [放映快捷键参考](https://support.microsoft.com/en-us/accessibility/powerpoint/use-keyboard-shortcuts-to-deliver-powerpoint-presentations)

`SlidePlayer` 的 `PART_ShowControls` 承载观众窗口控制条，`SlidePlayer` 与 `SlidePresenter` 的 `PART_ShowMarkup` 可使用 `SlideShowMarkupLayer` 处理笔迹。可从模板设置 `InkBrush` 和 `LaserBrush`。演讲者视图打开独立观众窗口，两窗共享放映进度和标注。讲稿备注、下一页、缩略图和计时保留在演讲者窗口。

图形、图片和表格可通过 `SlideObject.ClickAction` 保存原生 PPTX 点击动作。使用 `SlideActionKind.Slide` 和幻灯片 ID 建立稳定的内部链接，或使用播放顺序、上次访问页及结束放映动作。放映时，用户可主动打开 HTTP、HTTPS 和 mailto 外部链接。顺序翻页跳过隐藏页，直接链接仍可访问指定隐藏页。

`PowerPointSdk.SetCustomShows` 一次提交具名路线及默认放映的 ID。每条 `PresentationCustomShow` 使用稳定的幻灯片 ID，可调整顺序和重复加入同一页。`GetSlideShowOrder` 返回所选或默认路线的可播放页。`PowerPointEditor.StartCustomSlideShow` 从路线首个可见页开始，可启用演讲者视图。对象通过 `SlideActionKind.CustomShow` 和 `TargetCustomShowId` 跳入路线。`ReturnToCaller` 会在路线结束时恢复发起位置。PPTX 和 JWORK 保存路线与跳转动作，ODP 保存路线及默认选择。 [自定义放映示例](../samples/Jalium.Works.Sdk.Headless/SlideCustomShowsExample.cs)

`Slide.Transition` 保存进入该页的效果、方向和时长，以及离开该页的单击与自动推进规则。使用 `SetSlides` 对稳定幻灯片 ID 提交变更。PPTX 与 JWORK 保留切换参数，Windows 演讲者和观众窗口共用一条放映时间线。

## 演示缩放导航

PowerPoint 编辑器的「缩放导航」可在当前页插入幻灯片缩放、节缩放或节缩放摘要。选中已有缩放对象可调整目标和返回方式、刷新缩略图，或换用 PNG、JPEG 封面。摘要的各张卡片可分别设置。

`PowerPointSdk.InsertZoomAsync` 以稳定的幻灯片或节 ID 生成可点击的缩略图。`InsertSummaryZoomAsync` 按传入的节顺序排成一组卡片。`UpdateZoomAsync` 更新设置，传入 `refreshCover: true` 可重新生成缩略图。异步操作以固定修订读取内容，并将对象和图片资产一起提交，可一步撤销。

`SlideZoom.ReturnToParent` 使放映从目标路线返回发起位置。节放映从第一个可见页开始，直接指向指定页的缩放可访问隐藏页。`TransitionMilliseconds` 指定从缩略图位置展开和收回的时长，`0` 直接切换，省略时沿用目标页切换。桌面降低动态效果时直接导航到目标。

PPTX 与 JWORK 保存缩放目标、封面、返回和过渡设置。ODP 写入图片及可用目标的普通页链接，保存预览列出过渡和返回设置的损失。 [缩放导航 SDK 示例](../samples/Jalium.Works.Sdk.Headless/SlideZoomExample.cs)

## 演示图表

`SlideChart` 保存分类、数值系列、系列颜色、标题、数据标签和图例，支持柱形、条形、折线、面积、饼和环。前四种图形支持堆积与百分比堆积。`PowerPointSdk.GetChart` 读取指定修订，`SetChart` 原子更新已有图表并支持撤销。新图表可用含 `SlideChart` 的幻灯片对象加入 `SetSlides`。普通图表在 PPTX 中保存可编辑的内嵌 XLSX 和同步的图表缓存。

### 链接工作簿图表

`PowerPointSdk.LinkChartWorkbookAsync` 接受调用方明确选定的 Excel 工作簿、工作表名称和矩形区域。首行给出系列名称，首列给出类别，其余列给出系列数据。`RefreshChartWorkbookAsync` 接受调用方选定的工作簿并复用已有直接引用。选择布局相同的文件即可替换来源。读取通过会话的 `SourceAccess` 策略核准，刷新从既定修订开始并在提交前复核该修订。刷新失败时继续使用已保存的数据。

图表的 `WorkbookLink` 包含源关系、引用及 `RefreshedAt`。没有可用时间戳时可显示文件内缓存的状态。`CanRefresh` 表示源引用可以解析为单元格区域。刷新读取直接引用的一行或一列，复杂表达式等来源可以通过重新绑定区域替换。预览、放映和固定版式输出均使用同一份图表快照。`EmbedChartWorkbook` 保留数据并移除链接，绑定、刷新和嵌入均可撤销。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/LinkedChartWorkbookExample.cs)

PPTX 保存 `c:externalData` 关系、系列引用和图表缓存，JWORK 保存同一份链接和数据模型。可定位的原包图表以相同关系和引用刷新时，保存只更新缓存与更新时间，原生样式和扩展继续随包保留。其他变更在保存预检中报告兼容差异。 [Open XML 图表数据关系](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.charts.externaldata?view=openxml-3.0.1)

## Word 表格

Windows 默认 `WordEditor` 模板以 `WordTextCanvas` 作为 `PART_Text`，以 `WordTables` 作为 `PART_Tables`。正文根据锚点和单元格所属关系绘制表格，复用固定版式导出的列宽计算、底纹及格内排版规则。单击选择单元格，双击或按 F2 就地编辑。正文编辑层由 `PART_CellEditorLayer` 和 `PART_CellEditor` 两个可替换模板部件提供。

在正文单元格中按 Enter 新建段落，按 Ctrl+Enter 提交，按 Esc 取消。Tab 和 Shift+Tab 提交并移到同表中的相邻单元格。按住 Ctrl 单击可打开表格窗格。提交或离开编辑框时校验最新文档修订。同一单元格发生并发修改时可保留草稿。宿主在保存或导出前调用 `TryCommitPendingInput` 检查提交结果。

`WordSdk.GetTable` 读取指定修订的表格。用 `MergeTableCells` 合并矩形选区，`SplitTableCell` 取消合并。合并会按行把有内容的单元格追加到左上角，保留段落标识。拆分后内容仍位于左上角。`SetTableCellText` 也接受合并区域内的地址，编辑会定位到拥有正文的首格。

`WordSdk.SetTableCellParagraphs` 在单个事务中提交合并首格或普通单元格的富文本段落，包括字符格式和段落元数据。修改已有段落时保留其标识可维持锚点关系。现有会话校验适用于正文和 SDK，追踪修订时段落拆分与合并受当前模型限制。 [富文本单元格与 DOCX 往返用例](../tests/Jalium.Works.Tests/WordTableRichEditingTests.cs)

行列可通过 `InsertTableRow`、`DeleteTableRow`、`InsertTableColumn` 和 `DeleteTableColumn` 增删。插入合并区域内部会扩展该区域。首行或首列删除后，只要合并格仍有位置，内容与标识就会随它移到新的首格。`SetTableColumnWidth` 以磅设置列宽。以上编辑支持指定预期修订和撤销。Windows 默认表格窗格通过可替换的 JALXAML 模板提供相同操作。

DOCX 使用 `gridSpan` 和 `vMerge` 保存矩形区域。JWORK 保留结构与标识。固定版式输出将同一合并格的文字顺序续排，PDF 和 PNG 省去合并区域内部的横线。带标签 PDF 使用一个单元格元素记录行列跨度。 [WordprocessingML 纵向合并](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.verticalmerge?view=openxml-3.0.1) · [合并、分页及 DOCX 回归用例](../tests/Jalium.Works.Tests/WordTableMergeTests.cs)

`SetTableLayout` 传入 `TextTableLayout.AutoFit` 按内容计算列宽。传入 `new TextTablePreferredWidth(TextTableWidthUnit.Percent, 100)` 可铺满可用栏宽。文字、编号、图片、公式、合并跨度和内边距均参与度量。改变内容后会重新计算自动列宽，分栏文档以当前节最窄的正文栏为上限。`GetTableColumnWidthsAsync` 读取指定修订的实际列宽，也可传入容器宽度。切换为 `Fixed` 会定格当前列宽。手动应用某列宽度会切换到固定模式并保留其他列的当前宽度。 [Word 自动调整模式](https://learn.microsoft.com/en-us/office/vba/api/word.wdautofitbehavior)

桌面表格窗格提供「固定」「按内容」「铺满栏宽」。DOCX 通过 `tblLayout`、`tblW` 和 `tcW` 保存布局模式和首选宽度。SDK 和 JWORK 保留原始网格列与可选的磅或百分比首选宽度。应用新的布局模式时，会按当前网格和内容重建宽度设置。 [表格首选宽度](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablewidth?view=openxml-3.0.1) · [单元格首选宽度](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablecellwidth?view=openxml-3.0.1) · [列宽回归用例](../tests/Jalium.Works.Tests/WordTableSizingTests.cs)

`InsertNestedTable` 在指定单元格内创建表格，返回表格标识和编辑结果。`afterParagraphId` 可指定该单元格内的段落，留空时插在首段之前。`GetNestedTables` 按内容顺序返回选中单元格的直属子表格，合并区域内的地址定位到首格。`TextDocument.Tables` 包含所有层级。子表格的 `ParentCellId` 指向所属单元格，`AfterParagraphId` 在该单元格内解析。模型支持包括正文表格在内的 32 层。 [WordprocessingML 单元格](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablecell?view=openxml-3.0.1) · [嵌套表格回归用例](../tests/Jalium.Works.Tests/WordNestedTableTests.cs)

合并单元格时，子表格与原内容一起迁移到首格。删除包含子表格的单元格，或调用 `DeleteTable` 删除父表格，会删除相应的子表格，可一次撤销。桌面窗格的「插入子表格」在选中单元格末段后创建表格，选择已有子表格后可返回其所属单元格。DOCX 将表格写入原生 `w:tc` 内，JWORK 保存层级和标识。

固定页面将子表格限制在父单元格的内容宽度内。`GetTableColumnWidthsAsync` 默认按此宽度计算。子表格行可跨页，图片、脚注和文字随内容续排。各层子表格的重复表头会在新页保留视觉样式，同页续栏沿用表身。搜索与带标签 PDF 使用原始表头。带标签导出对各层表格应用连续表头要求。复制到电子表格时，子表格文字和图片按顺序归入所属目标单元格，预览给出转换提示。

`SetTableHeaderRows` 设置从第一行起要在续页重复的行数，`0` 关闭重复。`SetTableRowKeepTogether` 使用从零起算的闭区间设置行分页，适用于外层表格及各层子表。`true` 尽量在同一栏或页内排下整行。超出整栏或整页高度的行从下一可用区域顶部开始续排。`false` 允许从当前栏或页的剩余空间开始续排。`null` 继承表格样式的 `cantSplit`，默认允许跨页。纵向合并跨过所选表头边界时，固定版式会在续页一起绘制与表头相连的行。DOCX 和 JWORK 保留原先标记的行数。整组表头与表身无法同时排下时，优先续排表身和对应脚注。PDF 续页表头以轮廓绘制，文字搜索及结构标签采用原始内容。 [WordprocessingML 表头](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tableheader?view=openxml-3.0.1) · [WordprocessingML 行分页](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.cantsplit?view=openxml-3.0.1)

首级表格的「布局」提供「与下一行同页」和「行前分页」。SDK 的 `SetTableRowKeepWithNext` 和 `SetTableRowPageBreakBefore` 将规则写入所选行的首单元格首段，`GetTableRowPagination` 读取继承后的规则。行前分页优先于连续行的同页设置，超出一页的连续行组从新栏或新页开始续排。DOCX 与 JWORK 保留原生段落属性，页面视图、PDF、PNG 和打印预览使用同一结果。 [WordprocessingML 与下段同页](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.keepnext?view=openxml-3.0.1)

`SetTableDefaultCellMargins` 设置整张表的默认内边距，`SetTableCellMargins` 设置选区内的内边距，单位为磅。四边各自读取单元格设置、DOCX 行级默认值、表格默认值，最后使用 5 磅。`null` 继承，`0` 表示零边距。`SetTableCellVerticalAlignment` 支持靠上、居中和靠下。合并区域中的地址定位到首格。DOCX 和 JWORK 保存这些属性，固定页面预览、PDF 和 PNG 使用相同的分页设置。桌面表格窗格在「布局」中提供表头、行跨页、对齐和选区内边距。 [WordprocessingML 单元格边距](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablecellmargindefault?view=openxml-3.0.1) · [分页和导出回归用例](../tests/Jalium.Works.Tests/WordTablePaginationTests.cs)

### Word 浮动表格

`WordSdk.GetTableFloatingPosition` 读取指定修订的定位。给 `SetTableFloatingPosition` 传入 `TextTableFloatingPosition` 后，正文按表格外框与四边间距环绕。传入 `null` 可还原为嵌入正文，修改可撤销。

```csharp
WordSdk.SetTableFloatingPosition(word, tableId, new TextTableFloatingPosition(
    Horizontal: TextTablePositionReference.Margin,
    Vertical: TextTablePositionReference.Text,
    HorizontalAlignment: TextTablePositionAlignment.End,
    DistanceLeft: 8,
    DistanceTop: 4,
    DistanceBottom: 4,
    AllowOverlap: false));
```

水平基准可用正文栏、页边距或页面，垂直基准可用锚点段落、页边距或页面。偏移和间距以磅为单位。省略 `AnchorParagraphId` 时从表格在正文中的位置取后续普通段落作为锚点。移动锚点段落时，表格随之换页并重新布局。同页的较早段落和栏也按最终浮动位置排版。DOCX 以原生 `w:tblpPr` 和 `w:tblOverlap` 保存，JWORK 保留编辑模型。页面视图、打印、PDF 和 PNG 共用环绕与分页。连续编辑按正文顺序显示表格。转存 ODT 或 RTF 时将表格放入正文流，并在保存预览中列出浮动定位差异。 [WordprocessingML 表格定位](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tablepositionproperties?view=openxml-3.0.1) · [WordprocessingML 表格重叠](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.wordprocessing.tableoverlap?view=openxml-3.0.1)

### 命名样式与底纹

`GetTableStyles` 读取文档的样式表。`SetTableStyle` 定义或更新 `TextTableStyle`，可通过 `BasedOn` 继承基样式，按整表、带状行列、首末行列和四角指定底纹及文字格式。`ApplyTableStyle` 将命名样式应用到表格。`ApplyTableStylePreset` 可在一次可撤销的编辑中定义并应用林青、海蓝或暖岩。

```csharp
WordSdk.ApplyTableStylePreset(word, tableId, WordTableStylePreset.Harbor);
WordSdk.SetTableLook(word, tableId, TextTableLook.FirstRow | TextTableLook.LastRow | TextTableLook.BandedRows);
WordSdk.SetTableBandSizes(word, tableId, rows: 2, columns: null);
WordSdk.SetTableCellShading(word, tableId, new(new(1, 1), new(2, 2)), "#E6EFF6");
```

`SetTableBandSizes` 采用与 Word 兼容的 0 至 3。正数表示每组包含的行数或列数，`0` 关闭该方向的交替底纹，`null` 沿用样式带宽。单元格地址从零开始，选区包含两端。`SetTableShading` 设置整表背景，`SetTableCellShading` 设置选区内的直接底纹，`null` 恢复继承，`"auto"` 清除填充。`InspectTableCellStyle` 返回单元格的实际底纹及继承的文字格式。单元格直接底纹和直接文字格式优先于样式。

桌面表格窗格的「样式」提供预设和行列开关。固定页面和复制表格沿用解析后的底纹与文字格式。DOCX 和 JWORK 往返保留受支持的样式。图案底纹会触发兼容告知，带有显式 RGB 后备色的主题底纹按该颜色读取。 [Word 的行带宽规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/77519f5b-08b3-4547-9f5d-0c4d87854220) · [样式与导出回归用例](../tests/Jalium.Works.Tests/WordTableStyleTests.cs)

### 表格边框

`SetTableBorders` 设置整表边框，`SetTableRowBorders` 设置指定行的边框例外。样式通过 `TextTableStyleFormat.TableBorders` 定义整表边框，通过条件样式的 `CellBorders` 定义首末行列和带状区域的边框。`SetTableCellBorders` 把选区边框写入单元格。选区会包含与之相交的合并格，首末行条件与重复表头的设置各自生效。

```csharp
var rule = new TextTableBorder(TextTableBorderStyle.Double, Size: 12, Color: "#23776C");
WordSdk.SetTableCellBorders(word, tableId, new(new(0, 0), new(0, 3)), TextTableBorderEdges.Bottom, rule);
var visible = WordSdk.InspectTableCellBorders(word, tableId, new(0, 0));
```

线宽 `Size` 以八分之一磅计，范围为 2 至 96。双线和三线按单条线的宽度设置。`null` 移除直接声明并恢复继承，`TextTableBorder.Nil` 明确抑制共享边，`TextTableBorder.None` 保留相邻边的参与。检查接口按零起算的网格边界返回可见线段，`End` 为排他端点。表格窗格的「边框」可以指定线型、线宽及 RGB 颜色，对选区应用外侧、内部、单侧或对角线。

DOCX 和 JWORK 保存表格、行级例外、单元格及条件样式的边框。对于零格距表格，正文、固定版式和续页表头使用相同的共享边规则。主题色、非零格距和特殊的边框效果仍有兼容差异。 [Word 共享边规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/7c791c5d-44c3-4fe8-abdd-8f136761bb93) · [边框回归用例](../tests/Jalium.Works.Tests/WordTableBorderTests.cs)

### 表格排序

`WordSdk.SortTable` 按 1 至 3 个条件排序，条件包括列、文本或数值或日期，以及升序或降序。列索引与 `FirstRow`、`LastRow` 从零开始，行范围包含两端。省略行范围时处理整表。省略 `HeaderRows` 时保留已有的重复表头，显式设置为 `0` 可将首行内容纳入排序。

```csharp
var sort = new WordTableSortOptions(
[
    new(1),
    new(2, WordTableSortType.Number, SortDirection.Descending),
    new(3, WordTableSortType.Date)
], HeaderRows: 1, CultureName: "zh-CN");
WordSdk.SortTable(word, tableId, sort);
```

相同排序值保持原有次序，每级条件的空白或无法解析的键留在末尾。语言参数控制文本比较和数值、日期解析，省略时使用当前区域设置。`MatchCase` 控制文本大小写。纵向合并相连的行以一组移动，并取组内第一行的排序键。选区边界需要包含完整的合并行。段落、书签、批注、表格边框以及嵌套表随其记录移动。

桌面「排序」面板可选择整表或所选行、保留表头及排序语言。启用保留表头时，已有重复表头保持原位，普通表格保留第一行。排序是一次可撤销编辑，DOCX、JWORK 和导出共享排序后的行序。 [Microsoft Word 表格排序](https://support.microsoft.com/en-us/word/sort-the-contents-of-a-table) · [排序与往返回归用例](../tests/Jalium.Works.Tests/WordTableSortTests.cs)

### 表格公式域

`WordSdk.SetTableFormula` 在空单元格或仅含一个可编辑公式的单元格中写入原生 `=` 域。SDK 的单元格位置从零开始，公式中的 `A1` 与 `R1C1` 均从 1 开始。选择合并范围内的任一坐标时，操作应用于左上单元格。桌面表格窗格的「公式」提供相同操作及上方、左侧求和快捷项。

```csharp
var target = new CellAddress(5, 2);
WordSdk.SetTableFormula(word, tableId, target, "=SUM(C2:C5)", "#,##0.00");
var formulas = WordSdk.GetTableFormulas(word, tableId);
WordSdk.UpdateTableFormulas(word);
WordSdk.RemoveTableFormula(word, tableId, target);
```

可使用算术和比较、`SUM`、`AVERAGE`、`COUNT`、`IF`、`ROUND` 等函数，引用 A1 或绝对 R1C1 单元格、区域、书签或其他带书签的表格。方向参数从相邻单元格开始读取连续数值。显式区域可跨过空格和文字，合并单元格在同一区域内只计一次。其他公式引用数字格式化后的单元格值。小数和参数分隔符按文档语言解析，也可使用小数点和逗号。

数据编辑、排序和公式重算作为同一事务提交。`UpdateTableFormulas` 更新活动文档中的公式，编辑器的「更新域」也会刷新这些公式。`RemoveTableFormula` 留下当前的结果文字。DOCX 与 JWORK 分别保存原生代码和显示缓存，导出使用显示结果。锁定域、带嵌套指令的域及高级格式保留原始代码与结果。 [Word 公式与引用](https://support.microsoft.com/en-us/word/use-a-formula-in-a-word-table) · [表格公式回归用例](../tests/Jalium.Works.Tests/WordTableFormulaTests.cs)

## 跨应用粘贴

`WordSdk.CopyTable(word, tableId)` 复制正文表格。用 `ExcelSdk.PreviewPasteTable(excel, sheetId, address, table)` 查看目标范围、将覆盖的单元格和样式差异，再调用 `ExcelSdk.PasteTable`。文字以字面量写入，前导零和以 `=` 开头的文字照常保留。矩形合并、PNG/JPEG 图片、裁剪、旋转和替代文字可随 XLSX 保存。保留源格式时使用支持的字色、填充、粗斜体和对齐。匹配目标格式时沿用目标单元格样式。列宽两种方式均沿用目标工作表。

`PowerPointSdk.CopyTable(deck, slideId, objectId, revision)` 复制指定修订的整张幻灯片表格，可复制组内选中的表格。`WorksClipboard.EncodeTable` 和 `DecodeTable` 在进程或会话间传输文字、合并、单元格样式与混排字符样式。Excel 的 `KeepSource` 保留支持的底色、对齐、字体、字号、旋转、边框和字符样式，`MatchDestination` 沿用目标单元格样式。粘贴预览会报告行高、原稿排版及边框线宽等转换，确认后按同一目标修订一次提交，可一步撤销。

`ExcelSdk.CopyTable(workbook, sheetId, selection, visibleOnly: true, revision: revision)` 将单个矩形选区转换为跨应用表格。默认略过筛选掉的行和手动隐藏的行列。传入 `visibleOnly: false` 包含隐藏内容。表格使用实际列宽，保留完整合并区域和受支持的混排字符样式，主题色按原工作簿解析。公式按显示结果复制，并在预览中提示。需要保留公式和条件格式的工作表间复制可使用 `ExcelSdk.CopyCells`。

向演示文稿粘贴时，先调用 `PowerPointSdk.PreviewPasteTable(deck, slideId, table, revision)` 查看提示。确认后调用 `PowerPointSdk.PasteTable(deck, preview, WorksPasteFormatting.KeepSource, acceptChanges: true, position: (400, 260))`。可选的 `position` 指定表格中心相对页面左上角的坐标，单位为磅。省略时居中放置，超过页边界时会调整位置。

演示文稿复制的表格在通用网格之外，用可选的 `WorksTableClipboard.Presentation` 保存原始表格、外框尺寸、旋转角度和替代文字。`KeepSource` 保留行高、列宽、内边距、边框线宽、混排段落和图片项目符号。旋转后超出目标页时，表格、字体和边框一起等比缩小。`MatchDestination` 保留合并和行列结构，采用默认表格样式。表格和随附图片一次提交，可一步撤销。

来自 Word、Excel 或旧版本的通用表格按列宽比例排版，并重新计算行高。单元格图片作为独立对象放在表格下方。原稿图片资源超过 64 个或合计超过 8 MiB，或带原稿格式的编码超过 24 MiB 时，剪贴板会改用通用表格，并在粘贴预览中提示 `SLIDE-TABLE-CAPACITY`。通用数据仍须满足容量限制。 [演示表格往返测试](../tests/Jalium.Works.Tests/PresentationTableClipboardTests.cs)

存在转换提示或内容覆盖时，调用方在用户确认后传入 `acceptChanges: true`。预览绑定目标修订，其他编辑使预览失效时可重新生成。提交后的表格、合并、图片与行高可一次撤销。

`WorksClipboard.EncodeTable` / `DecodeTable` 与 `EncodeChart` / `DecodeChart` 提供自包含的版本化数据。无窗口宿主可直接在会话间传递对象，也可使用 `TableText`、`TableHtml` 和 `ChartText` 提供通用剪贴板表示。桌面编辑器通过 Jalium 剪贴板和可替换模板的确认控件使用同一预览与提交逻辑。 [DOCX、XLSX 与 PPTX 回归用例](../tests/Jalium.Works.Tests/CrossApplicationClipboardTests.cs)

### 可编辑图表剪贴板

`ExcelSdk.CopyChart` 读取指定修订的计算结果。`WordSdk.CopyChart` 和 `PowerPointSdk.CopyChart` 复制当前图表数据、尺寸、系列颜色和替代文字。复制已链接的 Word 或 PowerPoint 图表会采用离线缓存，并提示粘贴后产生独立数据副本。

```csharp
var chart = ExcelSdk.CopyChart(excel, sheetId, chartId);
var preview = WordSdk.PreviewPasteChart(word, paragraphId, chart);
WordSdk.PasteChart(word, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
var copied = WordSdk.CopyChart(word, preview.FigureId);
var slidePreview = PowerPointSdk.PreviewPasteChart(deck, slideId, copied);
PowerPointSdk.PasteChart(deck, slidePreview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
var spreadsheetPreview = ExcelSdk.PreviewPasteChart(excel, sheetId, new CellAddress(4, 3),
    PowerPointSdk.CopyChart(deck, slideId, slidePreview.ObjectId));
ExcelSdk.PasteChart(excel, spreadsheetPreview, WorksPasteFormatting.KeepSource, acceptChanges: true);
```

Word 将图表锚定到正文段落，取所在节的栏宽和页高计算插入尺寸。PowerPoint 预览当前幻灯片中的对象尺寸和位置。粘贴预览绑定目标修订，包含尺寸调整、数据来源或样式转换提示。保留源格式会携带显式系列颜色，匹配目标格式会使用默认配色。整次操作可一次撤销。

Excel 在选中单元格处插入图表，并在工作簿末尾创建「图表数据」工作表。预览提供目标坐标、图表标识和数据表名称。图表面板的「源数据」可转到数值区域。系列引用新表中的类别、数值和名称，缺失值在图表上留空，以等号开头的标签也按文字保存。编辑数据单元格会更新图表，撤销一次可一起移除图表和数据表。XLSX 和 JWORK 均保留这些引用。现有 Transitional XLSX 的绘图部件可安全扩展时，原包保存会保留既有绘图及关系。

桌面可从工作表图表、Word 图形或 PowerPoint 工具栏选择「复制图表」，再通过「粘贴图表」或 Ctrl+V 打开实际图表预览。Word 的连续正文与分页编辑均可定位图表粘贴位置。受支持的柱形、条形、折线、面积、饼和环形图在 DOCX 与 PPTX 中保存为可编辑的原生图表，并写入缓存和内嵌工作簿。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/ChartClipboardExample.cs)

#### 保存内嵌图表的后续编辑

重开 DOCX 或 PPTX 后，继续用 `WordSdk.SetChart` 或 `PowerPointSdk.SetChart` 修改图表。原样保存过的 Works 图表支持修改类型、样式、类别和系列数量。保存会同时更新原图表部件和内嵌 XLSX，沿用图表身份、部件路径及宿主关系。

导入图表可在原样式下修改数据。可更新的数据区域由内嵌工作簿中的直接单元格引用确定，支持文本系列名、文本类别及数值系列。数值类别轴沿用原有标签和格式，系列数值可继续编辑。已有图表扩展、无关单元格、工作表和部件随原包保留。公式驱动、共享数据、无法安全扩展的结构或样式变更会通过 `DOC-PACKAGE-CHART` 或 `PPT-PACKAGE-CHART` 给出图表位置与另存提示。 [内嵌图表原包用例](../tests/Jalium.Works.Tests/EmbeddedOfficeChartTests.cs)

### 可编辑图形剪贴板

`WordSdk.CopyShape` 复制正文图形，`ExcelSdk.CopyShape` 复制工作表图形，`PowerPointSdk.CopyShapes` 复制同一图层的图形。三款 SDK 都使用 `WorksShapeClipboard`。源应用可用 `WorksClipboard.EncodeShape` 传输图形快照，有文字的形状还可用 `ShapeText` 提供纯文本剪贴板内容。

```csharp
var copied = WordSdk.CopyShape(word, figureId);
var transfer = WorksClipboard.DecodeShape(WorksClipboard.EncodeShape(copied));
var preview = ExcelSdk.PreviewPasteShape(workbook, sheetId, destinationCell, transfer);
if (!preview.RequiresConfirmation)
    ExcelSdk.PasteShape(workbook, preview, WorksPasteFormatting.KeepSource);
```

`PreviewPasteShape` 绑定修订与目标位置，`PasteShape` 在一次可撤销编辑中提交。普通矩形、椭圆、线条和文本框保留基本外观、文字及替代文字。可选择沿用源配色或匹配目标主题。Word 和 PowerPoint 可保留组合，Excel 在目标单元格附近插入可分别编辑的成员。斜切等超出工作表图形模型的变换会在预览阶段报告。调整尺寸、图形样式或连接关系时，预览提供相应说明，宿主可在用户确认后传入 `acceptChanges: true`。

桌面可在 Word 和 Excel 的图形面板选择「复制图形」，PowerPoint 在画布选中图形后使用 Ctrl+C。三款编辑器通过 Ctrl+V 打开带图形预览的确认对话框，Word 支持连续正文与分页编辑。图形可保存为 DOCX、XLSX 或 PPTX 的原生对象。源包的锚点、绘图或幻灯片可安全扩展时，追加图形可随原包保存。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/ShapeClipboardExample.cs)

### Excel 单元格复制粘贴

`ExcelSdk.CopyCells` 按指定修订捕获单元格输入、计算结果、直接样式、条件格式和完整合并区域。`WorksheetCellClipboard.Encode` / `Decode` 可将快照带到另一会话或进程。单次最多 20,000 个单元格。默认压缩筛选或隐藏的源行列，宿主可传入 `visibleOnly: false` 按物理位置复制。Windows 的 `Ctrl+C` 同时提供制表符文本、支持的 HTML 表格及 Works 单元格数据。

```csharp
var selection = new CellRange(new CellAddress(1, 1), new CellAddress(5, 3));
var copied = ExcelSdk.CopyCells(sourceSession, sourceSheetId, selection);
var preview = ExcelSdk.PreviewPasteCells(targetSession, targetSheetId, new CellAddress(3, 4), copied,
    new(WorksheetCellPasteMode.Values, Transpose: true, SkipBlanks: true, VisibleDestinationOnly: true));
ExcelSdk.PasteCells(targetSession, preview);
```

| 模式 | 写入行为 |
| --- | --- |
| `All` | 已捕获的原始输入、公式、样式、条件格式和合并布局 |
| `Values` | 计算结果，保留字符串、数字、布尔值、错误及目标单元格样式 |
| `Formulas` | 相对引用重定位后的公式与源常量，沿用目标单元格样式 |
| `Formats` | 直接样式、条件格式及合并布局，保留目标单元格输入 |

`Ctrl+V` 默认使用 `All` 并写入连续目标行列。用 `Ctrl+Alt+V` 或工具栏打开「选择性粘贴」。`VisibleDestinationOnly` 跳过隐藏的目标行列，指向所复制单元格的非限定全相对引用会跟随其可见落点。`SkipBlanks` 跳过无内容的单元格，返回空字符串的公式仍会复制。粘贴条件格式时，规则应用范围覆盖贴入区域，保留目标范围外的规则。目标锁定状态及公式隐藏属性按目标保留。

转置改变全相对引用的行列偏移。混合与绝对单元格引用保持原地址，区域引用按其端点类型转置。正常粘贴可重算完整的动态溢出数组。部分溢出区域、需转置的溢出数组及固定数组快照使用计算值。跨工作簿粘贴沿用原数字序列，公式使用目标工作簿的名称和表名解析。

预览绑定目标修订。`PasteCells` 将内容、合并及条件格式作为一次可撤销命令写入。目标锁定、数据验证和合并检查仍适用。仅粘贴格式时，如果新增合并会遮住目标输入，整次粘贴会返回 `MERGED_CELL_CONFLICT`。 [回归用例](../tests/Jalium.Works.Tests/WorksheetCellClipboardTests.cs) · [Excel 粘贴选项](https://support.microsoft.com/en-us/excel/paste-options?nochrome=true)

### Excel 移动与填充

在 Windows 桌面拖动选区边框可移动，按住 `Ctrl` 拖动可复制。用 `Ctrl+X` 剪切后，虚线轮廓标记来源，直到普通粘贴提交整次移动。剪切后可切换同一工作簿中的工作表。按 `Esc` 可取消剪切。移动前若目标已有内容或对象，编辑器会显示覆盖确认。同一进程中的另一个工作簿或窗口也可接收剪切区域。外部应用可从系统剪贴板读取复制快照。

```csharp
long revision = session.GetSnapshot().Revision;
var source = new CellRange(new CellAddress(1, 1), new CellAddress(2, 2));
var move = new MoveWorksheetRange(sourceSheetId, source, targetSheetId, new CellAddress(3, 7), Guid.NewGuid());
var preview = ExcelSdk.PreviewMoveCells(session, move, revision);
if (!preview.RequiresConfirmation)
    ExcelSdk.MoveCells(session, move, revision);
```

`MoveCells` 以一次事务移动源区域，包括重叠移动、直接样式、完整合并或数组、条件格式及备注。工作簿中对移动区域的相对与绝对引用均跟随目标，引用的 `$` 标记仍按原类型保存。移动到另一工作表时，留在源表的引用会加上源表名。数据验证范围留在原位置，规则公式随被移动的引用更新。区域不可切开合并或数组，结构化表格标题、汇总行、透视输出和受保护的工作表受编辑约束。 [参考用例](../tests/Jalium.Works.Tests/WorksheetRangeEditingTests.cs) · [Excel 移动公式](https://support.microsoft.com/en-us/excel/move-or-copy-a-formula-in-excel)

跨工作簿使用 `MoveWorkbookRange` 和两份文档的当前修订。两份文档的公式可跟随移动区域，移动后仍指向源数据的公式使用工作簿链接。需要新建链接时，先保存被引用的工作簿。结果包含两份文档的提交修订，重试使用同一个移动标识及原修订。任一会话可以撤销和重做，两份工作簿须保持打开且其历史均处于本次操作。 [跨簿移动用例](../tests/Jalium.Works.Tests/WorkbookRangeMoveTests.cs) · [Excel 工作簿链接](https://support.microsoft.com/en-us/excel/create-workbook-links?WT.mc_id=M365-MVP-4000499)

```csharp
var from = source.GetSnapshot();
var to = destination.GetSnapshot();
var move = new MoveWorkbookRange(sourceSheet.Id, selection, destinationSheet.Id, anchor, Guid.NewGuid());
var preview = ExcelSdk.PreviewMoveCells(source, destination, move, from.Revision, to.Revision);
if (!preview.RequiresConfirmation || overwriteConfirmed)
    ExcelSdk.MoveCells(source, destination, move with { AllowOverwrite = overwriteConfirmed }, from.Revision, to.Revision);
```

跨簿区域支持单元格内容、样式、备注、批注、完整合并及固定数组。格式迁移使用来源工作簿的主题，命名范围冲突时引入独立名称。移动或被覆盖的区域须避开表格、透视输出及迷你图单元格。需要打开另一文件读取更新值时使用外部链接管理器刷新。

`AutoFill` 接受样本范围和包含样本的目标范围。沿单一轴延伸时，每一行或列独立识别模式。单个普通数字重复，数值样本形成线性趋势，日期样本和常见中英文星期或月份形成序列，带编号的文本保留前后缀和补零。公式样本循环，写入时重定位相对引用。拖动右下角填充手柄时按 `Ctrl` 可重复样本。工具栏「填充序列」支持指定样本数、方向和模式，包含增长序列、按天、工作日、月和年。`VisibleOnly` 跳过隐藏或筛除的行列。含样本的整个填充区域最多 20,000 个单元格。 [Excel 自动填充](https://support.microsoft.com/en-us/excel/get-started/fill-data-automatically-in-worksheet-cells)

自定义 `CellGrid` 模板可在网格表面上方的 `Canvas` 中提供 `PART_FillHandle`、`PART_RangePreview` 和 `PART_CutOutline`。设置手柄的宽高及各部件的外观，并关闭叠层的命中测试。控件会根据当前选区与视口定位这些部件。 [默认网格模板](../src/Jalium.Works.Sdk/Themes/Foundation.jalxaml)

### 富文本粘贴与拖放

`WorksClipboard.ReadHtml` 接受 HTML 片段或 Windows CF_HTML，按字节偏移读取所选 UTF-8 内容。支持段落、常用内联字样和颜色、表格及数据 URI 中的 PNG、JPEG。图片保留原始字节和替代文字。解析过程只使用 .NET 与 Works 代码，外部图片使用片段内的替代文字，样式表、嵌入媒体等转换差异可从 `Notices` 读取。 [Windows HTML 剪贴板格式](https://learn.microsoft.com/zh-cn/windows/win32/dataxchg/html-clipboard-format)

`WorksClipboard.ReadRtf(ReadOnlyMemory<byte>)` 接受原始 RTF 字节，使用与 Word 文件相同的 Unicode、代码页、字符样式、表格和图片解析。转换后的 `WorksRichClipboard` 可直接交给三个编辑器的粘贴预览。预览会注明列表标记、嵌套表格、文档内书签及域的转换结果。

三个产品 SDK 均通过 `PreviewPasteRich` 绑定目标修订和粘贴位置。Word 和 PowerPoint 通过 `PasteRich` 提交。Excel 用 `PasteTable` 提交到可见区域。发现转换或覆盖时先检查 `Notices` 和目标范围，再以 `acceptChanges: true` 提交。两种格式选项都保留可编辑结构，整次粘贴可一次撤销。

- Word 支持替换 UTF-16 正文范围，保留 HTTP、HTTPS 和邮件链接，支持横纵合并与行内图片。
- Excel 将表格外段落放入区域首列，保留矩形合并，图片锚定于可见单元格。带前导零和以 `=` 开头的内容均按原文字保留。
- PowerPoint 按顺序创建富文本、表格及图片对象，保留矩形合并。单元格内的图片放在表格之后，链接保留显示文字。

默认模板在 `PART_Text`、`PART_SheetGrid` 和 `PART_Stage` 接收富文本拖放。键盘粘贴和拖放均使用可替换模板的预览控件，支持保留源格式、匹配目标格式或取消。 [HTML 回归用例](../tests/Jalium.Works.Tests/RichClipboardTests.cs) · [RTF 回归用例](../tests/Jalium.Works.Tests/RichTextFormatTests.cs)

### 图片复制和拖入

`WorksClipboard.ReadImage`、`OpenImageAsync` 和 `ReadBgra32` 分别读取 PNG/JPEG 字节、图片文件和带行步长的 BGRA 像素。BGRA 中的直通透明度会写入 PNG。`EncodeImage` 和 `DecodeImage` 可传递原始资源、替代文字、裁剪和旋转。Windows 向外部应用同时提供标准位图和原图数据。

三个产品包的 `PasteImages` 都可原子插入一批图片并一次撤销。Word 使用正文段落中的 UTF-16 位置。Excel 使用可见单元格锚点。PowerPoint 支持指定单张图片的页面坐标，多张图片在页面上排列。可传入目标修订，避免读取文件期间覆盖其他编辑。

Windows 默认模板在同一组部件开启图片拖放。使用自定义模板时，可在对应部件设置 `AllowDrop`。拖入文档文件由工作区打开，图片文件由命中的编辑器插入。外部剪贴板只提供纯文本和普通位图预览时，键盘粘贴采用纯文本。 [图片和原生格式回归用例](../tests/Jalium.Works.Tests/ClipboardImageTests.cs)

## 演示 SVG 与三维模型

`SlideVisualAsset.ReadSvg` 和 `ReadGlb` 创建携带原始字节的资源。使用 `PowerPointSdk.InsertVisual` 插入资源和可选封面，`GetVisualDisplay` 查询渲染状态。原生 PPTX 和 JWORK 保留受支持的资源。SVG 的受支持图元直接以矢量渲染，复杂 SVG 和三维模型使用可用的静态封面。三维交互和材质编辑待实现。[SVG 与三维回退示例](../samples/Jalium.Works.Sdk.Headless/SlideVectorExample.cs)

## 演示排练和阅读顺序

`PowerPointSdk.GetRehearsal` 读取各页已有的排练记录，`SetRehearsal` 原子提交指定页的排练和动画点击时间。PPTX 原生推进时间供其他编辑器使用，Works 扩展保存动画提示以供本应用重播。放映中可在私有排练窗记录、暂停、重录及预览选中页。摄像、旁白和墨迹录制仍待实现。[排练示例](../samples/Jalium.Works.Sdk.Headless/SlideRehearsalExample.cs)

`PowerPointSdk.SetReadingOrder` 接收每个对象恰好一次的标识列表，绘制顺序由原对象数组决定。`SetObjectAccessibility` 设置原生替代文字及装饰标记。`GetReadingOrder` 默认跳过装饰对象，编辑工具可包含它们。独立顺序保存在 JWORK 及 PPTX 的 Works 扩展内，供 Jalium 编辑器和 `WorksLayout.GetAccessibilityTree` 使用。桌面画布可用 Alt 加左右方向键按该顺序选择。[阅读顺序示例](../samples/Jalium.Works.Sdk.Headless/SlideAccessibilityExample.cs)

## Excel 工作簿格式与模板

`ExcelSdk.OpenAsync` 按工作簿主部件的类型识别 XLSX、XLSM、XLTX 和 XLTM。`WorksSession.SourceFormat` 返回识别结果。用 `SaveAsync` 或 `SaveCopyAsync` 写入所选格式。桌面「模板 → 从本地模板新建」与 `ExcelSdk.CreateFromTemplateAsync` 创建独立工作簿，继承单元格、日期系统、名称、工作表和 VBA 项目。 [Excel 文件类型](https://learn.microsoft.com/en-us/office/compatibility/xml-file-name-extension-reference-for-office)

```csharp
await using var workbook = await ExcelSdk.CreateFromTemplateAsync("Budget.xltm");
const string output = "April.xlsm";
var preview = workbook.PreviewSave(output);
if (!preview.RequiresConfirmation && !preview.RequiresNewDestination)
    await workbook.SaveAsync(output);
else
    foreach (var notice in preview.Notices)
        Console.WriteLine(notice.Message);
```

`WorkbookDocument.VbaProject` 提供项目字节、工作簿代码名及按工作表 ID 关联的文档模块。XLSM、XLTM 和 JWORK 保留这些数据。改动单元格、移动和重命名工作表时，代码名沿用原模块绑定。删除关联工作表或更改其类型后，可用 JWORK 同时保存编辑结果和原项目。另存为 XLSX、XLTX、CSV 或 TSV 前，`EXPORT-XLS-VBA` 提示 VBA 项目将省略。 [工作簿 VBA 项目部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-offmacro2/1527aa6b-c091-435f-86b3-1413abe8f8f4)

源文件的 VBA 签名在兼容报告中标记为未验证。原样复制时保留签名部件。写入编辑副本时，`XLS-VBA-SIGNATURE` 提示移除旧签名。Excel 4.0 宏工作表与未建模的控件、嵌入和关系按兼容报告处理。运行保留的 VBA 项目需要支持 VBA 的宿主。 [VBA 数字签名](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-oshared/1281abcc-ebd9-419f-8c0b-e995c5789d7d)

### 旧版 Excel 工作簿

`ExcelSdk.OpenAsync` 从复合文件中的工作簿流识别 BIFF8。打开 XLS 或 XLT 后，可用相同的网格和命令编辑类型化数据、公式、名称、样式和合并区域。共享公式会展开为可单独编辑的公式。固定数组保留作用范围和缓存。视图保留冻结或拆分窗格、缩放及选区。打印区域、重复标题和文字页眉页脚可继续编辑。`ExcelSdk.CreateFromTemplateAsync` 从 XLT 创建具有独立身份的工作簿。 [Microsoft Excel 二进制格式](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-xls/)

用 `SaveAsync` 选择 `.xls`、`.xlt` 或现代格式，也可向 `SaveCopyAsync` 传入 `DocumentFormat.Xls` 或 `DocumentFormat.Xlt`。保存预览会阻止超出旧格式容量的行列、文本、样式和公式。未识别的输入公式显示原有缓存。图表、宏、外部链接、部分格式扩展和未建模的部件随原文件保留，写入编辑副本前会提示对应差异。未改动的原文件可以逐字节复制。早期 BIFF 版本与加密文件需要先用原编辑器转换。

### OpenDocument 电子表格

`ExcelSdk.OpenAsync` 按包内容识别 ODS，`WorksSession.SourceFormat` 返回 `DocumentFormat.Ods`。可以使用常规命令编辑单元格、合并区域、名称、样式、传统备注和绑定到连续工作表区域的基础图表。保存到 `.ods` 或通过 `SaveCopyAsync` 选择 `DocumentFormat.Ods`。原格式写入保留文档元数据和当前模型中的稳定标识。 [OpenDocument 文档结构](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.html) · [OpenFormula](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part4-formula/OpenDocument-v1.3-os-part4-formula.html)

`PreviewSave` 提供转换诊断。高级表格规则、原生扩展、复杂图表与无法映射的公式会列明位置，列宽按参考字宽换算。旧软件读取 ODS 与 XLSX 的能力也可能不同。使用 `SaveCopyAsync` 获取 `WriteReceipt.Revision`、输出摘要、目标格式和预览。 [Microsoft Excel 格式差异](https://support.microsoft.com/en-us/excel/differences-between-the-opendocument-spreadsheet-ods-format-and-the-excel-for-windows-xlsx-format)

### Excel 二进制工作簿

`ExcelSdk.OpenAsync` 按主部件识别 XLSB，`WorksSession.SourceFormat` 返回 `DocumentFormat.Xlsb`。读取数字、布尔、错误、Unicode 文本、共享字符串、现有合并、常用公式、数字格式和原生绘图中的受支持图表。未解析公式在网格中显示有标记的导入缓存，原始标记仍在包内。 [Microsoft XLSB 记录规格](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-xlsb/)

`PreviewSave` 返回 `XLSB-PACKAGE-PRESERVED` 时，可将现有普通单元格的常量写回，包括源文件已有的带格式空白记录。保存沿用原生公式、样式、关系、图表及其他部件，只移除需要重建的受影响工作表索引，并标记计算状态。保持手动计算模式时，缓存继续标记为待重算。

超出写回范围的编辑由 `RequiresNewDestination` 阻止原包保存，可审核差异后另存 XLSX 或 JWORK。未编辑的 XLSB 可以逐字节复制。使用 Microsoft Excel 16.0.20625 验证了含跨表公式、图表、格式和共享字符串的文件在回写后打开、重算和重存。 [无窗口示例](../samples/Jalium.Works.Sdk.Headless/ExcelXlsbExample.cs)

### Excel 原包保存

`DeleteWorksheet` 支持原包删除数据工作表和图表页。`XLS-PACKAGE-WORKSHEET-DELETE` 表示保存会更新工作表列表、局部名称作用域、计算链和原生关系。直接引用及被删除表格的结构化引用写入 `#REF!`，三维引用的端点收缩到剩余工作表。`SUM`、`AVERAGE` 等聚合函数可读取这类引用，工作表顺序变化后会重算。副本和其他工作表仍在使用的媒体与关系随原包保留。保存预览用 `XLS-PACKAGE-WORKSHEET-DELETE-DEPENDENCY` 指出仍依赖待删除工作表的部件。 [Excel 三维引用](https://support.microsoft.com/en-au/excel/create-a-3-d-reference-to-the-same-cell-range-on-multiple-worksheets)

复制已有的数据表或图表页时，`XLS-PACKAGE-WORKSHEET-COPY` 表示可在原包写入独立副本。副本沿用源样式、媒体和打印设置，同时分配独立的工作表、绘图、图表、表格和数据透视缓存部件。工作表复制预览列出表格名称冲突及作用域变化。原包中无法安全复制的关联部件会通过 `XLS-PACKAGE-WORKSHEET-COPY-DEPENDENCY` 提示。 [SpreadsheetML 工作簿部件](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/structure-of-a-spreadsheetml-document)

追加常规数据工作表后，可在原包保存空白表、输入值和公式，以及支持的合并区域、显示状态、视图、列宽与样式。新增方案摘要使用同一保存路径。新表可先移动到目标位置再保存。原工作表的部件路径和工作表编号继续有效，源样式表只追加需要的样式。签名或源结构无法安全更新时，兼容性预览会列出差异。

对从 XLSX、XLSM、XLTX 或 XLTM 打开的会话，`PreviewSave` 返回 `XLS-PACKAGE-PRESERVED` 时，`SaveAsync` 或同格式 `SaveCopyAsync` 会保留源包中未涉及编辑的部件字节。普通常量、标量公式、清空与单元格格式可跨多个工作表提交，也可同时保存窗格及视图。支持 Strict 和 Transitional 工作簿。直接保存检查源文件摘要，重开后可继续使用原有文档、工作表和图表标识。

字体、数字格式、对齐、填充、边框和保护按需在源样式表添加或复用记录。应用已有命名样式时保留命名样式的继承关系和直接覆盖。纯格式调整保留源单元格的富文本、公式、缓存和计算链。需要重建工作表时，`XLS-PACKAGE-REBUILD-*` 提示可能省略的原生字符格式、单元格数据和样式扩展。 [SpreadsheetML 单元格格式](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.cellformats)

`ExcelSdk.GetDocument` 按相对引用还原 Excel 共享公式，每个单元格可独立读取、计算和编辑。修改依赖项可更新共享组中可计算的缓存。覆盖任意一个组成员时，该格独立保存。覆盖原有主单元格时，仍可共享的成员会重新选取主单元格。无法解析的共享组继续按兼容性预览处理。 [SpreadsheetML 共享公式](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.cellformula?view=openxml-3.0.1)

### Excel 原包结构编辑

使用 `InsertWorksheetAxis`、`DeleteWorksheetAxis` 或 `MoveWorksheetAxis` 提交零起始的整行整列操作。`MoveRows` 和 `MoveColumns` 接收移动前的插入边界。连续结构操作及随后提交的普通单元格编辑可以一起保存。`PreviewSave` 出现 `XLS-PACKAGE-STRUCTURE-PRESERVED` 时，`SaveAsync` 与同格式 `SaveCopyAsync` 使用原包坐标更新。

源单元格的富文本和样式记录随坐标移动，删除引用目标会生成 `#REF!`。普通跨表公式、名称、打印区域与重复标题、合并区域、标准条件格式和单区域数据验证随操作更新。保存会更新标准绘图锚点和图表直接区域引用，并移除失效的计算链。自动计算工作簿在可计算时更新普通公式缓存，Excel 打开时可重新计算和刷新系列数据。手动计算工作簿沿用源设置。 [SpreadsheetML 公式](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/working-with-formulas) [DrawingML 图表公式](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.charts.formula)

`MoveWorksheetRange` 可在同簿内移动矩形区域。桌面使用剪切和粘贴，SDK 使用 `PreviewMoveCells` 与 `MoveCells`。选中完整结构化表格后，表头、全部数据行和汇总行会一起移动，筛选隐藏的记录也会迁移。同工作表和跨工作表均可移动，目标区域需要避开其它表格。兼容工作簿会保留原生表部件、样式与列标识，重开后可按原有表格 ID 继续编辑。插入表格数据行会填充计算列，移动表格中的整列时筛选和排序键会跟随对应列。 [SpreadsheetML 表格部件](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/working-with-tables)

行列或区域编辑后，仍可用同一相对公式描述的共享组会随坐标更新并继续共享。被操作拆分或需要不同引用改写的组会展开为普通公式。`XLS-PACKAGE-STRUCTURE-REFERENCES` 或 `XLS-PACKAGE-STRUCTURE-GRID` 提示需要另存副本的依赖，包括无法识别的共享公式、数组公式、三维引用、外部连接表格、数据透视、受影响的大纲和不受支持的扩展。 [SpreadsheetML 结构化引用](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/089fbdef-ed49-4a14-9509-794c95651b17)

### Excel 原包表格设置

`SetWorkbookTable` 可以修改已有表格的名称、列标题、计算列、汇总行与表格样式。`SetCells` 修改表头时会同步更新列定义，在无汇总行的表格下一行输入内容时会扩展表格并填充已有计算列。表名与列标题变更会更新引用它们的单元格、定义名称和可读取的规则与图表。保存采用 SpreadsheetML 的原生当前行引用语法。 [SpreadsheetML 表格](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/working-with-tables)

`SetWorkbookTableFilter` 可以更新原生表格支持的值、比较、日期和排名等条件。保存同步更新表格筛选所隐藏的行以及当前可计算的汇总值。`PreviewSave` 返回 `XLS-PACKAGE-TABLE-SETTINGS` 时，相关表格定义、筛选格式或公式依赖需要通过兼容副本保存。

### Excel 打印任务

`ExcelSdk.PreparePrintAsync` 冻结工作簿修订、打印范围、计算时间、语言和页面纸幅。`WorksheetPrintJob.Pages` 按物理页序列出来源工作表和点单位纸幅。预览、PDF、PNG 和系统打印使用这些页面。整本范围包含可见工作表和图表页。指定工作表范围按工作簿标签顺序输出。隐藏工作表仍可参与公式计算。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

await using var workbook = await ExcelSdk.OpenAsync("budget.xlsx");
var sheet = ExcelSdk.GetDocument(workbook).Sheets.First(sheet => sheet.IsVisible && !sheet.IsChartSheet);
var print = await ExcelSdk.PreparePrintAsync(workbook, new WorksheetPrintOptions
{
    Scope = WorksheetPrintScope.Selection,
    SheetIds = [sheet.Id],
    Selection = [new CellRange(new(1, 1), new(22, 5))]
});
await print.ExportPdfAsync("预算选区", "budget-selection.pdf");
var page = await print.PreflightPagePngAsync(new PngPageOptions(Dpi: 144));
await print.ExportPagePngWithPreflightAsync("budget-first-page.png", page);
```

选定单元格可包含同一网格工作表上的多个区域。重叠单元格只输出一次，未选中的合并锚点文字、重复标题和悬浮图形排除在选区输出之外。纸张、方向、分页顺序与工作表设置一致。页眉页脚的总页数使用打印任务的范围。PDF 文字可搜索，文件采用原子替换。实体设备的自定义纸型与出纸仍需按驱动验证。

### Excel 打印区域

`WorksheetPrintSettings.PrintAreas` 是按打印顺序排列的区域列表。空列表使用工作表使用区。单区域调用方也可用 `PrintArea`，给它赋值会替换整个列表。`TryParseAreas` 接受以逗号或换行分隔的单元格范围。可在工作簿的「页面设置」中填写这些范围，也可用「用选区」载入不连续选区。

```csharp
var sheet = ExcelSdk.GetDocument(session).Sheets[0];
if (WorksheetPrintSettings.TryParseAreas("H20:J24, B2:D10", out var areas))
{
    var settings = (sheet.PrintSettings ?? new WorksheetPrintSettings()) with { PrintAreas = areas };
    session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "print-areas",
        [new SetWorksheetPrintSettings(sheet.Id, settings)]));
}
```

各区域分别分页，重复行列标题和页码贯穿导出。预览、PDF 和按页 PNG 使用相同的页面布局。XLSX、XLS、ODS 和 JWORK 可保存区域列表。修改可定位的 XLSX 打印区域时可沿用原包，保留现有打印机部件及其它未改动内容。 [Microsoft Excel 打印区域](https://support.microsoft.com/en-us/excel/set-or-clear-a-print-area-on-a-worksheet)

### Excel 分页预览

在「页面」打开「分页预览」。虚线表示自动分页，实线表示手动分页。可拖动分隔线，或从选中的单元格上方、左侧插入分页符。松手提交一次可撤销编辑，按 `Esc` 取消拖动。适合页数模式保留已设置的分页符，切回百分比缩放时重新应用。 [Microsoft Excel 缩放规则](https://support.microsoft.com/en-au/excel/scale-a-worksheet)

`ManualRowBreaks` 和 `ManualColumnBreaks` 使用递增、互异的零基索引，指向下一页的第一行或第一列。下例在第 13 行与 D 列之前分页。

```csharp
var sheet = ExcelSdk.GetDocument(session).Sheets[0];
var settings = (sheet.PrintSettings ?? new WorksheetPrintSettings()) with
{
    FitToPages = false,
    ManualRowBreaks = [12],
    ManualColumnBreaks = [3]
};
session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "page-breaks",
    [new SetWorksheetPrintSettings(sheet.Id, settings)]));
var regions = ExcelSdk.GetPagination(session, sheet.Id);
int pages = regions.Sum(region => region.PageCount);
```

`GetPagination` 返回该工作表的区域顺序、起始页号和有效分页位置。`Index` 指向网格中可见的分页边界，`ManualIndex` 记录原始手动位置，当隐藏行列影响有效边界时仍可定位原分页符。重复标题按页面设置加入各页。XLSX、XLS、ODS 和 JWORK 保留手动位置，普通 XLSX 可更新分页符与缩放并保留未改动的打印机部件。 [SpreadsheetML 分页符](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/77730f13-7af9-42e0-96c7-0b349853617e) · [ODF 分页属性](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.pdf#page=688)

### Excel 自定义纸张

在「页面设置」选择「自定义」，可填写毫米宽高。宽高以纵向纸张为基准，选横向后会交换页面宽高。预览、PDF 和按页 PNG 共用纸型、页边距与分页。SDK 可以在同一次事务中设置纸型和方向。

```csharp
var sheet = ExcelSdk.GetDocument(session).Sheets[0];
var settings = (sheet.PrintSettings ?? new WorksheetPrintSettings()) with
{
    CustomPaper = new WorksheetPaperDimensions(180.5, 185.25),
    Orientation = WorksheetPageOrientation.Portrait
};
session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "custom-paper",
    [new SetWorksheetPrintSettings(sheet.Id, settings)]));
```

XLSX、ODS 和 JWORK 可在 Works 中重新打开自定义尺寸。Works 读取 XLSX 的标准宽高字段，也可读取 XLSX 或 XLS 已有的 Windows 自定义纸型记录。可定位的 XLSX 允许原包编辑尺寸、方向及页边距，保留打印机部件。新建过渡版 XLSX 会同时写入标准备用纸型和 Works 扩展，Microsoft Excel 使用打印机提供的纸型。新建 XLS 时若需要退回标准纸型，保存预览会列出差异。 [Excel 对纸型设置的处理](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/7d79dcce-d8fb-43da-a189-f0e46658da62) · [ODF 页面布局](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/schemas/OpenDocument-v1.3-schema-rng.html)

### Excel 行列尺寸与可见性

`SetRowHeight` 和 `SetColumnWidth` 接收 `WorksheetSelection`。行高以磅计量，列宽使用 XLSX 的字符单位。`AutoFitRows` 恢复按内容计算行高，`AutoFitColumns` 按显示内容计算并保存所选列宽。`SetAxisVisibility` 接收行或列方向及 `hidden`，可以为多个区域一次提交手动隐藏或显示。各操作支持预期修订和撤销。取消手动隐藏后，原有筛选和折叠依然决定对应行列是否可见。 [SpreadsheetML 行属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.row)

同格式原包保存只修改受影响的稀疏行和列区间，保留整列原生样式、图表数据及关系。对于随单元格移动但保持尺寸的图表和固定位置的图形，会用源网格和可读取的绘图尺寸更新锚点。行可见性改变时可更新受影响的普通公式缓存，例如 `SUBTOTAL`。当源文件另有无法区分的隐藏条件时，`XLS-PACKAGE-ROW-VISIBILITY` 会提示另存副本。

自动计算模式下，`XLS-PACKAGE-RECALC` 说明公式缓存的处理结果。对于可在本地计算的普通公式，保存会更新发生变化的结果，并清除有效性无法确认的普通公式缓存。手动计算和复杂计算设置沿用源配置，相关公式可在 Excel 中重新计算。`XLS-PACKAGE-REFRESH` 提示筛选、数据连接及数据透视相关缓存可在宿主应用刷新。改写带有未建模字符效果的单元格，或显式用普通内容替换源富文本时，`XLS-PACKAGE-RICH-TEXT` 会说明副本差异。受支持的字符样式可随单元格在原包中更新。签名、难以安全更新的原生单元格和会影响结构的编辑沿用兼容性报告与副本流程。

## Excel 工作表管理

`GetDocument(session).Sheets` 提供工作表的保存顺序、`Visibility` 与 `TabColor`。`AddWorksheet`、`RenameWorksheet`、`DeleteWorksheet` 和 `MoveWorksheet` 都提交可撤销的结构编辑。移动接受目标工作表标识，省略目标会移到末尾。至少一张工作表必须可见，工作簿结构保护会阻止这些修改。

`PreviewCopyWorksheet` 预览同簿复制，用工作表标识指定来源和插入位置。默认复制到原表之后。`Result` 包含新表标识、名称、位置和名称调整。复制会重新绑定副本中的表格引用、显式自引用、局部名称、指向原表的工作簿名称和图表源。其它工作表的引用继续指向原来的目标。`ApplyWorksheetCopy` 按预览修订原子提交，可以用相同幂等键重试。 [Excel 工作表复制](https://learn.microsoft.com/en-us/office/vba/api/Excel.Worksheet.Copy)

```csharp
var preview = ExcelSdk.PreviewCopyWorksheet(session, sourceId, requestedName: "预算复核");
var retryKey = Guid.NewGuid();
ExcelSdk.ApplyWorksheetCopy(session, preview, retryKey);
ExcelSdk.SetWorksheetTabColor(session, preview.Result.SheetId, "#7761B2");
```

`SetWorksheetVisibility` 接受 `Visible`、`Hidden` 和 `VeryHidden`。桌面管理器可恢复普通隐藏的工作表。XLSX 和 JWORK 保存两种隐藏状态，保留副本的打印设置与标签颜色。以 `null` 设置标签颜色可恢复默认样式。

`PreviewSave` 返回 `XLS-PACKAGE-WORKSHEET-TABS` 时，移动常规工作表或图表工作表、更改可见性和标签颜色可直接保存到原包。局部名称和打印区域跟随所属工作表移动，工作表编号和对象标识继续有效。工作簿视图跟随原来的工作表，隐藏活动表时选取其余可见标签。`XLS-PACKAGE-WORKSHEET-TAB-DEPENDENCY` 标明需要另存副本的源标识或作用域。 [SpreadsheetML 局部名称作用域](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.definedname.localsheetid)

`RenameWorksheet` 可重命名数据工作表或图表工作表。`PreviewSave` 返回 `XLS-PACKAGE-WORKSHEET-RENAME` 时，保存会在原包同步更新工作表名称、跨表公式及三维引用、局部名称、打印区域、图表系列、数据透视缓存来源和工作簿内部链接。共享公式保持原有分组，工作表编号和部件关系继续有效。符合原包条件时，改名可与行列编辑、标签移动和单元格编辑一起提交。 [SpreadsheetML 工作表引用](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/3c420ebb-6ef1-4b0d-959d-76e88c841c3e)

### 工作表编组与跨表编辑

`GetWorksheetTabSelection` 读取当前工作表和选中的可见工作表。`SelectWorksheetTabs` 设置该视图，且保留内容修订和撤销记录。XLSX 使用工作簿的 `activeTab` 和各工作表的 `tabSelected`。视图是唯一变化时，符合条件的 XLSX 可直接更新原包里的标签视图，保留其他部件。JWORK 和恢复副本也保存该视图。 [SpreadsheetML 工作表视图](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.sheetview)

用 `PreviewWorksheetGroupInput` 给多个工作表的相同地址设置数值、文本或公式。`PreviewWorksheetGroupNumberFormat` 和 `PreviewWorksheetGroupFill` 应用数字格式及向下或向右填充。`PreviewWorksheetGroupPaste` 接受工作表剪贴板数据。`PreviewFillAcrossWorksheets` 把一个选区复制到其余组内工作表的相同位置，支持全部、公式、值或格式。应用前会检查所有目标表的保护和验证。`ApplyWorksheetGroupEdit` 按预览修订一次性提交，可用幂等键重试。出现警告或信息级验证提示时，可在检查 `ValidationIssues` 后明确接受。 [跨多张工作表输入](https://support.microsoft.com/en-us/excel/enter-data-in-multiple-worksheets-at-the-same-time)

```csharp
var selection = ExcelSdk.SelectWorksheetTabs(session, northId, [northId, southId]);
var inputs = ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty
    .Add(new CellAddress(1, 1), new WorksheetCellInput("=A2*2"));
var edit = ExcelSdk.PreviewWorksheetGroupInput(session, selection.SelectedSheetIds, inputs);
if (edit.ValidationIssues.IsEmpty)
    ExcelSdk.ApplyWorksheetGroupEdit(session, edit, idempotencyKey: Guid.NewGuid());
```

## Excel 窗格拆分

选中分隔线右侧或下方的单元格，在「视图 → 拆分窗格」选择上下、左右或四窗格。拖动分隔线调整空间，双击可取消对应方向的拆分。`F6` 和 `Shift+F6` 在窗格之间切换。各窗格共享数据和计算结果，左右对齐行，上下对齐列。

`ExcelSdk.SetWorksheetSplit` 接受 `WorksheetSplitView`。两个拆分坐标使用二十分之一磅，零表示该方向保持连通。视图保存上下两组首行、左右两组首列、当前窗格及各窗格的活动格和选区。创建、调整及以 `null` 清除布局均可撤销。拆分与冻结使用同一个原生窗格记录。

`GetWorksheetSplitView` 读取当前视图。`UpdateWorksheetSplitViewport` 更新同一布局内的滚动和选区，保留文档修订及撤销记录。主视图随 XLSX、JWORK 和恢复副本保存。仅修改视图时，符合条件的 XLSX 可以更新原包里的视图元素并保留其它部件。 [XLSX 窗格规范](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oe376/bb178944-7838-4a58-9c16-e0c63d428a43)

```csharp
var origin = new CellAddress(39, 0);
var view = new WorksheetSplitView(ColumnSplitTwips: 0, RowSplitTwips: 3000)
{
    LowerRight = origin,
    ActivePane = WorksheetPane.BottomLeft,
    Selections = [new(WorksheetPane.BottomLeft, origin, [new(origin, origin)])]
};
ExcelSdk.SetWorksheetSplit(session, sheetId, view);
ExcelSdk.UpdateWorksheetSplitViewport(session, sheetId, view with { LowerRight = new CellAddress(59, 0) });
```

## Excel 单元格编辑

`ExcelEditor` 的 `PART_Formula` 与 `CellGrid` 的 `PART_InlineEditor` 是可通过模板替换的 `TextBox` 部件。两个部件共享当前窗格和活动单元格的草稿。`F2` 在部件之间转移文本、插入点和选区。`Alt+Enter` 在草稿内换行。确认提交、切换单元格或保存时，编辑通过工作表命令进行校验和计算。

选词期间暂存合成文本。取消选词会恢复合成前的草稿和选区。`TryCommitPendingInput` 在 Jalium 上报合成状态或数据验证等待确认时返回 `false`。X11 输入法将合成留在输入法进程时，保存会提交编辑框里已有的草稿。Windows 的候选锚点在格内编辑器滚动、缩放或布局更新后按所属窗口的 DPI 刷新。 [Windows 候选窗口接口](https://learn.microsoft.com/en-us/windows/win32/api/imm/nf-imm-immsetcandidatewindow)

## Excel 工作簿多窗口

`ExcelSdk.GetWorkbookWindows` 列出同一会话的视图，`CreateWorkbookWindow` 从指定视图复制初始布局，`CloseWorkbookWindow` 移除一个视图。用 `SelectWorkbookWindowTabs` 改变该窗口的活动表和编组，用 `SetWorkbookWindowViewport` 更新缩放、滚动起点及选区。次级窗口的冻结和拆分可通过 `SetSecondaryWorkbookWorksheetView` 设置。视图操作保留当前文档修订，单元格编辑仍由共享会话的命令和撤销历史处理。XLSX 和 JWORK 保存视图及以二十分之一磅表示的窗口边界。 [SpreadsheetML 工作簿视图](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.workbookview) · [工作表视图索引](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.sheetview)

```csharp
var view = ExcelSdk.CreateWorkbookWindow(session);
ExcelSdk.SelectWorkbookWindowTabs(session, view.Id, sheetId, [sheetId]);
var editor = new ExcelEditor { WorkbookWindowId = view.Id, SdkSession = session };
```

使用默认模板的宿主可通过 `SetWorkbookWindowCommands` 接入新窗口与同步滚动操作。订阅 `WorkbookViewportScrolled`，将可见行列的相对位移转发至其它编辑器的 `ScrollWorkbookViewport`，即可在保留各自选区的同时滚动。

## Excel 查找与替换

`ExcelSdk.FindMatchesAsync` 按工作表、单元格和线程内的消息顺序返回指定修订上的匹配地址、原文及出现次数。`ExcelSearchOptions` 接受工作表、选区、大小写、整格匹配、可见范围和直接格式。省略工作表可搜索整个工作簿。查找目标包括单元格内容、格式化显示值、按指定语言呈现的源公式、传统备注及线程批注。通配符 `*` 匹配任意数量字符，`?` 匹配单个字符，`~` 可转义通配符。 [Excel 通配符](https://support.microsoft.com/en-us/excel/get-started/find-or-replace-text-and-numbers-on-a-worksheet)

在 `ExcelSearchOptions` 中设置 `UseRegularExpression = true` 可以使用非回溯正则表达式。它与 `Wildcards` 互斥。表达式最长 1024 个 UTF-16 代码单元，支持字符类、重复和分支，环视与反向引用会返回参数错误。空命中和切断组合字符的命中会跳过。单次匹配超时设置为 150 毫秒。一次扫描累计正则处理超过 4 秒时中止。替换字符串按字面写入，包括 `$1`。

`MatchWholeWord` 允许单元格内独立的词，`MatchWholeCell` 要求整段内容匹配。全字边界与 Word、PowerPoint 一致，汉字、字母、数字、组合标记和下划线会被视为词的一部分。以下示例保留查找时的修订，用于查看批量替换的影响。

```csharp
var query = new ExcelSearchOptions(@"FY\d{2}") { UseRegularExpression = true, MatchWholeWord = true };
var found = await ExcelSdk.FindMatchesAsync(session, query, cancellationToken: cancellationToken);
var plan = await ExcelSdk.PreviewReplaceAsync(session, query, "本年度",
    revision: found.Revision, cancellationToken: cancellationToken);
foreach (var row in plan.Replacements)
    Console.WriteLine($"{row.Match.SheetName} · {row.Match.Address}  {row.BlockedReason ?? row.After}");
```

`PreviewReplaceAsync` 返回匹配行、替换结果和跳过原因。`MatchCount` 统计结果条数，`OccurrenceCount` 统计文字命中次数，`ChangeCount` 统计会更新的结果，`RelatedCellChanges` 统计受表结构影响的其它单元格。提交前检查公式语法，并用整批修改后的候选工作簿执行数据验证。公式派生值、受保护的内容和非法公式会在预览中给出原因。用 `ApplyReplace` 提交预览时校验会话和修订。即使两个会话打开完全相同的工作簿，也不能跨会话提交预览。可在原会话中用相同 `idempotencyKey` 重试已确认的提交。同一批替换可以一次撤销。

```csharp
var options = new ExcelSearchOptions("=B6*2", ExcelSearchTarget.Formulas, MatchWholeCell: true);
var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "=C6*2",
    cancellationToken: cancellationToken);
if (preview.ChangeCount > 0 && preview.BatchError is null)
    ExcelSdk.ApplyReplace(session, preview);
```

桌面侧栏由 `ExcelEditor` 的 `PART_ExcelSearchPane` 和默认 JALXAML 模板提供。可定位跨表匹配，预览单项或整批替换，并从选区取样格式。

使用 `ExcelSearchTarget.ThreadedComments` 查询批注及回复。每个结果的 `Comment` 包含作者、线程标识和消息标识。设置 `ExcelSearchOptions.CommentMessageId` 可单独预览一条消息的替换。替换保留作者、时间、回复关系及解决状态，并更新未被改动的提及范围。当实际替换与提及范围相交，受影响的关联会移除，结果和预览上的 `RemovedMentionCount` 都会计入这些变化。XLSX 和 JWORK 保存修改后的线程。

## Excel 线程批注

`GetCommentThreads` 和 `GetCommentPeople` 读取指定修订的线程和参与者。每个线程有一个单元格锚点和一条初始消息。回复通过 `ParentId` 关联上级消息，初始消息的 `Resolved` 记录解决状态。提及记录正文中的 UTF-16 范围及参与者 ID。新增参与者可随 `SetCommentThread` 一次提交。修改内容时保留已有的消息标识。

```csharp
var author = new WorksheetCommentPerson(Guid.NewGuid(), "林悦", "林悦", "None");
var address = new CellAddress(6, 1);
var message = new WorksheetCommentMessage(Guid.NewGuid(), author.Id, "请核对本期汇总。", DateTimeOffset.UtcNow);
ExcelSdk.SetCommentThread(session, sheetId, address, new WorksheetCommentThread(message), [author]);

var conversion = ExcelSdk.PreviewCommentAsNote(session, sheetId, address);
// 宿主显示 conversion.Note、conversion.Losses 和 conversion.BlockedReason，并由用户确认。
if (userAcceptedConversion && conversion.Note is not null)
    ExcelSdk.ConvertCommentToNote(session, conversion, acknowledgeLoss: true);
```

转换按预览修订一次提交。正文、作者与时间合并为传统备注，回复层级、解决状态及提及关联会丢失。正文超出备注容量时预览报告阻塞原因。行列编辑、排序及同簿剪切移动会更新锚点。导出分隔文本时，`PreviewSave` 报告相应的批注损失。 [原生 XLSX 线程和备注占位规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/6383f002-c90b-401c-a1d7-66b97b14cb3e)

## Excel 文字布局

`SetCellAlignment` 按值更新指定范围暴露的文字布局属性，支持水平和垂直对齐、缩进、换行、缩小填充及方向。角度从 −90 到 90，正值向上。使用 `CellStyle.StackedTextRotation` 竖排字符。每次调用提交一个可撤销编辑。

```csharp
ExcelSdk.SetCellAlignment(excel, sheetId, range,
    new(Vertical: CellVerticalAlignment.Top, WrapText: true));
ExcelSdk.RestoreAutomaticRowHeight(excel, sheetId, range);
double rowHeightInPoints = ExcelSdk.GetEffectiveRowHeight(excel, sheetId, range.Top);
```

网格、PDF 和 PNG 共用文字换行、字号、旋转及自动行高计算。纵向合并格跨页时按整个可见区域排版，按各页的交集裁剪。打印预览显示该 PDF 的版式。XLSX 保存原生对齐属性和明确设置的行高，JWORK 可重开继续编辑。自动行高基于显示值和可见列宽。纵向合并格先使用可见行的现有空间，再从底部的可见自动行向上补足高度，每行最高 409 磅。手动指定的行高保持原值，隐藏行不占高度。在 Works 中重新打开 XLSX 或 JWORK 会重新测量。不同字体和 Excel 的行距算法会影响跨应用的精确行高。 [Excel 单元格换行与自动行高](https://support.microsoft.com/en-us/excel/wrap-text-in-a-cell-in-excel)

## Excel 边框与填充

`SetCellDecoration` 可在同一次可撤销编辑中设置选区的边框和填充。选区可包含合并区域。外框按选区边界设置，内部线按同一边界的两个单元格保存。双线间距及图案在网格、预览和固定页面使用共享绘制规则。

```csharp
var accent = new WorksheetCellColor(WorksheetColorSource.Theme, Index: 4, Tint: -0.2);
var line = new WorksheetCellBorder(WorksheetBorderLine.Double, accent);
var fill = new WorksheetPatternFill(WorksheetFillPattern.LightDown, accent,
    new WorksheetCellColor(WorksheetColorSource.Rgb, "#F0F6F2"));
ExcelSdk.SetCellDecoration(session, sheetId, selection,
    new(ExcelBorderPlacement.Outline | ExcelBorderPlacement.Inside, line, ChangeFill: true, Fill: fill));
```

可组合四边、内部水平和垂直线，以及两条对角线。给指定位置传入空边框可清除边线。传入 `ChangeFill: true` 和空填充可清除底色和图案。主题色索引遵循工作簿原生顺序，`4` 为强调色 1，`Tint` 的范围为 −1 到 1。正值变浅，负值变深。用 `SetCellPalette` 可修改工作簿配色，引用主题或索引的样式随之解析，直接 RGB 保持本身的颜色。

XLSX 的边框、图案、主题色索引和色调随保存保留。JWORK 同时保存可继续编辑的引用。渐变填充及部分高级绘图主题有独立兼容限制。 [Open XML 图案填充](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.patternfill?view=openxml-3.0.1)

## Excel 字体与样式

`ExcelSdk.GetCellRichText` 读取单元格的文字和字符片段。`SetCellRichText` 用一次可撤销编辑写入文字及格式，按需校验预期修订。合并区域使用左上角单元格。字符片段继续采用文字值，前导零及类似公式的文本随源内容保存。桌面可打开「字体与样式」里的「编辑格内富文本」，选中文字后设置字符样式。 [回归用例](../tests/Jalium.Works.Tests/WorksheetRichTextTests.cs)

XLSX 支持共享字符串和内联字符串中的字符片段。ODS 使用原生字符样式，主题绑定按当前显示转换。JWORK 保存完整的字符模型。三种格式均可重开编辑，画布、自动行高、PDF 和 PNG 共用字符排版。 [SpreadsheetML 共享字符串](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/working-with-the-shared-string-table) · [OpenDocument 字符样式](https://docs.oasis-open.org/office/OpenDocument/v1.3/cs01/part3-schema/OpenDocument-v1.3-cs01-part3-schema.html)

`SetCellFont` 只修改传入的字体属性。字体支持 1 至 409 磅、粗体、斜体、四种下划线（含两种会计下划线）、删除线、上下标及 RGB、主题、索引和自动颜色。`SetNamedCellStyle` 定义样式及其包含的格式项。应用命名样式后仍可以直接修改字体、填充或其他格式项。`ClearCellFormatOverrides` 可按格式项恢复样式继承。

```csharp
var color = new WorksheetCellColor(WorksheetColorSource.Theme, Index: 4, Tint: -.2);
var format = new CellStyle(Bold: true, Fill: "#E9F3EE")
{
    PointSize = 15,
    FontDetails = new(WorksheetUnderline.Single, Theme: WorksheetThemeFontRole.Major, Color: color)
    {
        ThemeScript = "Hans"
    }
};
ExcelSdk.SetNamedCellStyle(session, new("季度标题", format, WorksheetStyleParts.Font | WorksheetStyleParts.Fill));
ExcelSdk.ApplyNamedCellStyle(session, sheetId, range, "季度标题");
ExcelSdk.SetCellFont(session, sheetId, range, new(Family: "Arial", StrikeThrough: true));
ExcelSdk.ClearCellFormatOverrides(session, sheetId, range, WorksheetStyleParts.Font);
var report = ExcelSdk.GetCellFontReport(session, sheetId, range.Start);
```

`SetFontTheme` 修改工作簿的标题和正文字族，支持西文、东亚、复杂文字和按脚本映射的字族。引用主题字体的单元格随主题更新。直接选择的字族继续生效。XLSX 写出原生样式引用、继承标记和去重后的格式记录。当前范围覆盖命名样式和单元格级字体，高级 Normal 样式和单元格内部混排仍有保真限制。 [Open XML 的样式继承规则](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-oi29500/68362a4b-5589-4504-b566-e8154dce1de3)

`GetCellFontReport` 按修订返回固定页面布局使用的字族、缺失与替代字体、排版宽度和所需高度。尺寸以磅计，空白格用示例文本测量并设置 `IsSample`。编辑器的「字体与样式」可实时预览选区样式和检查字体。网格与固定页面共用上下标和装饰线定位。 [Excel 下划线格式](https://support.microsoft.com/en-us/excel/underline-cell-contents-entire-cells-or-rows-on-a-worksheet)

## Excel 数字格式

`ExcelSdk.SetNumberFormat(session, sheetId, selection, code)` 在一次可撤销的编辑中为选区应用原生格式代码。传入 `null` 恢复常规格式。现有数字、文本、公式和其他单元格样式保留。`ExcelSdk.GetCellPresentation(session, sheetId, address, culture)` 可在指定修订中读取相同的显示文字和格式颜色。

```csharp
var format = """#,##0.00;[Red](#,##0.00);"—";"科目 "@""";
ExcelSdk.SetNumberFormat(workbook, sheetId, range, format);
var display = ExcelSdk.GetCellPresentation(workbook, sheetId, address);
```

数字格式窗格使用 ExcelEditor 的可替换 JALXAML 模板，选择单元格后显示实时预览。网格和固定版式共用分段、条件、颜色、千位与缩放、货币、会计填充、百分比、分数、科学计数和日期时间规则。区域代码可指定货币符号以及日期的月份和星期名称。日期按工作簿的 1900 或 1904 系统解读。[Excel 格式代码](https://support.microsoft.com/en-us/excel/review-guidelines-for-customizing-a-number-format)

XLSX 与 JWORK 保留格式代码。高级区域历法、扩展数字系统和旧式自定义调色板仍有显示限制。会计格式可按可用宽度重复字符，指定字符宽的留白目前以空格近似。无法解析的代码在兼容报告中标记为有限显示，重写 XLSX 时保留原代码或内置编号。[数字格式回归用例](../tests/Jalium.Works.Tests/WorksheetNumberFormattingTests.cs)

拖动行号下边缘或列标题右边缘可调整尺寸。松手后一次提交，按 `Esc` 可取消。在已选中的行或列上拖动会统一调整所选行或列。双击边缘按内容自动适应，也可在「开始 → 文字布局」对选区执行同一操作。

`ExcelSdk.SetRowHeight` 和 `SetColumnWidth` 接受 `WorksheetSelection`，分别以磅和 XLSX 字符单位批量写入尺寸。传入 `null` 可恢复自动行高或默认列宽。`AutoFitRows` 按当前列宽恢复自动行高，`AutoFitColumns` 按列中的显示值计算宽度。列宽计算包含公式和数组投影、隐藏行里的值及解析后的字体和数字格式。空列保留当前宽度，合并区域的文字不决定单列宽度。`GetEffectiveRowHeight` 返回磅，`GetEffectiveColumnWidth` 返回 96 DPI 下的逻辑像素。修改可指定预期修订，支持撤销，并受工作表格式保护约束。

## Excel 行列移动

在「页面 → 行列」选择连续的源区域，输入原工作表的目标行号或列标，点击「移到行前」或「移到列前」。输入「末尾」会移到工作表边界。夹在源和目标之间的行列填补原位置，整个操作只有一个撤销点。组内工作表使用同一个移动方案。

`ExcelSdk.MoveRows` 和 `MoveColumns` 的起点与目标边界采用从零开始的原坐标，`count` 是源长度。使用 `CellAddress.RowCount` 或 `CellAddress.ColumnCount` 可移动到最后一个位置。目标在源区域内或紧邻其后时返回未更改。也可将 `MoveWorksheetAxis` 放入 `ApplyCommands`，使用预期修订和幂等键提交。

```csharp
// 将第 2、3 行移到原第 6 行之前。移动后的行号是 4、5。
ExcelSdk.MoveRows(session, sheetId, firstRow: 1, count: 2, insertBefore: 5);
// 将原 B 列移到原 A 列之前。
ExcelSdk.MoveColumns(session, sheetId, firstColumn: 1, count: 1, insertBefore: 0);
```

跨表公式、绝对引用及命名公式按剪切插入规则更新。表格列定义和筛选条件随数据重排，图表、备注和尺寸随锚点移动，条件格式与验证规则随适用区域移动。合并单元格、固定数组和透视表输出需要整体移动，移动会拆开仍需连续的范围时，操作整体回退。

## 工作簿和工作表编辑保护

`SetWorkbookProtection`、`SetWorksheetProtection` 和 `SetWorksheetEditableRanges` 通过常规事务提交保护规则。文件和命令仅保存校验值。使用 `SpreadsheetProtectionKey.Create` 从宿主短时持有的密码生成校验信息，或传空校验值启用无需密码的保护。Windows 编辑器提供相同操作以及选区锁定。

`ExcelSdk.RemoveWorksheetProtectionAsync` 和 `ExcelSdk.RemoveWorkbookProtectionAsync` 在本地验证密码，避免把密码放入文档命令。支持经典 XLSX 的兼容校验及已支持的标准 SHA 校验。锁定位置返回 `WORKSHEET_PROTECTED`，未通过的批量操作保留原修订。改变启用状态时清除旧撤销历史。工作表保护约束编辑，文件内容机密性和远程访问控制依赖各自的加密和权限机制。[Microsoft XLSX 实现安全说明](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/ee25665d-67fa-42f9-b08e-f4a54c555a3e)

## Excel 数据整理

`ExcelSdk.PreviewTextToColumns` 预览选区分列，`PreviewDelimitedBytes` 使用选择的 UTF 编码或 GB18030 解析分隔文本。`PreviewRemoveDuplicates` 按所选列查重或保留首次记录。检查预览中的类型转换、歧义值、覆盖区域和 `CanApply` 后，再用 `ApplyCleanup` 对原修订应用整组修改。每次写入有一个撤销点，与日常命令相同地执行编辑保护和数据验证。

## Excel 快速填充

在「数据 → 快速填充」中选择源列和单列目标区域。工作表网格支持 `Ctrl+E`。默认使用目标区域开头连续的可见常量值作为示例，也可明确指定任意有效示例行。支持从源文字提取前后缀或分隔字段、跨列组合、附加示例中的固定文字和调整大小写。推断先匹配所需源片段最少的规则，再比较规则中固定文字的长度。使用内容和长度不同的多行示例可以区分按长度截取和按分隔符提取，也可以区分两个可能的源列。

`ExcelSdk.PreviewQuickFill` 使用固定修订，源列与示例行索引从零起。结果包含 `Status`、可选择的 `Candidates`、实际发生的写入及覆盖计数，以及显示不同预测的样本行。匹配规则若在整个可填写区域给出相同值，预览只保留一个结果。现有非示例值默认跳过。明确选择 `allowOverwrite: true` 后，已有值的覆盖也纳入预览。筛选或隐藏的行、示例单元格和缺少可用源文字的行保留原值。目标保留格式，输入作为文字写入，包括前导零和以等号开头的文字。

```csharp
var preview = ExcelSdk.PreviewQuickFill(workbook, sheetId,
    new CellRange(new(0, 1), new(49, 1)), sourceColumns: [0], exampleRows: [0, 1]);

if (preview.Status == WorksheetQuickFillStatus.Ready && preview.CreatePlan(0).CanApply)
    ExcelSdk.ApplyQuickFill(workbook, preview, candidateIndex: 0);
```

`Ambiguous` 时，把候选样本交给用户选择，或补充示例后重新预览。`NoMatch` 与 `LimitReached` 提供 `Message`，可据此修改示例或缩小区域。一份预览最多处理 20,000 行、8 个源列和 32 个示例。应用经过编辑保护、数据验证和修订冲突检查，写入一次可撤销的命令。 [无界面 SDK 示例](../samples/Jalium.Works.Sdk.Headless/ExcelQuickFillExample.cs)

## Excel 分隔文本

`ExcelSdk.PreviewDelimitedImport` 按指定修订预览源字节。编码为空时使用 BOM 或 UTF-8。可手选 UTF-8、UTF-16、GB18030 或 Windows-1252。分隔符为空时探测逗号、制表符、分号和竖线，也可指定单字符。解析保留引号中的分隔符、双引号和换行。

默认按文本导入。自动推断使用所选地区的小数格式、ISO 日期和逻辑值。给指定列设置日期类型后也接受该地区的完整四位年份日期格式。前导零、超过 15 位数字及转换失败的原值保留为文本。仅选为公式的列会解释以 `=` 开头的非空公式。首行标题始终按文本导入。空字段会清空目标，覆盖已有内容需要显式允许。

```csharp
var options = new WorksheetDelimitedImportOptions(CultureName: "de-DE",
    DefaultType: WorksheetDelimitedColumnType.Automatic,
    Columns: [new(0, WorksheetDelimitedColumnType.Text), new(2, WorksheetDelimitedColumnType.Date)]);
var plan = ExcelSdk.PreviewDelimitedImport(workbook, sheetId, new CellAddress(0, 0),
    csvBytes, "sales.csv", options);

if (plan.CanApply)
    ExcelSdk.ApplyDelimitedImport(workbook, plan, Guid.NewGuid(), "import");

var history = ExcelSdk.GetDelimitedImports(workbook);
await ExcelSdk.WriteDelimitedAsync(workbook, sheetId, output,
    new WorksheetDelimitedExportOptions(Delimiter: ';', CultureName: "de-DE"));
```

预览报告实际读取的编码、分隔符、原值与转换结果。应用时校验工作簿修订，把单元格与导入记录提交为一次可撤销编辑。XLSX 和 JWORK 保存源文件名、SHA-256、导入区域、地区和逐列类型。记录窗口保留最近至多 32 次导入，最多合计保留 32,768 项列设置。单次导入支持 4 MiB 源文件和 200,000 个字段。

`WriteDelimitedAsync` 从指定可见工作表和修订导出。默认输出带 BOM 的 UTF-8，公式单元格写入计算结果，可能被其他编辑器解释为公式的普通文本加前导单引号。可显式选择写入公式代码、取消文字保护或切换输出编码和分隔符。导出流不更改工作簿语义和导入记录。

## Excel 数据卡片

`WorksheetRichValue` 保存显示名称、类型、字段、可选的来源版本和图片。名称与文本字段始终按字面值读取。用 `ExcelSdk.CaptureDataCard(book, sheetId, range)` 可以把两行普通单元格捕获为本地记录，首行是字段名，下一行的首个值是显示名。创建后修改原表不会改变快照。用 `WorksheetRichValue.Image(picture, altText)` 创建格内图像，`CellDataCard` 可在 Jalium 宿主中独立显示其 `Value`。

```csharp
var a1 = new CellAddress(0, 0);
var b1 = new CellAddress(0, 1);
var card = new WorksheetRichValue("春茶", "茶品",
    [new("单价", FormulaValue.Numeric(98)), new("在售", FormulaValue.Boolean(true))],
    new WorksheetValueSource("inventory", "tea-17", "v1"));
var changed = ExcelSdk.SetRichValue(session, sheetId, a1, card, session.GetSnapshot().Revision);
ExcelSdk.InsertRichValueField(session, sheetId, a1, "单价", b1, changed.Revision);
```

`SetRichValue` 会替换目标内容并保留单元格样式。传入 `null` 可显式转换为文字。`InsertRichValueField` 只写入空白位置。`FIELDVALUE` 支持单个单元格引用和文本字段名，字段名忽略大小写，缺少字段返回 `#FIELD!`。公式可引用其他工作表上的实体。当前支持文本、有限数字和逻辑字段，不支持任意嵌套字段、点号语法或数组字段。

`ExcelSdk.GetDataCard`、计算、打开、打印和保存只读取缓存。宿主选择实现 `IExcelRichValueProvider` 的提供器后，显式调用 `PrepareRichValueRefreshAsync`。文档中的提供器名、实体标识和其他字段都属于不可信输入。宿主自行限定允许访问的服务，凭据留在宿主。每次读取走 `session.SourceAccess`，授权记录使用工作表标识，审核位置为单元格地址。未授权、取消或发生修订冲突时不写入。服务不可用时可继续显示 `Cached`，`Replacement` 为 `null`。检查 `HasChanges` 和新旧版本后调用 `ApplyRichValueRefresh`，只可在原会话、原修订提交。[可运行样例](../samples/Jalium.Works.Sdk.Headless/ExcelRichValueExample.cs)

JWORK 和 XLSX 可以重开受支持的字段、图片与来源快照。XLSX 使用[丰富数据记录和结构](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/9058338f-cf3b-4a7b-8f84-622e180eacc5)、[本地图像](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/aac1e2a6-7072-4e66-b1de-f20b8bf63318)和[图像关系](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/538fba50-f966-4ee4-9246-db304016e074)。拥有服务编号和区域的[链接实体](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/f6d5974e-b5ab-4108-b155-1f37a0500fa8)带有核心标识。普通本地卡片使用自定义类型，版本及预览图等扩展键供 Works 读取。未提供版本时，`snapshot-` 前缀表示本地文件记录的摘要。其他应用对自定义类型的显示及刷新能力可能不同。

工作簿最多容纳 10,000 个丰富数据单元格、200,000 个字段、8,388,608 个 UTF-16 代码单元和 32 MiB 的内嵌图片。每张卡片最多 128 个字段。旧文件的未知服务属性、公式图片和扩展仅随原件保留，转换前检查 `XLS-RICHVALUE-PRESERVE`。导出 ODS、CSV 或 TSV 前，`PreviewSave` 分别列出 `XLS-RICHVALUE-ENTITY`、`XLS-RICHVALUE-FIELDS` 和 `XLS-RICHVALUE-IMAGE`。

## Excel 公式审计

`ExcelSdk.AuditFormulaAsync` 根据工作表、单元格和指定修订返回直接及间接引用、从属项、实际求值步骤、错误源格及循环路径。整行整列引用保留为范围，步骤沿实际求值分支记录，受保护的隐藏公式遵守工作表权限。超出预算时结果包含限制标记。外部工作簿数据未纳入追踪。[只读公式审计示例](../samples/Jalium.Works.Sdk.Headless/FormulaAuditExample.cs)

`PV`、`FV`、`PMT`、`NPER`、`IPMT`、`PPMT` 和 `RATE` 支持固定周期利率与摊销。`NPV`、`IRR`、`MIRR`、`XNPV` 和 `XIRR` 处理有序现金流。给定不同初始值时，`IRR` 可收敛到不同的根。日计现金流使用工作簿日期序列与 365 日折现，迭代不收敛时返回 `#NUM!`。[财务函数示例](../samples/Jalium.Works.Sdk.Headless/FinancialFormulaExample.cs)

支持相关系数、线性回归、协方差、方差、标准差，及 `NORM.DIST`、`NORM.S.DIST`、`NORM.INV`、`NORM.S.INV` 和兼容旧名。配对输入按照原位置比较，每侧引用最多处理 100,000 个位置。正态分布下尾按数值精度保留，示例验证 `NORM.S.DIST(-8,TRUE)` 的 XLSX 往返。 [统计函数示例](../samples/Jalium.Works.Sdk.Headless/FinancialFormulaExample.cs)

## Excel 大纲和分类汇总

`ExcelSdk.GetOutline` 与 `SetOutline` 读取或提交指定工作表的大纲。分组索引从零开始，支持行列嵌套、独立折叠和汇总位置。`InsertSubtotals` 对连续类别分组插入可追踪的原生 SUBTOTAL 公式，并生成对应大纲。`GetVisibleSelection` 投影可见的原始行列，计入手动隐藏、筛选和折叠结果。[大纲示例](../samples/Jalium.Works.Sdk.Headless/WorksheetOutlineExample.cs)

## Excel 工作表图表

`ExcelSdk.CreateChart` 用工作表选区建立图表，提交 `SetWorksheetChart` 写入、更新或删除。支持柱形图、条形图、折线图、面积图、饼图、环形图、散点图、气泡图、雷达图和组合图。`ExcelSdk.CalculateChart` 从选定修订读取源值，支持范围、跨表引用、命名区域和结构化表。引用公式与图表缓存分别保存，无法读取某系列的源数据时，结果保留已有缓存与提示。使用 Jalium 的宿主可给 `WorksheetChartView` 绑定投影并替换其模板。

`WorksheetChartFormatting` 携带坐标轴范围、步长、对数基底、网格、图例位置、数据标签和辅助阅读描述。`WorksheetChartSeriesFormatting` 携带颜色、线性趋势线及固定值、百分比或标准差误差线。XLSX 和 JWORK 保留受支持的设置，图表显示可沿用源单元格数字格式或使用显式格式。[Excel 图表格式样例](../samples/Jalium.Works.Sdk.Headless/ExcelChartFormatExample.cs)

### 图表设计与模板

选中图表，打开「格式与分析」。预览区会随系列配色、坐标轴、标签和数据表设置更新。点「应用更改」一次提交。新建图表时可先设计再插入。

- 「海蓝」「松绿」「鸢尾」「陶土」按系列分配颜色，「恢复自动配色」清除显式系列色。趋势线、误差线、数据和引用保持不变。饼图、环形图和透视图不提供这组系列配色。
- 柱形、条形、折线、面积和组合图支持「在图表下方显示数据表」。图例标记、外框、横线和竖线可分别开关。普通分类图的表头对齐数据点，条形图和日期轴保留独立刻度。小尺寸下会提示放大，过长数值显示为 `###`。SDK 可读取完整内容。
- 「另存模板」可将当前草稿保存为 `.crtx`。「载入模板」先预览，确认后再应用。模板包含图形、系列样式、坐标轴设置、图例、数据表、标签和支持的分析设置。图表及轴标题、可访问说明、系列名称、工作表引用和缓存不会写入模板。目标图表保留自己的标题、说明、位置、标识和数据来源。自定义数字格式中的文字会作为样式保留。
- 普通图表的系列样式按位置循环使用，组合图模板要求系列数相同。气泡与散点图需要同类型模板，饼图与环形图需要单个系列。模板可携带各组的堆积方式。透视图和外链工作簿模板待支持。模板读取上限为 8 MiB。高级主题、字体、预览图等附加部件不会复制到目标文档，遇到附加样式时可查看 `HasUnsupportedStyles`。

以下示例把图表的配色和数据表保存为可跨工作簿使用的模板，再分别读取显示文本和原始数值。

```csharp
ExcelSdk.SetChartPalette(session, sheetId, chartId, WorksheetChartPalette.Ocean);
ExcelSdk.SetChartDataTable(session, sheetId, chartId,
    new WorksheetChartDataTable(ShowLegendKeys: true, VerticalBorders: false));

byte[] bytes = ExcelSdk.CaptureChartTemplate(session, sheetId, chartId).ToCrtx();
var style = WorksheetChartTemplate.FromCrtx(bytes);
var revision = destination.GetSnapshot().Revision;
ExcelSdk.ApplyChartTemplate(destination, targetSheetId, targetChartId, style, revision);

var chart = ExcelSdk.CalculateChart(destination, targetSheetId, targetChartId);
var table = chart.GetDataTable(CultureInfo.CurrentCulture);
if (table.CategoryCount > 0 && table.SeriesCount > 0)
{
    Console.WriteLine($"{table.Category(0)} · {table.SeriesName(0)}  {table.Value(0, 0)}");
    int point = table.PointIndices[0];
    if (point < chart.Series[0].Values.Points.Length)
        Console.WriteLine(chart.Series[0].Values.Points[point].Value);
}
```

`GetDataTable` 返回当前修订的只读视图。表格按可见类别排列，反向类别轴也会反向排列。显式数据标签的格式只影响图上的标签，表格继续沿用各自源格的数字格式。修改工作簿后，重新调用 `CalculateChart` 取得新修订。用 `SetChartDataTable(..., null)` 可移除表格。XLSX 使用原生 `c:dTable`，JWORK 保留设置，ODS 的导出预检会提示此项简化。

Jalium 宿主可通过 `ExcelEditor.CaptureChartTemplate()` 和 `PreviewChartTemplate(template)` 操作已打开窗格的草稿。面板、网格、PDF 与 PNG 共用绘图逻辑。

[可运行示例](../samples/Jalium.Works.Sdk.Headless/ExcelChartTemplateExample.cs) · [Excel 图表数据表](https://support.microsoft.com/en-us/office/excelexp/show-or-hide-a-chart-legend-or-data-table) · [DrawingML 数据表结构](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.charts.datatable?view=openxml-3.0.1) · [Excel 图表模板](https://support.microsoft.com/en-us/excel/save-a-custom-chart-as-a-template)

### 堆积图与百分比堆积图

柱形、条形、折线和面积图共用 `WorksheetChartGrouping`。在 Excel 的「插入 → 图表」中用「系列排列」切换普通、堆积和百分比堆积。修改后的预览使用当前修订，点击「应用更改」后提交。组合图中，先在「数据系列」选择一列，同一侧坐标轴上同图形的系列会一起切换。把某一列改到另一组时，它继承新组的排列方式。

```csharp
var revision = excel.GetSnapshot().Revision;
ExcelSdk.SetChartGrouping(excel, sheetId, chartId,
    WorksheetChartGrouping.PercentStacked, revision);
var view = ExcelSdk.CalculateChart(excel, sheetId, chartId);
foreach (var segment in view.GetStackedPoints(0))
{
    if (segment is { } part)
        Console.WriteLine($"{part.Value}  [{part.Start}, {part.End}]");
}
```

- 对两条销售渠道和一条目标线，可以用 `SetChartCombination` 给两个系列指定 `new WorksheetComboSeries(WorksheetChartKind.Column) { Grouping = WorksheetChartGrouping.Stacked }`，另一个指定 `new WorksheetComboSeries(WorksheetChartKind.Line, true)`。同图形、同侧的系列需使用相同的排列方式。堆积组使用线性轴且不支持趋势线。
- `GetStackedPoints` 只接受使用堆积的系列，索引和源数据点一一对应。隐藏点、错误值及按间断处理的空白返回 `null`。按零处理的空白占用零高度。反向轴只改变投影方向。独立的日期范围按相同的日期序列值累计，普通类别轴按类别位置累计。
- 柱形、条形以零为起点分别累计正负贡献。折线和面积在前一条曲线上按符号累加。百分比按当前组同一类别中各贡献绝对值之和归一化。整组为零时保持在零点。例如，60、−30 和 10 在百分比堆积柱形图上分别占 0 至 60%、0 至 −30%、60% 至 70%。标签和数据表显示源数值。数值轴默认显示百分比，可指定单独的数字格式。
- 工作簿保留公式、缓存和各系列标识，CRTX 保存排列设置。ODS 对整张图写入标准的堆积和百分比设置。各组排列不同时，Works 用扩展属性保存组别，导出预览会提示其他阅读器可能按普通图显示。
- Word 和 PowerPoint 通过 `SlideChart.Grouping` 设置。桌面端的 `Jalium.Works.Sdk.UI.ChartGroupingPicker` 支持双向绑定 `Grouping`。默认模板使用三个 `WorkButton` 部件 `PART_Standard`、`PART_Stacked` 和 `PART_PercentStacked`，可替换外观。Excel 复制到演示文稿时保留支持类型的排列方式和原始数值。

[完整 SDK 示例](../samples/Jalium.Works.Sdk.Headless/ExcelChartStackExample.cs) · [Office 图表类型](https://support.microsoft.com/en-gb/excel/available-chart-types-in-office) · [DrawingML 柱形分组](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.drawing.charts.bargroupingvalues?view=openxml-3.0.1) · [OpenDocument 图表属性](https://docs.oasis-open.org/office/v1.1/OS/OpenDocument-v1.1.pdf#page=686)

### 组合图与次坐标轴

选中带表头的月份、营收和毛利率三列，打开「图表」，选择「组合图」。默认用柱形绘制营收，用右轴折线绘制毛利率。增加数值列时，最后一个系列默认使用右轴。取消「首列作为类别」后可直接使用两列数值。

在预览下方选择系列，指定柱形、折线或面积，再决定是否使用右侧次坐标轴。打开「格式与分析」，选择「次坐标轴 · 右」调整标题、范围、单位、对数底数、方向、网格与标签格式。毛利率的原始数值若为 0.25，可使用 `0%` 显示为 25%。切回「数据与位置」检查预览，点「插入图表」或「应用更改」提交。两侧刻度分别计算，图例注明归属。仅使用左轴时各系列共用刻度。

以下示例把现有两系列柱形图改为双轴组合图。两个系列按 ID 赋值，图表位置和数据绑定保持不变。

```csharp
var revision = session.GetSnapshot().Revision;
var chart = ExcelSdk.CalculateChart(session, sheetId, chartId, revision).Chart;
var series = new Dictionary<Guid, WorksheetComboSeries>
{
    [chart.Series[0].Id] = new(WorksheetChartKind.Column),
    [chart.Series[1].Id] = new(WorksheetChartKind.Line, SecondaryAxis: true)
};
var margin = new WorksheetChartAxis("毛利率", Minimum: 0, Maximum: 1,
    MajorUnit: .25, NumberFormat: "0%", LinkNumberFormat: false);
ExcelSdk.SetChartCombination(session, sheetId, chart.Id, series, margin, revision);
```

- 新建时将 `WorksheetChartKind.Combo` 传给 `ExcelSdk.CreateChart`。每个 `WorksheetChartSeries.Combo` 记录图形及轴归属。`WorksheetChart.HasSecondaryAxis` 由系列计算，`WorksheetChartFormatting.SecondaryValueAxis` 为空时右轴自动定标。
- `SetChartCombination` 可转换普通柱形、折线、面积图，也可更新现有组合图。须指定全部系列，保留至少一个左轴系列，并使用至少两种图形或分用两侧坐标轴。省略右轴选项时保留现有设置。移除最后一个右轴系列时清除该轴设置。每次成功提交可整体撤销。
- 普通图表最多 12 个系列，每个系列最多 1,024 个点。组合图共享一条类别轴或日期轴，面积图层位于柱形和折线之后。默认跳过隐藏行，空白可显示为间断或零，错误值始终断开折线。对数轴仅绘制正值。
- XLSX 用原生图表分组和轴引用存储，按原始系列顺序恢复。JWORK 保存可编辑模型。ODS 支持连续区域、各系列图形、轴归属、标题和常用刻度，显式轴数字格式等会在导出预览中提示简化。透视组合图及独立的第二条横轴仍待支持。

[跨平台示例](../samples/Jalium.Works.Sdk.Headless/ExcelComboChartExample.cs) · [Excel 图表类型](https://support.microsoft.com/en-us/excel/available-chart-types-in-office) · [OOXML 图表结构](https://raw.githubusercontent.com/QtExcel/ecma-376-5th/HEAD/ECMA-376/OfficeOpenXML-XMLSchema-Transitional/dml-chart.xsd)

### 气泡图与雷达图

在工作表中选中带表头的数据区域，打开「图表」并选择类型。窗格直接预览源数据。修改大小映射、缩放或雷达样式后，点「插入图表」或「应用更改」提交。切换已有图表的类型会保留图表 ID，撤销可恢复原来的绑定和样式。

| 图表 | 列顺序 | 可编辑选项 |
| --- | --- | --- |
| 气泡图 | X、Y、大小。多个系列共用第一列，每增加一个系列再加一对 Y、大小列 | 按面积或直径映射，缩放 0% 到 300%，显示负值，标注大小 |
| 雷达图 | 类别、系列一、系列二等，至少三个可见类别 | 轮廓、带数据标记、填充，径向刻度范围，网格和方向 |

例如 A 列为单价，B 列为销量，C 列为销售额。用下列代码创建按销售额调整面积的气泡图。第一行为标题，第二至六行为数据。

```csharp
var sheet = ExcelSdk.GetDocument(session).Sheets[0];
var chart = ExcelSdk.CreateChart(session, sheet.Id, new(new(0, 0), new(5, 2)),
    WorksheetChartKind.Bubble, "销售额") with
{
    Bubble = new WorksheetBubbleOptions(ScalePercent: 115),
    Formatting = new(DataLabels: new(false) { ShowBubbleSize = true })
};
session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
    Guid.NewGuid(), "sales", [new SetWorksheetChart(sheet.Id, chart.Id, chart)]));
var projection = ExcelSdk.CalculateChart(session, sheet.Id, chart.Id);
Console.WriteLine(projection.CountBubbles());
```

`WorksheetChartSeries` 中的 `Categories`、`Values`、`BubbleSizes` 分别是 X、Y 和大小。三列引用可以独立编辑。按相对位置对齐各列，忽略无效坐标、缺失大小和零大小。负值默认不绘制，启用 `ShowNegative` 后按绝对值绘制空心圆。所有系列共享大小比例。引用不可用时可从对应向量的缓存读值，检查 `projection.HasWarnings` 和 `BubbleSizes.UsesCache` 判断是否发生回退。透视图不支持数值 X 轴。

雷达图使用 `WorksheetChartKind.Radar`，可将 `RadarStyle` 设为 `WorksheetRadarStyle.Filled`。隐藏的类别默认不占角度。缺失值会断开轮廓并跳过该系列的填充，可选择将空白格绘为零。雷达图不支持趋势线或误差线。

XLSX 写入可编辑的原生 `bubbleChart` 和 `radarChart`，JWORK 保存绑定和样式。ODS 支持连续区域，气泡的自定义缩放、负值和直径映射等选项会在导出预览中提示简化。编辑器、PDF 和 PNG 共用图表几何。 [完整示例](../samples/Jalium.Works.Sdk.Headless/ExcelBubbleRadarExample.cs) · [Excel 气泡图数据排列](https://support.microsoft.com/en-us/excel/present-your-data-in-a-bubble-chart) · [OpenDocument 1.3 第 11.13 节](https://docs.oasis-open.org/office/OpenDocument/v1.3/os/part3-schema/OpenDocument-v1.3-os-part3-schema.pdf#page=227)

## Excel 个人筛选与协作

`ExcelPersonalView` 记录一个工作表的区域筛选和各结构化表格的列条件。使用 `CreatePersonalView` 从当前工作簿捕获视图，使用 `SetPersonalFilter` 获得带新条件的视图。宿主按用户和窗口分别持有这些不可变对象，不要将筛选条件写入共享修订。

下面的工作表以第一行作为表头，第 B 列为区域。行列 API 使用从零开始的下标。

```csharp
var revision = session.GetSnapshot().Revision;
var sheet = ExcelSdk.GetDocument(session, revision).Sheets[0];
var view = ExcelSdk.CreatePersonalView(session, sheet.Id, "华东发货", revision);
var range = new CellRange(new(0, 0), new(6, 5));
var region = new WorksheetFilter(range, [new(1, new WorksheetValueFilter(["华东"]))]);
view = ExcelSdk.SetPersonalFilter(session, view, region, revision: revision);
var rows = ExcelSdk.GetPersonalRows(session, view, revision);
bool visible = rows.IsVisible(3); // 第 4 行
```

传入 `tableId` 时，范围必须与目标表的 `FilterRange` 一致。传入空筛选清除该范围或表格的个人条件。重新调用 `GetPersonalRows` 可使用最新数据。手动隐藏、折叠、切片器和已有高级筛选仍生效。工作表保护、计算预算和表头、表格范围等检查失败时，编辑器暂停该视图并说明原因。普通区域以固定地址为准，源文件缺少坐标历史时，结构调整后请重新核对范围。

桌面快捷键为 `Ctrl+Shift+F7`。每个窗口同一工作表最多新建 16 个个人视图，整个窗口最多 64 个。切换工作表再切回可继续使用，关闭窗口后释放。个人视图只影响网格显示，不改变工作簿级计算结果、打印设置、导出文件或他人的筛选。修改单元格、排序和其他工作簿编辑仍通过普通命令提交。只读会话可在保护规则允许时独立查看。

### 本人撤销和协作者选区

通过 `WorksSession.ApplyCommands` 提交时，从宿主已认证的用户上下文设置稳定的 `ApplyRequest.ActorId`。多人共用同一会话时，以当前修订调用 `ExcelSdk.UndoCellEdit(session, actorId, revision, token)`，重做时用新的修订调用 `ExcelSdk.RedoCellEdit`。两个方法都返回布尔值，找不到该用户的记录时返回 `false`。身份鉴别和授权由宿主负责，不能信任客户端任意传入的用户名。普通 `Undo` 和 `Redo` 仍然按会话顺序处理。

选择性撤销只处理当前会话保留的 `SetCells`、`SetWorkbookCells` 或由这两类操作构成的事务。其他人的后续独立修改会在内存中重放和校验。同一单元格被覆盖、跨越结构调整或配对事务、修订过期、重放结果不一致时，操作报告冲突并保留原状态。共享同步已将历史重新映射到新位置时，按映射后的位置撤销。重新打开文件不会恢复各用户的撤销栈。参见[个人视图与选择性撤销示例](../samples/Jalium.Works.Sdk.Headless/ExcelPersonalViewExample.cs)。

`ExcelSdk.GetSelectionOverlaps(presence, sharedRevision, sheetId, selection)` 只返回同一共享修订、同表且选区相交的其他参与人。桌面协作栏在选区重合时提示姓名和当前单元格的锁定状态。选区提示不授予写入权限，也不锁定他人的编辑。

## Excel 工作表对象与控件

从 XLSX、XLSM 等工作簿打开含控件的工作表，调用 `ExcelSdk.GetEmbeddedObjects`。每一项的 `Object` 给出形状编号、类型、锚点、打印属性和可用的内嵌图片。工作表与固定版式输出共享预览绘制。只有设置为随表打印且可见、有有效锚点的对象会进入常规整表输出。草稿打印和仅打印选区会跳过这些对象。

| 对象 | 显示 | 可确认的操作 | 原组件执行 |
| --- | --- | --- | --- |
| OLE 与链接对象 | 内嵌 PNG、JPEG 或缺图提示 | 查看、定位 | 关闭，不获取链接内容 |
| ActiveX | 内嵌预览或类型提示 | 查看、定位 | 关闭，不装载二进制组件 |
| 复选框、微调按钮、滚动条 | 链接单元格或缓存状态 | 对符合条件的本表链接更新一个布尔值或整数 | 关闭 |
| 其他表单控件 | 标题、缓存或预览 | 查看、定位 | 关闭 |

`CanDisplay` 只说明能否在工作表上定位和显示，`CanUpdateCell` 表示当前链接可以准备变更，`CanExecute` 始终为 `false`。数据验证仍会在提交时执行。以下示例假定已获得工作簿会话、工作表 ID 和用户选中的复选框 ID。

```csharp
var revision = session.GetSnapshot().Revision;
var item = ExcelSdk.GetEmbeddedObjects(session, sheetId, revision)
    .Single(candidate => candidate.Object.Id == objectId);
if (item.CanUpdateCell && item.Object.Control == WorksheetFormKind.CheckBox)
{
    var change = ExcelSdk.PrepareControlChange(session, sheetId, objectId,
        item.Value == 1 ? 0 : 1, revision);
    // Confirm 由宿主实现，显示工作表、目标单元格与写入前后的值。
    if (Confirm(sheetId, change.Target, change.Before, change.CellText))
        ExcelSdk.ApplyControlChange(session, change);
}
```

抓取预览和写入必须使用同一会话、同一修订。工作表受保护、链接存在歧义、动作非空、目标为公式、富值、合并区域、计算区域或其他工作表时，保留只读显示。复选框写入布尔值。微调按钮和滚动条写入范围内的整数，面板加减按钮采用原步长。支持正常撤销和重做。桌面端在「插入 → 对象」中提供相同操作，快捷键为 `Ctrl+Shift+F8`。

### 保存与兼容性

- 保存前用 `session.PreflightSave` 检查目标。可在同格式源包中修补单元格时，保留原有对象、关系和二进制部件，只同步已核对的控件值缓存。原文件若含活动内容，保存的副本仍可能含活动内容。
- 重建另存、跨格式转换无法重建活动组件。`XLS-OBJECT-SOURCE` 提示需要保留原文件，JWORK 重开后只提供被动数据和可用预览。位置或预览受限时还可能出现 `XLS-OBJECT-LIMIT`。读取上限为每表 128 个、每工作簿 512 个对象，内嵌预览总计 24 MiB。
- 读取规则参考微软的 [控件属性部件](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/3d054a6d-4f94-4082-837a-f939fd8d4a45)、[表单控件属性](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-xlsx/8577637a-66c3-485b-ab6e-f8c85689a7c4)、[嵌入对象属性](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.spreadsheet.embeddedobjectproperties?view=openxml-3.0.1)和 [VML 锚点](https://learn.microsoft.com/en-us/dotnet/api/documentformat.openxml.vml.spreadsheet.anchor?view=openxml-3.0.1)。[可执行示例](../samples/Jalium.Works.Sdk.Headless/ExcelEmbeddedObjectExample.cs)用内存中的旧式表单复选框验证回读。

## Excel 高级图表

假设 A1:B7 是阶段、净变动额两列，首行为标题，第 1 项和第 6 项为期初、期末余额。用 `ExcelSdk.PreviewAdvancedChart` 验证选区，再以相同版本提交快照。下面的 `session` 是已打开的 Excel 工作簿。

```csharp
var revision = session.GetSnapshot().Revision;
var sheet = ExcelSdk.GetDocument(session, revision).Sheets[0];
var range = new CellRange(new(0, 0), new(6, 1));
var options = new WorksheetAdvancedChartOptions
{
    Subtotals = [0, 5],
    Description = "从期初余额到期末余额的四项净变动",
    Anchor = new(new(new(0, 3)))
};
var kind = WorksheetAdvancedChartKind.Waterfall;
var preview = ExcelSdk.PreviewAdvancedChart(session, sheet.Id, range, kind, "本期净额", options, revision);
var id = Guid.NewGuid();
ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, range, kind, preview.Title, options, revision);
var retained = ExcelSdk.GetAdvancedCharts(session, sheet.Id).Single(chart => chart.Id == id);
```

`WorksheetAdvancedCharts.Profiles` 按类型提供 `CanCreateSnapshot`、`CanRenderCache` 和选区说明。`PreviewKind` 指出单个对象可用的预览。优先读取原文件通过关系指定的 PNG/JPEG，其次尝试下面的缓存绘制，最后显示原件保留提示。`WorksheetChartView.AdvancedChart` 可放入自定义控件模板。编辑器、图表工作表和固定页共享 `WorksheetChartGeometry.DrawAdvanced`。

| 图表 | 可创建的选区 | 有效缓存的预览 |
| --- | --- | --- |
| 瀑布 | 阶段与有符号金额 | 连接增减项，合计项从零线开始。SDK 的 `Subtotals` 从 0 计数，桌面输入从 1 计数，均跳过标题行 |
| 直方 | 单列数值，`BinCount` 可指定 1–128 组 | 显式组数或组距，默认按样本数平方根向上取整，最多自动分 32 组 |
| 帕累托 | 类别与非负值 | 分类合计降序，右轴标累计占比 |
| 箱线 | 每列至少两个数值，最多 16 列 | 按上下半段中位数计算四分位，支持包含或排除中位数，按 1.5 倍四分位距标记异常值 |
| 树状 | 1–4 列逐级分类与非负权重 | 按累计权重分割矩形 |
| 旭日 | 同树状图 | 按层级逐环分配角度 |
| 漏斗 | 阶段与非负值 | 保持行顺序，条宽正比于数值 |
| 股价 | 日期或标签加最高、最低、收盘，可在最高前加开盘 | 高低区间及收盘标记，四列数值时绘制开收盘实体 |
| 地图 | 只读原件 | 文件内预览，不请求地理服务 |
| 曲面 | 只读原件 | 文件内预览 |
| 三维柱形、条形、折线、面积、饼图 | 只读原件 | 文件内预览 |

类别快照最多 128 行，直方图与箱线图合计最多 4,096 个数值。快照使用选区内所有行的当前计算值，包括隐藏行。单元格变化不会重算图表，修改数据后需要重新创建。缓存预览体现数据关系，原始样式、特殊分箱、扩展系列和不完整数据可能只保留在原件中。不能投影时不会补零或改用无关图片。

`MoveAdvancedChart` 接受新的 `WorksheetChartAnchor`，`RemoveAdvancedChart` 显式删除，均支持预期版本和撤销。支持的被动绘图保存在 `Worksheet.DrawingPassthrough`，原生 XML 部件及其图片独立于预览。XLSX 和 JWORK 持久化这些部件，重建 XLSX 时包内路径与关系编号可能改变。带活动依赖、超出资源限额或不能安全重写的对象仍受保存预检限制。导出 CSV、TSV、ODS 会提示图表信息丢失。

ChartEx 读写遵循微软的 [ChartEx 部件关系](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/5d0d453e-adac-43be-a797-59b9916593dd)、[数据结构](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/8a963284-245d-4c2a-935d-cc6aef448b09)、[系列](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/86df19ea-8e94-49fc-9160-377c1b40b985)和[布局选项](https://learn.microsoft.com/en-us/openspecs/office_standards/ms-odrawxml/1ff5c9ad-828a-4d0c-be72-07754eba3588)。可运行的 Native AOT 示例见 [ExcelAdvancedChartExample.cs](../samples/Jalium.Works.Sdk.Headless/ExcelAdvancedChartExample.cs)。

## Excel 图表工作表

`WorkbookDocument.Sheets` 按标签顺序返回数据表和图表工作表。用 `Worksheet.IsChartSheet` 判断类型。`ExcelSdk.AddChartSheet` 接收独立标签标识、名称和图表，可把 `CreateChart` 从数据选区生成的图表直接传入。用 `MoveChartToNewSheet` 将嵌入图表移至数据表之前的新标签。图表和系列的标识保持，局部地址及名称会限定到原数据表。用 `MoveChartToWorksheet` 将图表移至可见数据表并指定网格锚点，原图表页随同一次提交移除。图表依赖本页局部名称或含有附属绘图时，需要先整理来源数据或绘图才能嵌入。

图表页可用工作表管理 API 复制、改名、移动、更改标签颜色和隐藏。混合编组的编辑预览只列出实际写入的数据表。图表工作表保存原生 XLSX 图表页关系、当前标签和视图信息，桌面默认整图适合画布。页面设置支持纸张、方向、边距、黑白打印及页眉页脚，PDF 和 PNG 使用同一单页版式。 [XLSX 图表工作表结构](https://learn.microsoft.com/en-us/office/open-xml/spreadsheet/working-with-sheets)

## Excel 选择与导航

`WorksheetSelection` 保存多个区域，`CellCount` 统计并集，`Intersect` 和 `Except` 可应用选区掩码。`ExcelSdk.LocateWorksheetSelection` 解析 `A1:B4,D2`、`B:D`、`2:5`、工作表限定地址和区域名称。结果返回工作表标识与选区。`NavigateWorksheetData` 定位同一行或列的下一个数据边界。`SelectSpecialCells` 按 `WorksheetSelectionCriterion` 返回匹配区域。对单个单元格执行定位条件时，常量、公式、空白等条件覆盖当前工作表的使用范围。

`SummarizeWorksheetSelection` 返回选区及参与计算的单元格数量、计数、数值计数、错误数、求和、平均值和最值。默认跳过筛选、折叠或手动隐藏的行列，可传入 `includeHidden: true`。值类型为数字的单元格参与数值统计。文字、布尔值和错误计入非空计数。汇总会标记使用源文件缓存的情况。选择、定位和汇总都使用指定修订。Jalium 宿主可用 `CellGrid.SelectAreas` 设置选区，并从 `SelectionSet` 读取所有区域。 [Excel 定位条件](https://support.microsoft.com/en-us/excel/find-and-select-cells-that-meet-specific-conditions-in-excel) · [Excel 状态栏选项](https://support.microsoft.com/en-us/excel/excel-status-bar-options)

## Excel 迷你图

`ExcelSdk.SetSparklineGroup` 提交折线、柱形或盈亏组。每个目标单元格对应本工作簿中的一行或一列连续源数据。`GetSparkline` 返回指定修订的单格投影，`DeleteSparkline` 与 `DeleteSparklineGroup` 支持单图与整组撤销。网格和固定页面共用轴范围、特殊点与空格规则，原生 XLSX 和 JWORK 保留设置。[迷你图示例](../samples/Jalium.Works.Sdk.Headless/WorksheetSparklineExample.cs)

## 色彩与印前 PDF

在 Word、Excel 或 PowerPoint 中选择“导出 PDF”，文件类型选择“印前 PDF”。选择 sRGB、灰度、专色或 CMYK，核对取样色、每边出血和图片最低分辨率，再打开印前检查。桌面面板一次配置一个源色，SDK 可为同一次输出指定多项。确认保存时使用已检查的 PDF 字节。

```csharp
var options = new PdfPressOptions
{
    Bleed = PdfBleed.Millimeters(3),
    MinimumImageDpi = 300,
    SpotPolicy = PdfSpotPolicy.KeepSeparation,
    Inks = [
        new(new SrgbColor(36, 72, 130), new CmykInk(.8, .52, .12, .04)),
        new(new SrgbColor(224, 104, 32), SpotName: "Sun Orange")
    ]
};
var revision = session.GetSnapshot().Revision;
var result = await session.PreparePressPdfAsync("产品手册", options, revision: revision);
foreach (var ink in result.Report.Inks)
    Console.WriteLine($"{ink.Mapping.Source.Hex} → {ink.Disposition} × {ink.PaintCount}");
foreach (var notice in result.Report.Notices)
    Console.WriteLine(notice.Message);
// 宿主确认检查结果后可调用 await result.SaveAsync(path)。
```

无会话宿主可调用 `DocumentOutput.RenderPressPdfAsync`。导出采用 PDF 1.7，报告提供实际绘制次数、成品尺寸、字体替换与缺字、图片放置分辨率、透明度和墨色处理。PDF/X 认证、总墨量限制、叠印、印刷机 ICC 转换与实际印版校样不在此流程内。

| 项目 | 处理规则 |
| --- | --- |
| sRGB 与透明度 | 使用嵌入的 sRGB 配置作为 PDF 的默认 RGB 色彩空间。[源覆盖合成](https://www.w3.org/TR/compositing-1/#simplealphacompositing)按编码后的通道计算。灰度使用 299、587、114 的千分比权重并保留透明度 |
| 样本 | `DocumentOutput.GetPressColorSamples` 从有限数量的样式中提取候选颜色。报告以实际渲染为准。两个 `SrgbColor` 调用 `Compare` 可以测量最大通道偏差和相同纸色上的 ΔE76，使用 [sRGB 的 D65 白点](https://www.w3.org/TR/css-color-4/#color-conversion-code) |
| CMYK | 匹配向量填充、描边与文字的 RGB 值，按印厂指定的四个 0 到 1 的设备墨量写入。屏幕采用简单减色近似。未匹配的颜色、图片和渐变保留 sRGB |
| 专色 | 按名称写入 [Separation 色彩空间](https://opensource.adobe.com/dc-acrobat-sdk-docs/pdfstandards/pdfreference1.7old.pdf#page=265)，以源色作为满色调替代色。`ConvertToSrgb` 使用替代色并报告，`Reject` 停止导出。透明度与墨量分别处理 |
| 出血 | 页面已有的图文覆盖介质框和出血框。裁切框从四边向内缩进指定的点数。示例的 3 毫米出血会将成品宽和高各缩小 6 毫米。请事先铺好边缘内容 |

[无界面印前示例](../samples/Jalium.Works.Sdk.Headless/PdfPressExample.cs) 检查三种文档的色样、分色结果、出血和替代色。印前设置由 `Jalium.Works.Pdf` 中可替换模板的 `PdfPressSettings` 提供，计算和写入位于 `Jalium.Works.Output`，只依赖 Engine 和 .NET。

## 固定页面环境和字体

Word 使用受支持的静态 TrueType 字体时，`ExportWithEnvironmentAsync` 和 `RenderPagePngAsync` 共用自有 Unicode 双向排序和 OpenType 整形。阿拉伯文保留跨样式连写，阿拉伯文和希伯来文的附标位置由字体表计算。`DocumentOutput.ReadPdfTextAsync` 按原文顺序读取字簇，`DocumentOutput.SearchPdfTextAsync` 返回命中页及选区。Windows 和 Linux 均验证了该流程的 Native AOT 运行。部分南亚和东南亚文字可通过 Windows DirectWrite 兼容路径整形。 [Linux Native AOT 部署](Aot.md)

符合条件的天城文段落按正字法音节换行，连字、半形和重排后的元音符号保留原输入的文本与选区。Windows 使用静态 Nirmala UI，Linux 可通过进程启动时的 `FONTCONFIG_FILE` 使用符合条件的静态 Noto Sans Devanagari 字体。PDF 和 PNG 共用印地文的字形位置和分页。

泰文、老挝文和孟加拉文也可使用托管 PDF 与分块 PNG。泰文和老挝文按字体表叠放声调和元音符号，孟加拉文保留连字、复合元音和连写控制字符。PDF 复制保留原字符，搜索使用实际字形的选区。Windows 验证了 Tahoma、Leelawadee UI 和 Nirmala UI 的常规与粗体，Linux 验证了受控字体目录中的相应静态 Noto Sans 字体。 [泰文 OpenType 规格](https://learn.microsoft.com/en-us/typography/script-development/thai) · [孟加拉文 OpenType 规格](https://learn.microsoft.com/en-us/typography/script-development/bengali)

古木基文、古吉拉特文和泰米尔文也使用托管音节整形。测试对照辅音连写、前置或拆分元音、附标、字距及原文搜索选区，使用 Windows 的 Nirmala UI 和 Ubuntu 的静态 Noto Sans 字体。

调用 `session.ExportWithEnvironmentAsync(stream, title)` 导出生成的 PDF 并获取 `PdfArtifact.Environment`。报告记录布局版本、渲染器、区域、时区、计算时间、字体来源及指纹，并提供基于逐页尺寸和文字基线的布局 SHA-256。要固定计算条件，可传入 `FixedPageSettings`。时区必须和时间戳携带的 UTC 偏移一致。

符合条件的托管 PowerPoint PDF 直接生成 `works-fixed-page-3` 版式摘要，包括旋转文字的原始字形位置。`LayoutOptions.IncludeTextGeometry` 设为 `false` 时，符合条件的 PDF、Excel 和 PowerPoint 文档可通过托管路径读取页面尺寸，沿用页面旋转、裁剪及单位处理规则。启用文字几何时，托管路径也可为符合条件的 Excel 单元格、图表标签和 PowerPoint 水平文字生成单词与坐标。

`FixedPageFontUse.Issues` 区分字体族缺失、样式替换、字形回退和缺字。复现验收可通过 `FixedPageEnvironment.Matches` 比较两个完整环境。超出报告预算时 `FontManifestComplete` 为假。报告保留实际使用的字体信息。

Windows 上，使用受支持的静态 TrueType 字体的 Word 文档可由 .NET 解析本机字体目录，由系统 DirectWrite 核对字体文件和字体集合中的索引。首选字体缺少常用东亚字形时，同一布局器可使用系统选出的本机字体，报告记录 `GlyphFallback` 和实际字体指纹。托管布局同时用于 PDF 和分块 PNG，支持首页、奇偶页及分节页眉页脚。

当完整字体程序超出输出预算且嵌入许可允许时，PDF 仅嵌入使用到的 TrueType 字形及其组合部件。微软雅黑等字体集合可以用同一托管路径输出常规和粗体。字形编号、文字映射和固定布局中的字形位置均保留。

对于兼容的普通 Word PDF，`LayoutAsync` 在默认启用文本几何时也能读取单词、页内矩形和稳定节点 ID。复杂裁剪、书写方向或字形配置继续由完整阅读器处理。

宿主可通过 `FixedPageSettings.FontAssets` 提供已获嵌入许可的 OpenType 字体资源。同名注册字体会参与对应样式匹配，受限嵌入和禁止子集化等字体标记会导致请求失败。已对静态 TrueType 字体验证 PDF 内嵌和可检索文字。字体字节只用于当前导出，报告保存其指纹。多页 Word 可在页面视图中查看与固定版式导出相同的分页。

Linux 上，普通 Word 文本使用符合条件的已注册静态 TrueType 字体时，可用托管代码计算字宽和分页，并仅嵌入使用到的字形。导出报告记录字体来源、集合索引和内容指纹。

Linux 托管排版可从系统及 XDG 用户字体目录匹配已安装的静态 TrueType 和 OpenType CFF 字体。进程启动时也可通过 `FONTCONFIG_FILE` 指定包含绝对字体目录的无替换规则配置。在默认系统配置下，字体缺少东亚字形时可按文字和语言匹配已安装的 Noto CJK 字体。PDF 生成 CFF 字形子集并保留 Unicode 映射，PNG 从同一字形轮廓绘制。默认字体、缺失家族与实际替代样式记录在导出报告中。 [OpenType CFF 规格](https://learn.microsoft.com/en-us/typography/opentype/spec/cff)

托管 Word PDF 和 PNG 按文档编号规则绘制符合条件的编号和项目符号，保留列表缩进和标记对齐。PDF 中的标记可复制，列表的空格或制表符后缀以空格分隔标记与正文。

## 整理 PDF 页面

用 `PdfSdk.GetDocument` 取得 `PdfDocument`，再调用 `PdfSdk.ComposePagesAsync`。每个 `PdfPagePlacement` 包含从零开始的来源索引、从一开始的源页码、可选的顺时针四分之一圈数和裁剪边距。结果是独立 `PdfDocument`，可通过 `PdfSdk.FromDocument` 取得保存会话。页面完整重排保留受支持的直接目标和命名目的地引用。提取和合并涉及书签、链接、批注或表单时，以 `EXPORT_LOSS_BLOCKED` 报告差异，确认后可用 `allowLoss: true` 另存。

托管整理器支持符合条件的 PDF 交叉引用表、交叉引用流、混合交叉引用、对象流、线性化 PDF、带前导数据的文件及无签名的增量版本。整本重排可保留书签、命名目的地、链接、表单、标签、图层、印前分色组及原始流数据。裁剪边距按原页面坐标解释，完整重排保留页面单位。提取和多来源合并可保留有效的 PDF 2.0 版本、兼容扩展声明及页面级 XMP、视口和色彩输出配置。PDF 1.7 合并中的冲突扩展声明通过 `PDF-EXTENSIONS` 请求确认。提取时移除未签名文件的独立验证资料通过 `PDF-VALIDATION-DATA` 请求确认，移除印前分色关联通过 `PDF-STRUCTURE` 请求确认。接受表单损失后，符合条件的动态 XFA 文档提取其静态 PDF 页面。所选页没有静态内容时，输出对应空白页。整理器会报告超出支持范围的结构，并拒绝重写带签名或认证权限的文件。

使用 `/Extends` 关联对象流的 PDF 在符合条件时支持托管页数读取、文字提取、搜索和按原字节复制。页面提取、合并和重排移除对象流集合关联前会通过 `PDF-OBJECT-STREAM-COLLECTIONS` 请求确认。

采用单修订版本和经典交叉引用表的符合条件的 LibreOffice 混合 PDF，可在完整重写中保留嵌入的 OpenDocument 源文件和附件关联。原始 `DocChecksum` 有效时会重新计算，原始校验失效时会保持该状态。提取或合并会先提示确认移除可编辑源文件。

调用 `PdfSdk.ReadNavigationAsync(session, revision, cancellationToken)` 可在无界面应用中读取多级书签和命名目的地。托管路径支持 PDFDocEncoding、带 BOM 的 UTF-16BE 和符合条件的 PDF 2.0 UTF-8 字符串。目标页码从 1 开始。`Left` 和 `Top` 使用裁剪及旋转后页面左上角为原点，按页宽和页高使用 0 到 1 的比例。外部动作会保留书签标题，页内跳转目标为空。

## PDF 页面链接

`PdfSdk.ReadPageLinksAsync(session, pageNumber, revision, cancellationToken)` 读取指定修订和一基页码上的可见链接。加密文件先用 `PdfSdk.AuthorizeAsync` 取得 `PdfReadAccess`，再调用 `access.ReadPageLinksAsync(pageNumber)`。链接可用于授权阅读，正文复制仍按文件权限执行。

`PdfPageLink` 包含可读名称、当前修订的批注地址、内部 `Destination` 或外部 `ExternalUri`。`Regions` 采用旋转和裁切后的页面坐标，左上角为原点。换行或双向文字可能有多个多边形，`PdfPageLinkRegion.Contains(x, y)` 可判断每块区域。缺少有效四边形时使用链接矩形。 [PDF 链接区域定义](https://pdf-issues.pdfa.org/32000-2-2020/clause12.html#12565-link-annotations)

自定义 `PdfReader` 模板可在页面预览上方放置 `PART_PdfPageLinks`（`PdfPageLinksPanel`），并绑定 `TemplateState.PageLinksVisibility`。每个链接通过 `PdfPageLinkButton` 的 `LinkGeometry` 模板属性绘制焦点和悬停样式。内部跳转由阅读器处理。外部链接激活时触发 `ExternalLinkRequested`，由嵌入应用处理目标地址。

## PDF 批注

`PdfSdk.ReadAnnotationsAsync(session, pageNumber, revision)` 从指定页读取高亮、下划线、便笺、手绘及图章，包括作者、内容和同页回复关系。`PdfAnnotationBox` 使用旋转后可见页的归一化坐标，左上角为原点。地址仅针对当前 PDF 版本，保存或重新打开后应重新读取。

`PdfSdk.EditAnnotationsAsync` 接收添加、回复、更新正文与作者、删除等操作，返回独立 PDF。使用 `PdfSdk.FromDocument` 和 `SaveCopyAsync` 写入宿主控制的文件或流。签名、认证和加密 PDF 的重写会被拒绝。桌面宿主可在 `PART_PdfAnnotations` 放置 `PdfAnnotationPane`，使用模板部件 `PART_AnnotationSurface` 绑定 `TemplateState`，通过 `PageCopySaved` 接收已保存的副本。

## PDF 局部内容替换

`PdfSdk.ReadPageContentAsync(session, pageNumber, revision)` 枚举当前页可替换的文字片段与图片。对象编号只在该页同一修订中有效。`PdfSdk.ReplacePageContentAsync` 用相同修订和对象编号生成独立 PDF 副本。文字替换沿用嵌入字体和字符映射，支持同页同字体中已有的字符，替换前后须保持字符数量及排版位置。图片支持静态 PNG 或 JPEG，并用原有放置尺寸与变换绘制。受口令保护、签名及带语义标签的 PDF 阻止重写。此版本覆盖直接页面操作，复杂嵌套对象和版面重排尚待实现。

桌面宿主可在 `PART_PdfContentEdit` 放置 `PdfContentEditPane`，默认模板通过 `PART_ContentEditSurface` 绑定可替换对象、选区和保存操作。`PdfReader.PageCopySaved` 提供副本路径。[完整示例](../samples/Jalium.Works.Sdk.Headless/PdfContentEditExample.cs)

## PDF 表单

`PdfSdk.ReadFormAsync` 读取字段路径、当前值、支持情况、选项与页面控件位置。`PdfSdk.FillFormAsync` 接收一组 `PdfFormEdit`，验证后写出独立 PDF，保持原文档和字段树，更新相关控件的原生外观。支持受控数值范围和按表单顺序计算的 SUM 与 PRD。XFA、签名和不支持的计算路径返回限制说明。

`PdfFormPane` 的默认模板用 `PART_FormSurface` 绑定 `TemplateState`。宿主可在阅读器的 `PART_PdfForm` 放置该控件，并通过 `PageCopySaved` 取得副本路径。桌面表单可在写入前核对完整路径，已有文件会受到保护。SDK 生成的副本可通过 `PdfSdk.FromDocument` 写入指定文件或流。带复杂文字塑形、富文本和控件旋转的字段外观尚待扩展。

## PDF 扫描文字

Windows 目标的 `PdfSdk.GetOcrLanguages()` 返回系统已安装的语言包。`PdfSdk.RecognizePageAsync` 处理一页原始扫描图，可选择语言和识别用的四分之一圈旋转。需要口令的文档先用 `AuthorizeAsync` 获取授权，再调用 `PdfReadAccess.RecognizePageAsync`。读取原图文字遵循 PDF 的文本提取权限。

结果包含词块、文字行、原 PDF 的 SHA-256 及在可见页上的归一化坐标。可通过 `CorrectLine` 创建带校正的结果，`FindLines` 用校正后的有效文字查找。`PdfSdk.CreateOcrSearchableCopyAsync` 把选定页面的校正文字写入独立 PDF。每页保留原始内容流，并将文字留在对应原图区域。对符合条件的未加密扫描 PDF，托管路径可写入并重新读取本项目生成的文字层，通过 `PdfSdk.SearchTextAsync` 获得匹配位置。已有可提取文字层、带签名、加密及识别结果与当前版本不符的输入会收到诊断。

宿主在 `PART_PdfOcr` 使用 `PdfOcrPane`，默认模板的 `PART_OcrSurface` 接收工具状态。无界面宿主也可传入来自其他识别器的结果，`SourceSha256` 使用确切输入 PDF 字节的十六进制 SHA-256。[搜索层示例](../samples/Jalium.Works.Sdk.Headless/PdfOcrLayerExample.cs)

## PDF 脱敏

`PdfSdk.CreateRedactedCopyAsync` 接收从一开始的页码以及以旋转后可见页左上角为原点的归一化矩形，返回独立 PDF。Windows 重载使用阅读器的系统渲染器。便携重载由宿主提供 `PdfRedactionRenderer`，回调接收固定来源、裁剪与旋转后的物理尺寸及指定像素尺寸，须完整输出左上角原点的 PNG。空区域集可清除文档隐藏数据。受口令保护的源文件会被拒绝。

输出文件以各页处理后的像素重建。会移除原文件的全页文字层、元数据、链接、表单、附件及签名。桌面可在 `PdfReader` 的 `PART_PdfRedaction` 放置 `PdfRedactionPane`，模板使用 `PART_RedactionSurface` 绑定工具状态。写入副本后通过 `PageCopySaved` 返回路径。桌面默认 216 DPI，大尺寸页受位图上限约束。[便携宿主示例](../samples/Jalium.Works.Sdk.Headless/PdfRedactionExample.cs)

## 检查 PDF 数字签名

调用 `PdfSdk.ValidateSignaturesAsync(session, revision, cancellationToken)` 检查当前文档可达的签名字段和认证签名。每条结果分别报告当前文件或早期版本的字节范围、签名完整性和签名者的本地证书链状态。追加的后续内容不会获得早期签名的完整性保证。书页上的签章图形不会生成密码学签名结果。

支持带 SHA-256、SHA-384 或 SHA-512 摘要的分离式 CMS 字节范围验证。链评估使用当前时间和系统信任根，关闭证书下载及吊销检查。可信签名时间、PAdES 合规性以及签名后修改是否符合认证权限仍需专用验证。阅读器可由宿主通过 `PART_PdfSignatures` 放置 `PdfSignaturePane`，默认模板的 `PART_SignatureSurface` 绑定其 `TemplateState`。

## 运行本地包样例

从仓库根目录生成 NuGet 包。样例的还原入口接受本地包目录和 NuGet 源。

```powershell
dotnet pack Jalium.Works.slnx -c Release --no-restore -p:WarnOnPackingNonPackableProject=false -o artifacts/nuget
dotnet restore samples/Jalium.Works.Sdk.Headless --configfile samples/NuGet.Config
dotnet run --project samples/Jalium.Works.Sdk.Headless --no-restore -- artifacts/sdk-example.pdf
dotnet restore samples/Jalium.Works.Sdk.Embedded --configfile samples/NuGet.Config
dotnet run --project samples/Jalium.Works.Sdk.Embedded --no-restore
```
