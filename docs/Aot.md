# Native AOT

Jalium Works 使用 .NET 10 Native AOT 构建 Windows x64 和 Linux x64 的桌面端、CLI 与服务。桌面端使用 Jalium 的原生渲染组件。固定版式输出使用 Works 自有库和 .NET。双向文字顺序和受支持的复杂整形由 Works 托管代码计算，Windows 也可使用系统 DirectWrite。

## 持续验证

[出版物示例](../samples/Jalium.Works.Sdk.Headless/PublisherExample.cs) 重读本地草稿格式，按列名合并两份茶签，检查 PDF 成品尺寸并重开可编辑的 PPTX。核对第二份的批次前导零后，输出 `WORKS_PUBLISHER_MERGE_OK`。

[旧版 PUB 迁移示例](../samples/Jalium.Works.Sdk.Headless/PublisherMigrationExample.cs) 使用合成复合文档，区分文件缩略图和重建页，核对未恢复项、PDF 页数和重开的 PPTX 正文。成功标记为 `WORKS_PUBLISHER_IMPORT_OK`。

[Excel 个人视图示例](../samples/Jalium.Works.Sdk.Headless/ExcelPersonalViewExample.cs) 在内存中筛选订单，核对工作簿快照保持不变。两个操作者分别填写数量后，撤销和重做其中一人的修改，逐格检查另一人的数据。通过标记为 `WORKS_EXCEL_PERSONAL_VIEWS_OK`。

[Excel 工作表对象示例](../samples/Jalium.Works.Sdk.Headless/ExcelEmbeddedObjectExample.cs) 使用内存中的 VML 复选框，核对权限、拟更新的单元格和布尔值，再提交、撤销和重做。保存并重新打开 XLSX 后检查缓存和关联值，生成 PNG。通过标记为 `WORKS_EXCEL_EMBEDDED_OBJECTS_OK`。

[Excel 高级图表示例](../samples/Jalium.Works.Sdk.Headless/ExcelAdvancedChartExample.cs) 在内存中创建帕累托图，移动、撤销和重做后，核对 XLSX 与 JWORK 的原始 ChartEx 数据和预览，输出 PNG。通过标记为 `WORKS_EXCEL_ADVANCED_CHARTS_OK`。

[Excel 数据卡片示例](../samples/Jalium.Works.Sdk.Headless/ExcelRichValueExample.cs) 在内存中捕获一条记录，创建字段公式，显式预览和提交本地提供器的更新。撤销和重做后，程序检查 CSV 导出提示，重开 XLSX、JWORK 并验证离线计算，完成时输出 `WORKS_EXCEL_RICH_VALUES_OK`。

[Word 着重号示例](../samples/Jalium.Works.Sdk.Headless/WordEmphasisExample.cs) 在内存中为中文选区加下点，重新打开 DOCX，核对文字与选区，输出单页 PNG 和 PDF，并撤销编辑。Windows 和 Linux 无窗口示例均要求 `WORKS_WORD_EMPHASIS_SDK_OK`。Linux 桌面通过 Jalium 模板切换五种选项，核对键盘焦点、撤销和重做，要求 `WORKS_WORD_EMPHASIS_DESKTOP_OK`。

[Word 注音示例](../samples/Jalium.Works.Sdk.Headless/WordPhoneticGuideExample.cs) 在内存中验证原文偏移、DOCX、JWORK、ODT、HTML 重开、选区、PNG、PDF 和撤销。两种平台的无窗口示例都检查 `WORKS_WORD_PHONETIC_GUIDE_SDK_OK`。Linux 桌面检查读音预览、无效字号纠正、回车提交、Esc 取消、清除和撤销，要求 `WORKS_WORD_PHONETIC_GUIDE_DESKTOP_OK`。

[资源限制示例](../samples/Jalium.Works.Sdk.Headless/ResourceLimitsExample.cs) 在内存中使用普通文档和静态扩展。无窗口消费者必须输出 `WORKS_RESOURCE_LIMITS_SDK_OK`。示例逐项核对以下结果。

- 文本流超限后，使用正确的上限可以正常打开。大尺寸页面的 PNG 输出超限时不留下部分图片，缩小裁剪区域后可以继续输出。
- 字体清单已有 256 个系列时，新增系列返回 `RESOURCE_LIMIT`。修改已有替换规则仍能正常提交和撤销。
- 外链请求遭拒时没有调用读取器。扩展建议超过字符上限或注册已撤销时，修订及撤销栈均保持原样。

`SdkInputBudgetTests` 补充了非定位流、分段短读、正好达到上限、从非零位置起读和中途取消。服务端的 `eng/Verify-JobResourceQuotas.ps1` 独立检查工作进程资源限制。上述检查不涵盖通用模糊测试或第三方扩展隔离。

可编辑图表剪贴板示例核对工作表计算结果、Word 分栏锚定、配色、替代文字、撤销以及 DOCX 和 PPTX 的内嵌工作簿。示例将演示图表粘回 Excel，编辑独立数据工作表后核对 XLSX 和 JWORK 回读的系列值。Linux X11 桌面验证实际图表预览、取消、两种配色、Excel 图表的源数据定位、源值重绘、原 XLSX 绘图保留和整次撤销。成功标记为 `WORKS_CHART_CLIPBOARD_SDK_OK` 和 `WORKS_CHART_CLIPBOARD_DESKTOP_OK`。 [可编辑图表剪贴板示例](../samples/Jalium.Works.Sdk.Headless/ChartClipboardExample.cs)

可编辑图形剪贴板验证在 Word、PowerPoint 和 Excel 之间传递有文字的图形，检查目标配色、组合转换、撤销以及 DOCX、PPTX 和 XLSX 回读。Linux X11 桌面通过键盘和图形面板复制，验证分页粘贴、图形预览、取消与匹配目标配色。成功标记为 `WORKS_SHAPE_CLIPBOARD_SDK_OK` 和 `WORKS_SHAPE_CLIPBOARD_DESKTOP_OK`。 [可编辑图形剪贴板示例](../samples/Jalium.Works.Sdk.Headless/ShapeClipboardExample.cs)

同一示例还会在已打开的 DOCX 与 PPTX 中追加组合和内嵌数据图表，核对原包保存提示、对象标识和图表数据。Linux X11 从编辑器保存当前 DOCX 和 PPTX，再重开文件确认图形仍可编辑。对应的成功标记为 `WORKS_NATIVE_OBJECT_APPEND_SDK_OK` 和 `WORKS_NATIVE_OBJECT_APPEND_DESKTOP_OK`。

内嵌图表续编示例重开 DOCX 后修改图表类型、数据和标签，重开带扩展的 PPTX 后修改源单元格数据，并比较图表缓存、内嵌 XLSX 与保留的扩展。Linux X11 通过两款编辑器的图表数据窗格应用更改，保存当前文件并读回数值。成功标记为 `WORKS_EMBEDDED_CHART_EDIT_SDK_OK` 和 `WORKS_EMBEDDED_CHART_EDIT_DESKTOP_OK`。

PowerPoint 页序示例重开包含原生扩展和自定义放映的 PPTX，移动整节并改名，比较未修改的幻灯片部件，重开核对页序及放映列表。Linux X11 从幻灯片工具栏后移页面，保存当前文件并核对对象标识和分节归属。成功标记为 `WORKS_NATIVE_SLIDE_ORDER_SDK_OK` 和 `WORKS_NATIVE_SLIDE_ORDER_DESKTOP_OK`。

链接图表的无窗口示例验证来源拒绝、公式结果、PPTX 和 JWORK 的离线缓存、原包数据点更新、换源、嵌入与撤销。Linux X11 桌面验证图表窗格中的来源与时间、刷新后更新画面、嵌入后编辑和撤销。成功标记为 `WORKS_LINKED_CHART_WORKBOOK_SDK_OK` 和 `WORKS_LINKED_CHART_WORKBOOK_DESKTOP_OK`。 [链接图表示例](../samples/Jalium.Works.Sdk.Headless/LinkedChartWorkbookExample.cs)

Word 链接图表示例验证 DOCX 和 JWORK 离线缓存、断链后保留数据、同源刷新与正文修改同时保存，以及原 DOCX 行内标记和图表扩展的保留。Linux X11 桌面从兼容性定位进入图形窗格，检查来源、时间和刷新后的预览，并操作嵌入和撤销。成功标记为 `WORKS_WORD_LINKED_CHART_SDK_OK` 和 `WORKS_WORD_LINKED_CHART_DESKTOP_OK`。 [Word 链接图表示例](../samples/Jalium.Works.Sdk.Headless/WordLinkedChartExample.cs)

无窗口 SDK 打开含受限 SVG 的 PPTX，定位对象，转换为静态图，再核对保存确认、重开和撤销。Linux X11 桌面用实际控件打开会话帮助和兼容窗格，从警告定位到第二张幻灯片，操作保留、取消和确认按钮，核对撤销及原路径的保护。成功标记分别为 `WORKS_COMPATIBILITY_REVIEW_SDK_OK` 与 `WORKS_COMPATIBILITY_REVIEW_DESKTOP_OK`。 [兼容性验证示例](../samples/Jalium.Works.Sdk.Headless/CompatibilityReviewExample.cs)

[FileSourceExample](../samples/Jalium.Works.Sdk.Headless/FileSourceExample.cs) 在 Windows 和 Linux 用 `.eml` 文件名打开 XLSX 流，检查只读状态并重新打开正确命名的副本，输出 `WORKS_FILE_SOURCE_SDK_OK`。Linux X11 桌面验证文件信息、最近记录中的实际格式、组织文件的内存只读快照和失效链接的替换提示，输出 `WORKS_FILE_SOURCE_DESKTOP_OK`。

[DocumentTemplateExample](../samples/Jalium.Works.Sdk.Headless/DocumentTemplateExample.cs) 在 Windows 和 Linux 创建组织模板并渲染首页，修改第一份文档后核对第二份及再次打开的模板，成功输出 `WORKS_TEMPLATE_LIBRARY_OK`。Linux X11 通过桌面模板库检索系统模板、连接组织目录、切换版本、填写必填字段并核对独立文档标签。保存个人模板时先验证名称，再核对源文档修订、保存路径和未保存状态，重新打开模板库后输出 `WORKS_TEMPLATE_GALLERY_OK`。

[ExcelChartStackExample](../samples/Jalium.Works.Sdk.Headless/ExcelChartStackExample.cs) 在 Windows 和 Linux 验证正负贡献、零值、双轴堆积、模板、剪贴板及 XLSX 和 JWORK 重开，成功输出 `WORKS_EXCEL_STACK_OK`。Linux X11 从排列选择器切换两种堆积方式，检查预览与源修订隔离、按轴切换和撤销，成功输出 `WORKS_EXCEL_STACK_PANEL_OK`。演示编辑器通过「插入图表」应用并撤销分组设置，Word 图表面板验证预览和提交，成功输出 `WORKS_EMBEDDED_STACK_PANEL_OK`。

[ExcelChartTemplateExample](../samples/Jalium.Works.Sdk.Headless/ExcelChartTemplateExample.cs) 在无窗口 SDK 中导出并载入 CRTX，给第二张图表套用配色和数据表，验证源值重算、撤销重做、XLSX 与 JWORK 回读和 PDF 输出。Windows 和 Linux 的成功标记为 `WORKS_EXCEL_TEMPLATE_TABLE_OK`。Linux X11 通过 Jalium 控件切换色组与数据表边框，在工作簿修订不变时检查模板预览，输出 `WORKS_EXCEL_TEMPLATE_PANEL_OK` 后继续验证提交和撤销。

[ExcelComboChartExample](../samples/Jalium.Works.Sdk.Headless/ExcelComboChartExample.cs) 在 Windows 和 Linux 上用 SDK 将营收、毛利率和计划值分配给三个图形及左右两轴，验证撤销、重做、源值重算、XLSX 与 JWORK 重开、PDF 导出，成功输出 `WORKS_EXCEL_COMBO_AXES_OK`。Linux X11 桌面验证通过默认模板修改系列、切换左右轴、设置右轴标题和上限，预览阶段输出 `WORKS_EXCEL_COMBO_PANEL_OK`，继续验证插入、再次编辑及撤销。

Windows 和 Linux 的无窗口示例 [ExcelBubbleRadarExample](../samples/Jalium.Works.Sdk.Headless/ExcelBubbleRadarExample.cs) 修改源单元格，重开 XLSX 与 JWORK 并导出 PDF，核对气泡大小的公式缓存和填充雷达图的系列。成功输出 `WORKS_EXCEL_BUBBLE_RADAR_OK`。Linux X11 桌面检查选区预览、气泡缩放、类型切换和撤销，分别检查 `WORKS_EXCEL_CHART_BUBBLE_OK`、`WORKS_EXCEL_CHART_RADAR_OK` 和编辑器生命周期的最终结果。

Windows 和 Linux 的独立 NuGet 消费者运行 `--verify-custom-functions`。它先验证未授权回调不会执行，再检查共享结果、依赖重算和编辑期间的迟到结果，成功时输出 `WORKS_EXCEL_CUSTOM_FUNCTIONS_OK` 和 `WORKS_EXCEL_CUSTOM_GENERATION_OK`。Linux X11 还在实际的 Excel 控件模板中调用运行、清除和取消命令，切换工作簿后核对权限消失，对应 `WORKS_EXCEL_CUSTOM_PANEL_OK` 与 `WORKS_EXCEL_CUSTOM_CANCEL_OK`。

设备会话验证使用 `eng/Verify-ServiceSessions.ps1` 在环回地址启动独立服务和合成身份提供方。无窗口示例通过产品 SDK 走授权码、PKCE 回调、令牌内省、会话轮换和注销。脚本检查缺少多因素认证、错误的签发方或受众、未映射账户、错误的客户端及作用域、失效授权、跨租户操作、服务重启和到期后的拒绝行为。它还核对注销前已经取得的共享访问凭据是否随设备失效，并在停止服务后扫描测试输出。此验证不需要真实账户或外部浏览器。

桌面检查 `WORKS_DEVICE_LOGIN_OK`、`WORKS_DEVICE_LIST_OK`、`WORKS_DEVICE_CONFIRM_OK` 和 `WORKS_DEVICE_PANEL_OK`，覆盖登录控件、当前设备、批量注销取消、单台注销确认和返回文件空间。

桌面验证借助独立配置里的合成图片检查来源读取。打开图片属性时不应产生记录。选择「更新预览」后，`WORKS_SOURCE_PROMPT_OK` 表示模板已显示解析后的来源。`WORKS_SOURCE_REVIEW_OK` 表示已验证拒绝、单次批准、历史切换和关闭面板取消。`WORKS_SOURCE_POLICY_SDK_OK` 来自独立 NuGet 消费者的 `--excel-external-link-sample`，检查宿主批准的本地来源和读取记录。随后验证 XLSX、JWORK 缓存和撤销操作。常规回归测试还用环回服务统计网络请求，检查图片重定向、来源策略和依赖查询。

桌面验收构建使用 `WorksVerifyServiceRecovery=true`。脚本 `eng/Invoke-DesktopProbe.ps1` 在独立配置中启动验证进程。进程内的模拟服务使用合成文档，不读取用户账户或发出网络请求。日志中的 `WORKS_SEARCH_FILTER_OK`、`WORKS_SEARCH_ACCESS_OK`、`WORKS_SEARCH_TARGETS_OK` 分别验证可见计数、只读文字选区和表格及幻灯片定位。三个编辑器的回复检查会核对命中消息在侧栏中完整可见。`WORKS_SEARCH_PDF_PAGE_OK` 和 `WORKS_SEARCH_PDF_ANNOTATION_OK` 分别检查第二页正文高亮、批注标记和回复中的选区。`WORKS_PDF_COMPACT_TOOLS_OK` 检查最小窗口下的工具栏和阅读主题控件。

`WORKS_TAB_RENAME_OK` 验证新建文档首次保存为长文件名后仍可关闭，改名不干扰手动滚动。`WORKS_TAB_OVERFLOW_OK` 检查标签栏能从右端逐项查看左侧文档，再返回原处，保持当前文档和顺序。Linux X11 通过 `WORKS_ACTIVE_TAB_RESIZE_OK` 和 `WORKS_TAB_EDGE_DRAG_OK` 检查缩放窗口、键盘浏览、拖到边缘自动滚动和按 Esc 取消。

`WORKS_SEARCH_EXCERPTS_SERVICE_OK` 验证授权、撤回、跨租户、混合权限和修订变更。`WORKS_SEARCH_VISIBILITY_SERVICE_OK` 在真实 XLSX 上核对可见公式与隐藏公式、行列、定位和摘录。`WORKS_SEARCH_EXCERPTS_OK` 检查同文档两处命中的反向选择、移除后重新编号、清空、返回刷新和打开原文。`WORKS_SEARCH_OUTAGE_OK` 验证检索失败时仍可编辑、保存并重开本地 DOCX。`WORKS_SHARED_CHECKPOINT_OK` 和 `WORKS_SHARED_OFFLINE_OK` 验证离线草稿重开、待确认载荷重放与后续修订确认。

`eng/Verify-Service.ps1` 另行启动真实服务。它暂时独占一份测试快照，验证索引失败时的名称检索、等待和恢复，再检查撤权后摘要、计数及旧定位请求。对应日志为 `WORKS_INDEX_RECOVERY_OK` 和 `WORKS_INDEX_REVOKED_OK`。

桌面验证专用构建开启 `WorksVerifyDisplayRecovery=true`。脚本 `eng/Verify-DisplayRecovery.ps1` 用独立的临时配置启动两次。第一次在文档中写入并选中中英文混排文字，通过 Jalium 调试入口移除当前绘制设备。检查旧目标失效、资源代次前进、诊断记录、恢复副本、选区、撤销重做和 DOCX 重新打开。Linux X11 还从私有窗口读取第一行像素，检查字形、选区高亮和纸面。第二次使用上次保存的软件绘制偏好启动，分离标签并核对两份独立草稿。

日志用 `DISPLAY_RESET` 标明绘制方式和资源代次，用 `DISPLAY_LINE` 记录 X11 像素统计。两次启动完成时分别输出 `WORKS_DISPLAY_RECOVERY_OK`、`WORKS_DISPLAY_SOFTWARE_OK`。草稿验证对应 `WORKS_DISPLAY_CHECKPOINT_OK` 和 `WORKS_DISPLAY_WINDOWS_OK`。普通产品构建不编译设备移除入口。该验证在虚拟运行器上执行，物理显卡、热插拔和混合 DPI 仍需单独验收。

Linux 桌面验证用 X11 键盘和鼠标操作命令面板。在临时配置目录中，通过搜索新建 Word 文档，输入并选中文字，对比工具栏、命令面板、默认键、自定义键和 SDK 产生的文字格式，再逐次撤销。第二次启动沿用相同目录，检查快捷键生效和移除，验证 Excel 冻结首行、PowerPoint 复制幻灯片和分别撤销，再切回 Word 并移动标签。另一个嵌入测试将同一 Word 编辑器依次绑定到不同会话，在四种编辑器上检查旧命令失效。日志中的 `COMMAND_SEARCH_CONFIGURE_OK`、`COMMAND_SEARCH_RESTART_OK` 和 `WORKS_EDITOR_COMMAND_SDK_OK` 分别记录这些检查。

GitHub Actions 在 Windows x64 和 Ubuntu 24.04 x64 使用 `global.json` 指定的 SDK 和锁定的依赖执行回归测试及原生发布。Linux 桌面通过 X11 打开示例工作簿。独立 SDK 示例从本次构建的产品 NuGet 包还原，验证无窗口文档往返和服务调用。Windows 同时发布仅引用 Excel SDK 的嵌入示例。编译与验收文件写入运行器的临时目录，运行结束时清理。 [Native AOT 验证记录](https://github.com/VeryJokerJal/Jalium.Works/actions/workflows/native-aot.yml)

Linux 桌面验证还会在独立的 Xvfb 屏幕上以 96 和 144 DPI 打开同一份 DOCX。测试先检查 Jalium 报告的缩放比例，再拖动标尺、输入磅值、编辑和撤销跨行字段，并在页面视图中点击阿拉伯文字、用方向键选择和复制。保留选区时，测试会打开预览缓存面板，切换节省内存模式，清空缓存并按 Esc 关闭面板，核对画面、选区和修订。测试还会在编辑单元格时缩小表格缓存，核对单元格位置，并逐像素比较图片逐出前后的解码结果。144 DPI 的虚拟显示器由 `xrandr` 设置物理尺寸，Ubuntu 可从 `x11-xserver-utils` 安装该工具。这项验证不覆盖实体显示器之间的窗口移动。

Windows 和 Linux 的独立 SDK 程序通过 `--verify-render-caches` 在单独进程中检查渲染缓存。预热 8 份文件后记录基线，再依次生成、打开和关闭 50 份两页 DOCX 与 50 份单页 PPTX。每份文件使用独立的文档标识和正文。验证会比对位图或 PNG 内容，检查内存回收后 100 个预览或会话弱引用是否全部失效。相对基线，托管存活内存增量上限为 16 MiB，进程驻留内存增量上限为 96 MiB。日志中的 `WORKS_RENDER_CACHE_MEMORY` 记录字节数，`WORKS_RENDER_CACHE_OK` 表示通过。强制回收只用于这项测量，应用内的清理按钮直接释放缓存引用。

本地可运行 `./eng/Verify-NativeAot.ps1 -Target Desktop` 或 `./eng/Verify-NativeAot.ps1 -Target SDK` 做临时验证。用 `-TemporaryRoot` 可指定其他盘上已存在的目录。每次运行使用独立的临时目录。每个程序发布后立即清理编译中间文件，打包后清理打包中间文件。SDK 示例跳过本地的 `bin` 和 `obj`，用完示例包和可执行文件后随即清理。脚本正常结束或报错退出时，清理本轮剩余的验证文件、发布目录和临时 NuGet 缓存。

## 从解决方案发布

安装 `global.json` 指定的 .NET 10 SDK、Visual Studio 的 C++ 桌面工具和 Windows SDK。在具备 x64 工具链的命令行发布。

```powershell
dotnet publish src/Jalium.Works.Desktop -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/desktop-win-x64-aot
dotnet publish src/Jalium.Works.Cli -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/cli-win-x64-aot
dotnet publish src/Jalium.Works.Server -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/server-win-x64-aot
```

服务部署使用服务与 CLI 的各自目录。把 `JALIUM_WORKS_WORKER` 设置为 `Jalium.Works.Cli.exe` 的绝对路径。[部署文档](Service.md)

## 构建独立 NuGet 消费者

源码工作区先构建 NuGet 包。SDK 发行包附带本地源、引用各产品 SDK 的无界面示例和单独引用 Excel 的 Jalium 示例。重新打包后，用 `dotnet restore --force-evaluate` 更新对应示例的包锁文件。

```powershell
dotnet restore Jalium.Works.slnx --locked-mode
dotnet pack Jalium.Works.slnx -c Release --no-restore -p:WarnOnPackingNonPackableProject=false -o artifacts/nuget
dotnet publish samples/Jalium.Works.Sdk.Headless -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/sdk-headless-win-x64-aot
dotnet publish samples/Jalium.Works.Sdk.Embedded -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/sdk-embedded-win-x64-aot
```

业务项目直接设置 `PublishAot` 和目标 RID。使用 Jalium 原生归档的桌面宿主同时启用 `UseJaliumNativeAot`。编辑器的 JALXAML 模板可替换，宿主新增的 CLR 数据绑定需要保留对应属性。当前 Jalium.UI 26.11.1 的框架程序集和窗口代码生成可能报告裁剪、反射或 AOT 告警。[SDK 接入指南](SDK.md)

## Linux x64 桌面

在 Linux x64 安装 `global.json` 指定的 .NET SDK、Clang 和 zlib 开发包。在桌面会话中运行程序。使用系统 XDG Desktop Portal 及当前桌面对应的后端打开或保存文件。Word 编辑器的页面视图、打印预览和打印页面由 Works 自有渲染器输出，打印提交使用 XDG Print Portal。Ubuntu 24.04 的 PDF 阅读和由 PDF 提供的预览需要 `libpoppler-glib8t64`，它会安装所需的 Cairo 组件。可安装 `fonts-noto-cjk` 覆盖中日韩文。 [Jalium.UI 原生平台状态](https://github.com/VeryJokerJal/Jalium.UI/blob/v26.11.1/docs/linux-parity-status.md)

```bash
dotnet publish src/Jalium.Works.Desktop -c Release -p:WorksLinuxDesktop=true -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/desktop-linux-x64-aot
./artifacts/desktop-linux-x64-aot/Jalium.Works eng/compatibility/fixtures/word-report.docx
```

部署时将 `Jalium.Works`、同目录的 Jalium 原生共享库和 `Assets` 一起复制。`WorksLinuxDesktop=true` 为各产品项目选择 `net10.0` 的图形源代码及对应的依赖锁，图形构建默认输出到 `artifacts/linux-desktop`。使用 Windows NuGet 控件的宿主采用 `net10.0-windows10.0.19041.0`，Linux 图形宿主通过 `ProjectReference` 嵌入同一套控件。 [嵌入与换肤](SDK.md#嵌入与换肤)

Ubuntu 24.04 WSL 的 X11 验收覆盖经文件对话框打开 DOCX、保存并重新读取 DOCX 正文、XLSX 原生公式和重算值、PPTX 讲者备注，以及 PDF 文字查找定位与剪贴板复制。引用 Excel 项目的独立 Native AOT 宿主验证了相同模板中的单元格编辑、公式重算和撤销。Wayland 验收在私有 Xvfb 会话中启动 Weston。真实指针事件覆盖栏内排序、拆出窗口、窗口内 Esc 取消、拖离接收区后取消、拒绝目标正文投放和跨窗口合并。验收核对原生拖放完成、空窗口关闭，以及两份工作簿保存后的输入与公式缓存。Linux 桌面 CI 运行这项验收。

## Linux x64 无窗口宿主

使用 `global.json` 指定的 .NET 10 SDK、Clang 和 zlib 开发包进行构建。部署 Ubuntu 24.04 构建产物时需要相容的 .NET 系统库，以及覆盖文档文字的字体。CLI 与服务使用的固定版式渲染器直接读取字体文件。无窗口示例单独引用 SkiaSharp 生成测试素材。 [.NET Native AOT 平台依赖](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)

```bash
dotnet publish src/Jalium.Works.Cli -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/cli-linux-x64-aot
dotnet publish src/Jalium.Works.Server -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/server-linux-x64-aot
dotnet publish samples/Jalium.Works.Sdk.Headless -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/sdk-headless-linux-x64-aot
```

服务环境变量 `JALIUM_WORKS_WORKER` 指向 Linux CLI 的可执行文件绝对路径。WSL 上的无窗口验证属于 Linux 软件环境验证。

### Linux 容器验收

在 Ubuntu 24.04 x64 上，使用 Docker、curl 和 `fonts-liberation` 运行完整的 SDK Native AOT 验收，并加入无窗口容器检查。

```powershell
./eng/Verify-NativeAot.ps1 -Target SDK -CheckHeadlessContainer
```

脚本复用本轮发布的服务和 CLI，通过临时 HTTPS 证书在宿主环回端口提交作业。容器使用按摘要锁定的 Ubuntu 24.04 amd64 官方 `.NET runtime-deps` 基础镜像，以非特权用户运行。只读挂载可执行文件和单份字体，可写状态位于验收临时目录。每轮记录镜像摘要和实际字体 SHA-256，并检查容器内无桌面显示、GPU 设备和 `dotnet`。验收包括可搜索 PDF、同环境重放、裁剪 PNG、有效与损坏输入的文档验证，以及无字体时明确失败且未发布文件。GitHub 的 Linux SDK 作业执行该检查。 [运行时依赖镜像](https://github.com/dotnet/dotnet-docker/blob/main/README.runtime-deps.md)

## 复现验收

```powershell
./artifacts/sdk-headless-win-x64-aot/Jalium.Works.Sdk.Headless.exe artifacts/sdk-calculation.pdf
./eng/Verify-Service.ps1 -ServerPath artifacts/server-win-x64-aot/Jalium.Works.Server.exe -WorkerPath artifacts/cli-win-x64-aot/Jalium.Works.Cli.exe -SdkSamplePath artifacts/sdk-headless-win-x64-aot/Jalium.Works.Sdk.Headless.exe
```

无窗口示例重算工作簿，检查 1904 日期系统、合并区域、条件格式和无效单元格编辑，读回 JWORK 和 XLSX，导出 PDF，并重组页面后查找原文。单独的会话验证 DOCX 书签、链接、图片原始字节与图片 PDF 布局，以及演示表格的事务编辑、PPTX 往返、可搜索 PDF 与辅助功能节点。服务验证通过同一 SDK 客户端提交持久表格版本、正文图片和转换。桌面验收应打开四种示例并交互核查页签、查找和编辑器各自的操作面板。

无窗口与远程示例还验证原生 DOCX 编号、Word 分节、Excel 页面设置、XLSX 结构化表格及会改变 `SUBTOTAL` 的工作表筛选。无窗口示例验证 Word 浮动锚点与 PDF 环绕、Excel 整列依赖和按修订查找，并同时提交 12 个 PDF 导出请求、检查每份文件的可搜索文字。Linux 打包前校验 CLI、服务、示例及其随附文件的摘要。Windows 发行附带逐项覆盖与兼容基准结果。 [兼容基准](Compatibility.md)

无窗口示例还会重开带缓存的原生 DOCX 目录域、校对 GB18030 导入后的 XLSX 文字和前导零、核对指向隐藏页的 PPTX 动作，以及验证旋转后的原生 PDF 高亮坐标和回复关系。

0.22.0 的同一示例重开 DOCX 批注线程和解决历史、核对 XLSX 图表源引用及随源数据修改更新的缓存、验证 PPTX 切换与推进参数，以及校验 AcroForm 字段值、控件坐标和计算结果。

0.23.0 的无窗口示例重开原生 DOCX 修订、验证 XLSX 图表锚点和 PDF 跨页裁切、对 PPTX 和 JWORK 复验可撤销清理，并验证 AES-128 和 AES-256 PDF 的读写权限。独立 Windows 嵌入示例仅引用 Excel 产品包，通过 `ExcelSdk.CreateTheme()` 合并模板，在宿主数据上下文与色板下验证编辑、公式重算和撤销。

0.24.0 的无窗口示例重开原生 DOCX 水印和页面边框、验证 XLSX 备注随行列更新与撤销，并核对 PPTX、JWORK 对象批注和两方修订的冲突证据。Windows 桌面验收覆盖扫描识别、原图定位、校正后查找及表单副本另存。

0.25.0 的无窗口示例验证原生脚注及尾注分页、Excel 页眉页脚字段与图像、PPTX 动画时序和 OCR 文字层的持久化。Windows 桌面验证扫描识别、校正、另存并重开副本，以及复查原扫描图。

0.26.0 的无窗口示例重开带题注和交叉引用的 DOCX、审计指定 XLSX 修订、核对 PPTX 可编辑图表，并检验脱敏 PDF 的像素及原元数据移除。

0.27.0 的示例重开移动章节后的 DOCX、包含行列分组和分类汇总公式的 XLSX，以及独立阅读顺序和逐页排练计时的 PPTX。

0.28.0 的示例核对溢出范围与受阻恢复，重开带分栏和分栏符的 DOCX，并验证 PPTX 与 JWORK 中的嵌入媒体、链接和封面。Word 分栏验证通过无窗口示例的 `--word-columns-sample <输出目录>` 入口运行。

0.29.0 的示例验证名为 LAMBDA 的公式与数组回调、幻灯片多段富文本及与其对应的固定页面、Word 行号和文档网格，以及 PDF 恢复后可编辑的 DOCX 和服务端页级报告。可用 `--word-page-typography-sample <目录>` 与 `--pdf-text-recovery-sample <目录>` 生成独立验收文件。

0.32.0 的独立示例覆盖 Word 编辑保护、Excel 传统 CSE 与动态数组同簿往返，以及 PowerPoint 原生公式和固定页面基线。运行 `--word-editing-protection-sample <目录>` 保存表单验收文档。配置本机 veraPDF 后，可用 `--pdf-tagged-sample <目录>` 验证 PDF/UA-1、跨页阅读顺序、列表、表头、图片替代文字和未改变的页面文字位置。[归档配置](SDK.md#pdf-归档与合规验证)

0.33.0 的独立示例重开 XLSX 迷你图组，验证原生 SVG 矢量和 PPTX 内的三维模型封面，以及 PDF 局部替换后的位置和文字映射。运行 `--word-mail-merge-sample <目录>` 检查原生合并域、分组输出和错误行，运行 `--pdf-content-edit-sample <目录>` 生成可供桌面复核的原件与副本。

0.34.0 的独立示例重开旧 JWORK 的升级副本并校验原件摘要，以 XLSX 重开验证不同初值的内部收益率和固定利率还款。运行 `--notes-workspace-sample <目录>` 检查页面移动后的链接，并用 `--mail-workspace-sample <目录>` 检查 EML 原件、预览和持久草稿。

`--office-authoring-sample <目录>` 使用发布的产品包重开德语公式 XLSX，转换为 ODS 后核对工作簿标识和 OpenFormula 计算结果。示例还重开已校对的 DOCX，并在一次 DOTX 原包保存中改写正文、新增段落和填入原有空白单元格。重开后核对段落标识和样式部件，再转换为 ODT 并编辑和保存表格。示例也验证笔画压力、跨夏令时日历、重复邀请和删除实例的持久性。

0.36.0 的 `--drawing-roundtrip-sample <目录>` 重开 DOCX 图形组和插行后重定位的 XLSX 文本框，检查命中坐标并生成固定页面输出。同一版本的 `--office-authoring-sample` 增加日历后续删除和提醒清除的持久性验收，远程示例解析恢复后修订的搜索命中。`eng/Publish-WindowsArchives.ps1` 按发布的原生可执行文件生成 Windows 归档。`eng/Publish-LinuxAot.sh` 在 Linux 构建、运行并打包无窗口产物。

0.37.0 增加 `--contacts-workspace-sample <目录>`、`--word-chart-sample <目录>` 和 `--excel-chart-format-sample <目录>`。样例分别重开 vCard、带内嵌数据工作簿的 DOCX，以及保存轴和分析设置的 XLSX。远程样例验证所有者可以查询审计，调用者可以预览并下载脱敏诊断。`eng/Verify-ServiceAudit.ps1` 验证真实 HTTP 调用、后台追踪、持久性与审计完整性。

图示由无窗口示例的 `--verify-diagram` 验证。该用例在临时目录内移动节点，核对连接点、布局撤销、保存重开、SVG 文字和 PDF 页数，成功输出 `WORKS_VISIO_SDK_OK`。桌面回归通过 `VisioWorkspace` 编辑形状、新建连接、在窄窗口切换模板、撤销和重做，并验证形状数值与尺寸公式联动。表格关联、阈值配色和解除关联使用 `WORKS_VISIO_TABLE_OK` 标记。批注、回复、位置授权、合并和整批撤销使用 `WORKS_VISIO_REVIEW_OK`。合成 VSDM 的分页预览、确认与撤回、取消后保留原会话和 VSD 阻止分支使用 `WORKS_VISIO_IMPORT_OK`。这些标记是验证脚本的预期输出，具体结果以对应提交的运行日志为准。Linux X11 还通过键盘和指针检查拖动预览、取消、移动和焦点，输出 `WORKS_VISIO_FIELDS_OK`、`WORKS_VISIO_GESTURES_OK` 与 `WORKS_VISIO_DESKTOP_OK`。

0.39.0 的 `--verify-project-schedule` 在无窗口原生样例中验证工作日历、基线、撤销与重开，以及看板移动、检查清单、附件完整性、受限项目和跨项目交付日期，分别输出 `WORKS_PROJECT_SCHEDULE_OK` 和 `WORKS_PROJECT_BOARD_OK`。Linux X11 原生命令验证在 `ProjectWorkspace` 中实际编辑任务、调平资源、取消及提交拖动、筛选冲刺、填写跨项目依赖，验证后重新打开来源文件。检查标记为 `WORKS_PROJECT_SCHEDULE_DESKTOP_OK`、`WORKS_PROJECT_BOARD_DESKTOP_OK` 和 `WORKS_PROJECT_PORTFOLIO_DESKTOP_OK`。项目包布局检查覆盖两个目标的程序集引用、主题、模板和控件归属。

同一原生样例还会转换 Project XML 和 Planner 本地任务集合，检查工期、约束丢失提示和指派，成功时输出 `WORKS_PROJECT_MIGRATION_OK`。Linux X11 桌面在看板上打开迁移预览，切换任务与报告，检查无效文件不会提供另存入口，并核对返回时的原计划和修订号。成功时输出 `WORKS_PROJECT_MIGRATION_DESKTOP_OK`。

0.38.0 增加 `--tasks-workspace-sample <目录>` 与 `--excel-external-link-sample <目录>`。样例分别验证邮件与待办共享完成状态、跨夏令时推进和重启后提醒去重，以及 XLSX 外链离线结果、显式刷新、版本保留和断开撤销。`eng/Verify-ServiceBackup.ps1` 用已发布的服务和工作进程执行停机备份与恢复，然后通过 HTTP 比对历史版本、共享权限、文件制品和审计记录。
