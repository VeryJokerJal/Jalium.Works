# Jalium Works

Jalium Works 是基于 **Jalium.UI 跨平台框架**的原生办公工作区，也是可嵌入其他 .NET 10 应用的办公 SDK。桌面工作区汇集文字、表格、演示、PDF、笔记、邮件、日历、通讯录和待办。开发者可以单独嵌入一个编辑器，也可以直接用 SDK 在后台读取、编辑、计算和转换文档。

[平台支持](#平台支持) · [功能](#办公工作区) · [从源码运行](#从源码运行) · [SDK 接入](#jalium-works-sdk) · [发布与验证](#发布与验证)

## 平台支持

**Jalium.UI 26.11.1** 为 Windows、macOS、Linux 和 Android 提供原生应用宿主。Windows 使用 Win32 与 Direct3D 12，macOS 使用 AppKit 与 Metal，Linux 可运行于 X11 或 Wayland，Android 通过原生 Activity 接入，Linux 和 Android 都提供 Vulkan 与软件渲染路径。依赖属性、数据绑定、命令、资源字典和 JALXAML 模板可在采用对应平台宿主的项目中使用。上游也提供 iOS、iPadOS 和 tvOS 的开发宿主，以及 visionOS 的原生构建路径。各平台和运行时标识的验收范围见上游说明。 [Jalium.UI 平台状态](https://github.com/VeryJokerJal/Jalium.UI/blob/v26.11.1/README.zh-CN.md#平台与项目状态) · [Linux 验证矩阵](https://github.com/VeryJokerJal/Jalium.UI/blob/v26.11.1/docs/linux-parity-status.md)

**Jalium Works 0.38.0** 的发布验证覆盖以下组件。

| Works 组件 | 已验证平台 | 用途 |
| --- | --- | --- |
| 桌面工作区 | Windows x64，Linux x64（X11） | 交互式文档编辑、阅读和个人信息管理 |
| SDK 图形控件 | Windows x64（NuGet），Linux x64（源码引用） | 将产品控件和默认主题嵌入 Jalium 应用 |
| 无窗口 SDK、CLI 和转换服务 | Windows x64、Linux x64，`net10.0` | 批处理、服务部署、文档生成和固定版式输出 |

Linux x64 在 Ubuntu 24.04 WSL 验证。X11 桌面实测保存 DOCX 正文、XLSX 公式与 PPTX 讲者备注，以及打开、搜索和复制 PDF 正文。Wayland 已通过 Weston 启动与窗口呈现验证。Linux 无窗口宿主可以从系统字体目录读取文档字体，也可通过 SDK 注册字体。macOS 和移动端仍待 Works 应用适配与验收。 [构建与部署要求](docs/Aot.md)

## 办公工作区

桌面端提供最近文件、固定、搜索、模板、多标签和恢复副本。顶部斜切文档标签的宽度随标题伸缩，以紫色标出当前文档。实线表示已有文件已保存，单圈长虚线表示已有文件有未保存的修改，单圈短虚线表示文档尚未首次保存。标签栏右侧可新建文档、打开文件或切换已打开的文档。首次启动会生成可编辑样例，方便直接体验各个模块。

按住标签的标题或图标，在标签栏内左右拖动即可调整顺序。拖动预览沿用标签的斜边、标题宽度和保存状态，插入标记显示松手后的位置。标签过多时，靠近标签栏边缘会自动滚动，指针越接近边缘，滚动越快。沿标签栏拖到窗口左右边缘，可以把标签放到最前或最后，水平方向略微越过边缘仍可排序。向上或向下拉离标签栏，或继续拖远，出现「松手打开新窗口」提示后释放，文档就会移到独立窗口。在 Windows 和 Linux X11 上，新窗口的标签对齐鼠标松手位置，并尽量留在显示器的可用区域内。也可以将标签拖到另一个工作区窗口的标签栏，按插入标记放入，或拖到空工作区顶部。未保存的修改和撤销记录随文档移动，拖动中按 `Esc` 取消。也可聚焦标签后按 `Alt+Shift+←/→` 排序，或从更多菜单将当前标签移到新窗口。

从「更多文档操作」选择「退出工作区」，或按 `Ctrl+Shift+Q`，可一次关闭所有窗口。重启时会恢复窗口布局和可恢复的文档标签。单独关闭窗口会把它从下次恢复的布局中移除。

保存时先写入同目录暂存文件，核验长度和 SHA-256 后再替换目标。开启自动恢复时，保存前的工作内容也会写入恢复记录。意外退出后，工作区会核对目标文件，继续打开已保存的文档或载入可继续编辑的恢复副本。[可恢复保存 SDK](docs/SDK.md#可恢复保存)

Word、Excel 和 PowerPoint 的 Office Open XML 文件支持打开密码。用编辑器顶部的锁形按钮设置或更改密码，之后的普通保存会保留保护。重启后，从最近文件重新打开加密文档并输入密码。另存为明文格式或导出 PDF 时会要求确认。 [Office 打开密码 SDK](docs/SDK.md#office-文件打开密码)

重启时可回到上次的活动文档与阅读位置。Word 记住正文位置或分页页码，Excel 记住当前工作表和单元格，PowerPoint 记住所选幻灯片，PDF 记住当前页。四种编辑器都保存缩放，最近的恢复副本也可回到已记录的视图。 [编辑器视图 SDK](docs/SDK.md#编辑器视图)

| 模块 | 主要功能 |
| --- | --- |
| **文字文档** · DOCX、DOCM、DOTX、DOTM、ODT、RTF，可导入 DOC、DOT | 段落与字符格式、多级列表、分节、分栏、页眉页脚和页码。桌面正文显示主表和嵌套表格，双击单元格可就地编辑文字与段落。表格窗格提供横纵合并、拆分、增删行列、按内容或栏宽自动调整、固定列宽、重复表头、整行换页、内边距和垂直对齐。支持目录域、跨段书签、跨文档链接、图表题注，以及批注和修订审阅。交叉引用可指向题注或正文标题，标题引用可显示文字、自动编号或页码。正文图表可编辑数据，保存为原生图表与内嵌 XLSX。固定页面支持中文禁则、标点挤压和中西文间距。 |
| **电子表格** · XLSX / XLSM / XLTX / XLTM / ODS | 稀疏工作表与虚拟网格，支持跨表引用、依赖增量重算、命名公式、查找函数和受支持的动态数组。数字格式可以分别设置正数、负数、零和文本的显示，并使用颜色、区域代码、会计、分数和科学计数。原生格式代码随 Excel 工作簿保存。条件格式支持相对日期、跨表复制规则、色阶、正负数据条及 20 组可逐档自定义的图标。可按值、颜色、条件图标或自定义列表多级排序，支持区域、拼音和笔画顺序。工作表和表格可独立按值、日期、排名、颜色、图标及动态条件筛选。高级筛选可使用条件区域和公式，支持原地筛选及跨表提取唯一记录。汇总随可见行重算。数据验证支持引用列表、自定义公式、输入提示、警告确认及无效数据圈释。原生图表可设置轴刻度、网格、数据标签、趋势线和误差线。 |
| **演示文稿** · PPTX / POTX / PPSX / ODP / PPT（导入） | 管理幻灯片、嵌套对象组合、图像、表格、可编辑图表和讲者备注。演示表格支持合并、拆分、调整行列、旋转文字和单元格内的富文本编辑。支持演示排练、放映计时、切换、基础对象动画和点击跳转，并可编排对象阅读顺序。PPTM、POTM 和 PPSM 保留原有 VBA 项目部件。 |
| **PDF** | 阅读、书签、文字查找和打印预览。可点击页面上的链接，也可用 Tab 聚焦并按 Enter 跳转。打开 Web 或邮件链接前会显示实际地址。可重排、旋转、裁剪、合并及提取页面，支持批注、AcroForm 表单和区域脱敏。配置本地验证器后可核验 PDF/A-2b 和 PDF/UA-1。 |
| **笔记** · JNOTES | 使用层级笔记本组织页面，通过空间画布编排内容。支持带压力墨迹、套索、整笔擦除与对象检索。宿主可接入文字与数学识别。 |
| **邮件** · IMAP、SMTP、EML | 添加多个邮箱账户，按页同步收件箱，可离线查找和导出原件与附件。草稿自动保存，支持通讯录选址、附件、延迟发送和发件箱回执核查。 |
| **日历和通讯录** · ICS、vCard | 日历提供日、周、月和议程视图，支持时区、重复实例编辑和本地提醒。通讯录提供个人分组、组织目录快照、可撤销的重复项合并，以及 UTF-8 vCard 导入导出。 |
| **待办** | 支持我的一天、排期、逾期、子任务、重复截止时间及本地提醒。可将邮件或旗标转为关联待办，邮件和任务页面共享完成状态。 |

在邮件页的「邮箱账户」添加 IMAP 和 SMTP 设置，再选中账户收取邮件。凭证仅在本次应用运行期间使用。草稿可与附件一同加入发件箱，设置延迟后会在应用运行且具备该账户凭证时提交。发送中断时可从发件箱核查服务器的已发送文件夹。 [邮件连接与队列接口](docs/SDK.md#邮箱连接和发件箱)

### 文件空间与共享链接

在「文件空间」连接 Works 服务，可以浏览个人和团队文件。选择文件后打开「版本历史」，可查看只读快照、比较两版的差异，并为有编辑权的版本命名或恢复。恢复会创建新的修订，恢复前的版本仍可打开和再次恢复。离线同步产生的冲突副本也可与原文档的当前修订比较。 [版本化文档 SDK](docs/SDK.md#版本化文档)

选择自己拥有的文件后可打开「管理共享链接」。进入自己管理的文件夹后可选择「共享此文件夹」，分享目录和其中自己拥有的文件，范围涵盖子文件夹。两种链接都可以指定账户、组织或知道链接的人，设置访问权限、有效期和密码，再复制链接。所有者可在同一面板撤销链接。

选中文件后可「保存离线副本」。断开连接或重启后，从「离线文件」打开已保存的修订。重新连接后，「同步离线文件」检查当前账户的文件变化，只传输需要更新的内容。可以移除本机副本释放缓存。普通下载和有下载权限的共享链接都可使用原保存位置继续断开的传输。文件通过完整摘要校验后才出现在目标位置。 [SDK 与缓存说明](docs/SDK.md#断点下载与离线文件)

具有编辑权限的文字文档、工作簿和演示文稿可在「离线文件」选择「编辑」。保存会把工作副本写到本机。重新连接原账户后，使用「同步离线文件」提交修订。原文件已有更新时，服务保留双方内容，并在个人文件中创建可继续编辑的冲突副本。服务端回收文件或撤回权限后，已保存的本机修改仍可打开和另存。 [离线编辑与同步](docs/SDK.md#离线编辑与同步)

文件空间的上传支持断点续传。遇到网络中断、取消或重启时，重新连接原账户后可在「待上传」中继续。服务保留已确认字节，补齐后校验完整 SHA-256，并保存原文件的修改时间和只读属性。 [上传 SDK](docs/SDK.md#断点上传)

文件或文件夹所有者可以通过「委派分享权」授权同组织账户创建链接，并限定分享范围、访问级别、下载权和到期时间。受托账户从「收到的委派」管理自己创建的链接。更新或撤销委派会同时撤销基于原授权创建的链接。 [分享委派 SDK](docs/SDK.md#分享委派)

接收者可在浏览器或桌面「打开共享链接」中浏览目录和查看 PDF 页面预览。指定账户和组织链接使用该服务的账户凭证。授权下载时可取得当前版本文件。获得评论权限后，可以在预览旁选中 Word 段落、Excel 可见单元格或 PowerPoint 可见幻灯片，发表批注并回复。PDF 共享审阅按页定位。网页可发表页级便笺与回复，桌面可在页面上添加高亮、下划线、手绘及图章。提交后生成新的原生 PDF 修订。授权编辑的接收者也可使用桌面编辑器，点击「提交修订」保存到服务。链接撤销或文件移出共享目录后，服务会拒绝旧会话的新请求，编辑器仍保留未提交的内容供另存 JWORK。 [部署与权限](docs/Service.md#文件共享链接) · [共享链接 SDK](docs/SDK.md#文件共享链接)

打开共享文档后，点击「协作者」可查看匿名别名和在线状态。桌面编辑器用不同颜色标记 Word 正文光标与选区、Excel 单元格范围以及 PowerPoint 幻灯片和所选对象。PDF 支持按页查看。网页预览旁可查看协作者的位置，审阅者可选择共享审阅位置。切换到观看模式后仍可查看其他协作者，自己的位置会从列表中移除。双方处于同一已提交修订时才显示选区，移出共享目录或撤销权限会结束相应会话。 [协作会话 SDK](docs/SDK.md#协作会话)

共享 Word 正文支持提交时合并独立的修改，同一段落内互不重叠的编辑也可以保留。合并后撤销本次修改会保留其他协作者已提交的内容。遇到文字重叠、同点输入或格式与结构冲突时，桌面保留本机草稿，可以另存 JWORK 供核对。 [Word 合并规则](docs/Service.md#word-共享正文合并)

共享 Excel 时，不同单元格的修改可以在提交时合并。其他协作者插入、删除或移动行列以及排序后，仍能定位的单元格会沿着原记录移动，公式引用和活动单元格也会随之调整。目标记录已删除或双方修改了同一格的同一项时，桌面保留本机草稿。 [Excel 合并规则](docs/Service.md#excel-共享单元格合并)

共享 PowerPoint 时，同一对象的位置和文字等相互独立的修改可以在提交时合并。对方删除了正在编辑的对象，或双方改了同一项时，桌面保留本机草稿。分组、调整层级、换版式等结构修改在提交时使用短期编辑锁，提交完成后释放。 [PowerPoint 合并与编辑锁](docs/Service.md#powerpoint-共享对象合并)

编辑共享 Word、Excel 或 PowerPoint 时，可从「协作者」开启修订同步。桌面在编辑稍停后自动提交已应用的修改，并接收协作者的新修订。输入法合成、公式草稿和其他待应用的编辑结束后才更新当前视图。接收修订后，仍能撤销与新修订兼容的本机改动。可随时暂停并手动提交。 [实时同步与 SDK](docs/SDK.md#共享编辑实时同步)

共享编辑可以保留在本机草稿中。启用自动恢复时，桌面会周期保存工作副本，关闭时也可选择「保留本地草稿」。重启后可继续编辑，用原链接和账户重新连接，再点击「提交修订」。标题下方显示本地草稿、离线待同步、修订冲突和文件空间保存状态。发生冲突时，可用「另存为」保存独立的 JWORK 副本。 [共享草稿 SDK](docs/SDK.md#离线共享草稿)

Word、Excel 和 PowerPoint 通过固定页面布局导出可搜索 PDF 和 PNG。原生 `JWORK` 包保存文档模型及兼容信息。原始文件未编辑时，Works 可以复制原文件字节。识别到格式差异时，Works 提供兼容性诊断，并引导用户将可能丢失格式的编辑结果另存为副本。 [格式能力与兼容性](docs/DeliveryProfile.md)

在 Windows 打印预览中，可以通过系统打印对话框打印全部、当前页或指定的多个页段。程序会为默认打印机预选驱动支持的纸型和方向，并使用驱动确认的份数、双面与分页设置。纸型匹配时按页面原尺寸输出，纸型不同时按比例适合可打印区域。

Word 工具栏按「开始」「插入」「页面」「审阅」组织。`Ctrl+F` 打开查找侧栏，可在正文、表格、页眉页脚、脚注尾注、批注及文本框中查找，使用大小写、全半角、选区和文字格式筛选。替换前可以逐条核对原文、修改和跳过原因，确认后可一次撤销。侧栏布局随 `WordEditor` 的 JALXAML 模板提供。 [Word 查找与替换 SDK](docs/SDK.md#word-查找与替换)

Word 的「从本地模板新建」支持 DOTX 和 DOTM，创建可独立编辑的文档。直接编辑 DOCM 或 DOTM 时，可在含宏格式或 JWORK 中保留 VBA 项目和补充数据。正文普通段落的插入、删除、拆段和合并可直接保存在原格式中。已有编号、分节、合并和嵌套表格、页眉、样式与自定义部件随原包保留。合并或嵌套表格内的既有段落也可原包改字，包含填入和清空已有单元格。另存为无宏格式前可查看兼容性提示。 [Word 文件与模板 SDK](docs/SDK.md#word-文件与模板)

Word 可插入 PNG、JPEG 和 SVG，也可链接来源文件。DOCX、ODT 和 JWORK 保存 SVG 原件，调整大小和裁剪时保留原始矢量数据。支持的图形可用矢量路径导出到 PDF。图片属性可调整裁剪、旋转、不透明度、亮度、对比度、灰度模式和替代文字。调整保存为可编辑属性，可随时还原原色。在「插入 → 链接图片」添加外部来源后，可在图片属性中更新预览、更换来源或转为嵌入图片。DOCX、ODT 和 JWORK 保留链接、替代文字和布局。打开文档时使用已保存的预览，缺少预览时保留图片的版面空间。 [Word 链接图片 SDK](docs/SDK.md#word-链接图片)

OpenDocument 文字文档可直接用 Word 编辑器打开和保存，也可与 DOCX 互存。标题、段落与字符格式、编号、链接、图片、页眉页脚和表格都使用可编辑模型。ODT 保留图片的段落、字符或物理页锚点，以及环绕方式、四边间距、裁剪和旋转。在「插入 → 图片属性」选择一种浮动环绕后，可以填写固定页码，并用「定位」查看该页。固定页图片随 ODT 和 JWORK 保存，正文增删后仍落在指定物理页。相对字符或行定位的图片随锚点跨页、跨栏移动。前一张图片的环绕会参与后续锚点的排版。「紧密环绕」沿图片外轮廓排版，「穿越环绕」允许文字进入轮廓空隙。为透明 PNG 或 SVG 选择轮廓环绕时可自动提取可见区域。DOCX、ODT 和 JWORK 保留多边形轮廓，ODT 和 JWORK 同时保留轮廓曲线。ODT 保存也保留合并与嵌套表格和原有文档属性。复杂内容的转换差异可在保存前查看。 [ODT SDK](docs/SDK.md#opendocument-文字文档)

Word 编辑器和 SDK 支持直接编辑 RTF。中文与其他旧代码页文字、Unicode、命名样式、编号、超链接、书签、行内 PNG 和 JPEG、横纵合并以及嵌套表格都可读取。编辑可直接保存回支持范围内的 RTF 文件，涉及独立分节、修订或复杂嵌入对象时，兼容性预览会列出差异。 [RTF SDK](docs/SDK.md#rtf-文字文档)

可以直接打开 Word 97–2003 的 DOC，编辑正文和表格，再另存为 DOCX、ODT、RTF 或 JWORK。迁移到 DOCX 可保留受支持的样式、编号、分节分栏、页码、跨段书签、图片及横纵合并与嵌套表格。保存前会列出转换差异，旧文件原样保留。也可从 DOT 模板创建独立文档。 [旧版 Word 文档和模板 SDK](docs/SDK.md#旧版-word-文档和模板)

Word 的「样式」窗格可编辑段落和字符样式、设定基样式、关联两类样式，并将字符样式应用到所选文字。主题集中管理文档的配色与中西文字体。修改基样式或主题后，关联文字会更新，直接指定的字号、颜色和字形格式按原值使用。DOCX 保存原生样式引用和主题，编辑画布、打印预览、PDF 和 PNG 共用解析规则。 [Word 样式与主题](docs/SDK.md#word-样式与主题)

Word 的「段落格式」窗格可拖动标尺或输入磅值，调整左右缩进、首行和悬挂缩进、段前后距及行距。可将格式应用到当前段落或当前列表级别，并设置左、中、右、小数点、竖线和编号后的制表位。DOCX 和 JWORK 保留列表级段落设置、起始编号与样式继承。精确制表位置和引导符可在页面视图、打印版式、PDF 和 PNG 中查看。 [Word 段落格式](docs/SDK.md#word-段落格式)

在 Word 的「分节与分栏」窗格中，选择正文段落即可设置孤行控制、与下段同页、段中不分页和段前分页。`Ctrl+Enter` 插入分页符，在多栏文档中直接移到下一页。DOCX 与 JWORK 保留段落、样式及手动分页设置，页面预览、打印版式和 PDF、PNG 导出共用该分页结果。 [Word 分页接口](docs/SDK.md#word-段落分页)

Word 的「页面视图」使用 Works 固定版式直接绘制文档。页面图像与文字坐标来自同一次分页，缩放可复用最近页面的场景。可以拖选正文和表格文字，换页后按住 `Shift` 点击延伸选区。点「编辑页面」可直接修改正文和单元格文字，分页与环绕会随输入更新。可以用方向键移动光标，用 `Shift` 扩展选区，或点「连续编辑」回到源文档的对应位置。原纸张打印与导出采用相同的版式。 [Word 分页编辑 SDK](docs/SDK.md#word-分页编辑)

Word 的「打印预览」冻结打开时的文档修订，并显示每个纸面的实际尺寸。在「版式设置」可选择原文页段、纸张和纸边，每面安排 1、2、4、6、8、9 或 16 页，也可排成对折小册子。可导出本面 PNG、另存可搜索 PDF，或提交系统打印。小册子按正反面绘制，系统打印时选择每面 1 页和双面短边翻转。含待审阅修订的文档可勾选「打印修订标记」，在正文和表格中显示作者、插入、带删除线的原文、成对移位及格式变更，页范围随标记版重新计算。 [Word 打印版式](docs/SDK.md#word-打印版式)

在 Word 的「页面 → 页眉页脚」可从光标所在的节查看和编辑页眉页脚。常规页、首页和偶数页可分别链接到前一节。面板显示内容来自哪一节，解除链接时会复制当前内容供独立修改。预览和导出按实际分页更新页码和总页数。 [Word 分节页眉页脚 SDK](docs/SDK.md#word-分节页眉页脚)

在 Word 的「页面 → 页面设置」可逐节设置纸张尺寸、方向、页边距和装订线。普通、镜像及顶部装订线版式应用到全文，窗格即时显示正文区域和镜像跨页。DOCX 和 JWORK 保留这些设置，页面预览、打印版式、PDF 与 PNG 使用相同的页面几何。 [Word 页面设置 SDK](docs/SDK.md#word-页面设置)

Excel 编辑器可直接打开和保存 ODS，也可与 XLSX 互存。支持多张工作表、公式重算、命名区域、基本单元格样式、合并和绑定到单元格的基础图表。转换预览列出高级图表、工作簿结构与字体度量等差异。 [ODS SDK](docs/SDK.md#opendocument-电子表格)

在 Excel 的「开始 → 文字布局」可设置选区的水平和垂直对齐、缩进、自动换行、缩小填充与文字旋转。拖动表头边缘可调整行高或列宽，双击边缘可按内容自动适应。文字布局窗格也提供选区的自动适应按钮。XLSX 与 JWORK 保留尺寸，网格、固定页面和导出共用文字测量规则。 [Excel 文字布局 SDK](docs/SDK.md#excel-文字布局)

Excel 的「页面 → 行列」可将选中的整行或整列移到指定行号或列标之前。移动后保留表格、图表数据源、条件格式和命名区域，可一次撤销。 [Excel 行列移动 SDK](docs/SDK.md#excel-行列移动)

同一工具栏可隐藏或显示选区中的行列。要显示隐藏区域，可以选择它两侧的行列再执行显示，也可以通过名称框输入范围。手动隐藏和筛选、大纲折叠分别记录。修改行高、列宽、自动适应或行列可见性时，可在原格式保存，原有列样式、图表关系和扩展部件会保留。 [Excel 行列尺寸与可见性 SDK](docs/SDK.md#excel-行列尺寸与可见性)

Excel 的「边框与填充」可预览和应用选区外框、内部网格及两向对角线，支持双线、点线等 13 种线型、原生图案填充、主题色和色调。编辑可以一次撤销，XLSX 与 JWORK 保留格式，网格和固定页面共用边框及填充几何。 [Excel 边框与填充 SDK](docs/SDK.md#excel-边框与填充)

Excel 的「字体与样式」提供字族、字号、主题字体、字体颜色、下划线、删除线、上下标和所选单元格的实时预览。可以保存命名单元格样式并清除选区的字体覆盖，恢复样式继承。字体检查显示实际字族和排版尺寸。选择「编辑格内富文本」可给同一单元格里的不同文字设置字体、颜色和强调。XLSX、ODS 和 JWORK 保留受支持的字符样式。 [Excel 字体与样式 SDK](docs/SDK.md#excel-字体与样式)

在「模板 → 从本地模板新建」可将 XLTX、XLTM 或 XLT 实例化为独立工作簿。XLSM、XLTM 和 JWORK 保留 VBA 项目字节与工作表模块绑定。VBA 内容以文件数据读取。保存预览列出无宏转换、移除签名和文档模块失配等情况。 [Excel 工作簿格式与模板 SDK](docs/SDK.md#excel-工作簿格式与模板)

Excel 97–2003 的 XLS 与 XLT 可以打开、编辑和另存。支持类型化数据、跨表公式、定义名称、固定数组、合并、冻结窗格、打印区域与重复标题。另存时可选择兼容的 XLS、XLT，或迁移到 XLSX 和 JWORK。旧格式预览会检查 65,536 行、256 列等容量，并列出公式、对象及格式差异。未编辑的源文件可逐字节复制。 [旧版 Excel 与 SDK](docs/SDK.md#旧版-excel-工作簿)

对已有 Excel 工作簿修改普通单元格内容或格式，可以在原格式直接保存。字体、数字格式、对齐、填充和边框可扩展原有样式表，保留图表、关系和无关扩展部件。仅修改格式时，字符级富文本、共享公式和现有计算缓存继续沿用源数据。改写富文本或需要重建工作表时，兼容性预览会列出需要另存副本的情况。 [Excel 原包保存 SDK](docs/SDK.md#excel-原包保存)

已有的 Strict 或 Transitional 工作簿可以在原包插入、删除或移动整行整列，也可以在同一工作簿内剪切移动完整的结构化表格。表格的筛选、计算列、汇总行和原生样式会随表格移动，相关公式、条件格式和图表引用会更新。Excel 原生共享公式可逐格查看和计算，修改一格时保留其余共享公式。结构编辑会在需要时展开受影响的公式组。无法识别的共享公式、数组公式、数据透视和含坐标扩展的工作簿仍会在预览中提示另存副本。 [Excel 原包结构编辑 SDK](docs/SDK.md#excel-原包结构编辑)

原生表格改名和修改列标题会同步更新结构化引用。无汇总行的表格在紧邻末行输入数据时会扩展范围并填充计算列，原有表格样式和列标识随原包保留。 [Excel 原包表格设置 SDK](docs/SDK.md#excel-原包表格设置)

Excel 的「公式 → 名称」可从单个或多个选区创建名称，编辑引用与备注，查看隐藏名称并定位命名区域。公式按调用单元格解析相对地址，工作表和工作簿的同名定义各自保留作用域。跨簿粘贴会导入可迁移的依赖，遇到同名定义时为导入项分配新名称。 [Excel 命名区域与公式 SDK](docs/SDK.md#excel-命名区域与公式)

Excel 工具栏按「开始」「插入」「页面」「数据」「公式」「审阅」组织。`Ctrl+F` 查找，`Ctrl+H` 打开替换。可在所选区域、当前工作表或整个工作簿中查找显示值、源公式、传统备注和线程批注，支持通配符、整格匹配和选定的直接格式。选择批注结果可定位到具体消息或回复。预览显示替换前后内容、命中次数和可更新数量。跨表替换可一次提交和撤销，相关公式随之重算。 [Excel 查找与替换 SDK](docs/SDK.md#excel-查找与替换)

Excel 的「审阅 → 批注」可以在单元格发起线程、回复、解决或重新打开，并用 `@` 提及工作簿中的参与者。窗格显示作者、时间和锚点，可跳转到同一工作表的下一处或上一处批注。XLSX 和 JWORK 保留线程。转为传统备注前可以查看合并后的正文及格式损失。 [Excel 线程批注 SDK](docs/SDK.md#excel-线程批注)

Excel 的工作表管理侧栏可在同一工作簿中复制、移动、重命名、隐藏和恢复工作表，也可更改标签颜色。复制预览列出副本位置、同名表格的调整和新建的局部名称。副本保留打印设置，显式引用原表的公式及图表系列会指向副本。XLSX 和 JWORK 保存顺序、隐藏状态及标签颜色。 [Excel 工作表管理 SDK](docs/SDK.md#excel-工作表管理)

在「插入 → 图表」可从选区新建独立图表工作表，或把已有图表移到自己的标签页。图表用整页画布显示，数据随引用的工作表更新。可编辑图表、调整纸张与页边距、移动回数据表，并以原生 XLSX 或 JWORK 保存。固定页面输出将图表工作表绘制为单页。 [图表工作表 SDK](docs/SDK.md#excel-图表工作表)

Excel 可用 Ctrl 点击或拖动增减不连续的区域，用 Shift 扩展选区，也可以选择整行整列。名称框接受区域组合和工作簿名称，`Ctrl+G` 或 `F5` 可按条件定位。状态栏显示去重后的计数、平均值与求和，默认按当前可见行列计算。 [选择与导航 SDK](docs/SDK.md#excel-选择与导航)

在「视图 → 拆分窗格」可把同一张工作表分成上下、左右或四个窗格。窗格保留各自的选区，按行或列对齐滚动，单元格的编辑结果在各处同步。分隔线可拖动，XLSX 和 JWORK 保存当前窗格、位置与选区。 [窗格拆分 SDK](docs/SDK.md#excel-窗格拆分)

在单元格上按 `F2` 或双击可开始编辑。编辑时按 `F2` 在格内和公式栏之间切换，草稿、插入点和选区随之保留。用 `Alt+Enter` 换行，提交后更新公式并生成一次撤销记录。选词时按 `Esc` 可恢复合成前的草稿和选区。退出选词后按 `Esc` 可放弃整次编辑。 [单元格编辑 SDK](docs/SDK.md#excel-单元格编辑)

在「视图 → 新建窗口」可以同时查看同一 Excel 工作簿的不同工作表或区域。每个窗口保留自己的工作表、缩放、冻结或拆分布局及选区，单元格编辑和撤销记录实时共享。开启「同步滚动」后，各窗口按相同的可见行列数滚动。保存为 XLSX 或 JWORK 后，再次打开会还原已保存的窗口和视图。 [工作簿多窗口 SDK](docs/SDK.md#excel-工作簿多窗口)

按 `Ctrl` 多选工作表标签，按 `Shift` 选择连续标签，也可使用「全选工作表」。编组后，输入、清除、格式、粘贴和填充会应用到同一地址，整组操作可一次撤销。「跨表填充」把当前选区的内容或格式复制到组内其他表。保存 XLSX 或 JWORK 后，重新打开会还原编组和当前工作表。 [Excel 工作表选择](https://support.microsoft.com/en-us/excel/select-worksheets)

Excel 的 `Ctrl+C` 和 `Ctrl+V` 可跨工作表复制公式、数据类型、单元格样式、条件格式与完整合并区域。通过「选择性粘贴」可仅粘贴计算值、公式与常量或格式，也可转置、跳过空白和只写入可见目标。整次粘贴遵循目标的数据验证与保护规则，可一次撤销。 [单元格复制粘贴](docs/SDK.md#excel-单元格复制粘贴)

Excel 的工作日公式可按节假日和每周休息日排期，也支持月末、日期间隔及五种计息基础。日期结果可直接用于网格中的后续公式。 [Excel 日期和时间](docs/SDK.md#excel-命名区域与公式)

Excel 可拖动选区边框移动，也可用 `Ctrl+X` 和 `Ctrl+V` 在同一工作簿内跨表移动。工作簿中引用被移动单元格的公式同步更新。选区右下角的填充手柄可延伸公式、数值、日期和编号文字。工具栏的「填充序列」提供线性、增长、工作日、按月和按年等方式。 [移动与填充](docs/SDK.md#excel-移动与填充)

PowerPoint 的「母版与主题」支持在同一演示文稿中选择多套母版及版式，编辑主题色、西文字体、背景、占位符的位置和字号。关联页实时更新，手动移动的对象和直接指定的颜色保留。PPTX 保存原生母版、版式和主题关联，幻灯片、放映、PDF 与 PNG 共用解析后的外观。 [演示文稿母版与主题](docs/SDK.md#演示文稿母版与主题)

「模板」中的「从本地模板新建」可用 POTX 或 POTM 建立独立演示文稿。「另存为」支持 PowerPoint 的文稿、模板和放映文件类型。用单个 PPSX 或 PPSM 启动程序时直接进入放映，按 `Esc` 回到编辑器。转换成无宏格式前会提示 VBA 项目的变化。 [PowerPoint 文件格式与 SDK](docs/SDK.md#powerpoint-文件格式与模板)

直接打开 PowerPoint 97–2003 的 PPT，可编辑文字、基础图形、组合、合并表格和讲者备注。编辑后保存为 PPTX，或选用 PPTM 保留可读取的 VBA 项目。保存预览会提示旧式对象动画和不兼容的媒体设置，源 PPT 原样保留。 [旧版 PowerPoint 文稿](docs/SDK.md#旧版-powerpoint-文稿)

可在同一编辑器中打开 ODP，修改文字、基础图形、组合、图片、合并表格和讲者备注，并另存为 ODF 1.3、PowerPoint 或 JWORK。基础的母版图形、隐藏页、切换计时和符合条件的嵌入媒体可以往返保存。ODP 的备注页和讲义可各自使用纸张尺寸。页眉、页脚、固定或自动日期、页码和缩略图位置用于打印预览，编辑讲义母版后仍可保存回 ODP。保存预览会列出版式、动画、对象或媒体的转换差异。 [OpenDocument 演示文稿与 SDK](docs/SDK.md#opendocument-演示文稿)

在「母版与主题」展开「图片装饰」，可管理放在母版或版式上的 PNG、JPEG 和 SVG。调整位置、大小、旋转和裁剪后，关联页会同步刷新。各页单独插入的图片保留自己的内容，单页也可隐藏背景图形。 [母版和版式图片 SDK](docs/SDK.md#母版和版式图片)

PowerPoint 左侧的「分节」可创建、重命名、折叠和移动节，也可以把当前幻灯片移入空节。移除节会保留其中的幻灯片，PPTX 与 JWORK 都保存分节及顺序。 [演示文稿分节 SDK](docs/SDK.md#演示文稿分节)

PowerPoint 的「页面尺寸」支持宽屏、标准 4:3、自定义尺寸及横竖版切换。调整前可预览等比适应、等比铺满或保留位置的效果。应用后整份文稿可一次撤销，PPTX、JWORK、PDF 和 PNG 使用修改后的页面尺寸。 [演示文稿页面尺寸 SDK](docs/SDK.md#演示文稿页面尺寸)

在 PowerPoint 打开「打印预览」可选择整页幻灯片、备注页或多张幻灯片的讲义。备注较长时自动续页，每一页都带相应的幻灯片缩略图。讲义支持每页 1、2、3、4、6 或 9 张，其中每页 3 张的版式带笔记横线。可在「讲义母版」设置页眉、页脚、日期、页码和底色。纸张、边距、范围、裁切及色彩设置随冻结的打印任务用于系统打印、PDF 与 36 至 600 DPI PNG。 [演示文稿打印版式 SDK](docs/SDK.md#演示文稿打印版式)

PowerPoint 的「布局」可将所选对象组成一组，支持嵌套、层级、翻转、对齐和整组移动。选中组合后可精确指定位置、尺寸和旋转角度。取消组合保留成员的显示位置及标识，PPTX 保存原生可编辑组合。 [演示文稿对象组合](docs/SDK.md#演示文稿对象组合)

在 PowerPoint 画布上选择形状、组合或多个对象，即可拖动边角控制点缩放，或拖动圆形控制点旋转。拖动时可查看尺寸、角度和吸附线，松手后可一次撤销，按 `Esc` 可放弃预览。 [画布变换与修饰键](docs/SDK.md#演示文稿画布变换)

选中幻灯片图片后，可在画布上拖动裁剪边角，预览圆角矩形、五角星、心形、圆环等 18 种预设，也可直接添加和拖动顶点绘制自由轮廓。替换 PNG、JPEG 或 SVG 时保留布局、裁剪和透明度。PPTX 与 JWORK 保存原图及可编辑路径，放映、PDF 和 PNG 使用相同的轮廓。 [图片编辑与 SDK](docs/SDK.md#演示文稿图片裁剪与替换)

「压缩图片」提供屏幕、文档和印刷三档分辨率，可先查看 PNG 或 JPEG 压缩前后的像素尺寸和字节数。编辑稿保留可恢复的原图，发给他人时可另存较小的 PPTX 或 JWORK 压缩副本。

在 PowerPoint 的「布局 → 网格与参考线」打开标尺后，可从上方拉出水平参考线，从左侧拉出竖直参考线。参考线可直接拖动或用方向键微调，位置随 PPTX 和 JWORK 保存。 [参考线操作与 SDK](docs/SDK.md#演示文稿参考线)

Word 的正文表格可以复制到 Excel，保留可编辑单元格、矩形合并和图片。Excel 的常用图表可以粘贴到 PowerPoint，在演示中独立编辑数据。粘贴前可核对覆盖和转换提示，选择保留源格式或匹配目标格式。 [跨应用粘贴](docs/SDK.md#跨应用粘贴)

Word、Excel 和 PowerPoint 可从剪贴板或拖放读取 HTML 和 RTF，将中文、常见字符样式、表格及内嵌 PNG、JPEG 转成可编辑内容。预览列出目标应用中的格式变化。也可以单独粘贴图片、拖入 PNG 或 JPEG，或将文档文件拖入工作区打开。 [富文本与图片](docs/SDK.md#富文本粘贴与拖放)

Windows 和 Linux 无窗口 SDK 使用 Works 的排版、矢量和光栅绘制代码，将 Word、Excel 和 PowerPoint 导出为可搜索 PDF 和分块 PNG。渲染器读取受支持的静态 TrueType 与 OpenType CFF 字体。Linux 可从系统字体目录匹配字体，包含适用于中日韩文字的 Noto CJK。导出报告记录实际字体、样式及文件指纹。 [SDK 固定版式输出](docs/SDK.md)

Word 的列表、表格、脚注、数学公式、页面装饰及图片环绕使用同一套固定版式布局。表格窗格支持命名样式、首末行列、交替底纹和选区边框。表格可按文本、数值和日期进行多级排序，保留整行内容、子表和样式。单元格支持原生 Word 公式域，可引用其他单元格，按数字格式显示计算结果。编辑数据或排序时会更新受影响的结果，随编辑一起撤销。DOCX 与 JWORK 保存公式和结果，正文、打印预览、PDF 和 PNG 使用相同的文档内容。 [Word 表格 SDK](docs/SDK.md#word-表格)

在 Word 的「表格 → 环绕」可为正文表格选择四周环绕，设置水平和垂直定位、对齐、偏移及四边间距。表格跟随锚点段落移动，长表可在后续页继续排版和重复表头。浮动表格、图片和图形伸到锚点上方时，同页前面的正文也会重新绕排。页面视图、打印、PDF 和 PNG 共用这一布局。DOCX 与 JWORK 保留可编辑的浮动位置。 [Word 浮动表格 SDK](docs/SDK.md#word-浮动表格)

工作表可在「页面设置」中以毫米自定义纸张，使用不连续选区或填写多个打印区域。在「分页预览」可直接拖动行列分隔线，预览和导出共用纸张尺寸、分页、重复标题和连续页码。工作表输出保留图表和图片，幻灯片保留矢量图形、富文本、表格和图表。宿主指定本地 veraPDF 后，可校验并保存 PDF/A-2b 或 Word PDF/UA-1。Word 的带标签输出保留书签大纲，并把可读链接文字与实际页面上的点击区域关联起来。 [Excel 自定义纸张](docs/SDK.md#excel-自定义纸张) · [Excel 分页预览](docs/SDK.md#excel-分页预览) · [Excel 打印区域](docs/SDK.md#excel-打印区域) · [渲染与第三方依赖](docs/ThirdParty.md) · [归档与可访问性导出](docs/SDK.md#pdf-归档与合规验证)

`Jalium.Works.Output` 和独立 CLI 的运行时没有第三方库依赖。Output 的 NuGet 包只依赖仓库内的 `Jalium.Works.Engine`，渲染使用 .NET 和操作系统 API。Output 自行完成固定版式绘制、图片解码和 PDF 写入，并解析 PDF 文字与字形位置，供复制、搜索、DOCX 文字恢复及页面报告使用。发布检查核对直接和传递 NuGet 依赖、包内动态库及程序集引用。 [PDF 支持范围](docs/ThirdParty.md)

## 从源码运行

安装 `global.json` 指定的 .NET SDK。当前基线为 **10.0.403**。

### Windows 桌面

```powershell
dotnet restore Jalium.Works.slnx --locked-mode
dotnet run --project src/Jalium.Works.Desktop --no-restore
```

### Linux 桌面

在运行 X11 的 Linux x64 桌面会话中启用 `WorksLinuxDesktop`。文件对话框由系统 XDG Desktop Portal 提供。Word 编辑器的页面视图和打印预览使用 Works 自有的渲染器，打印提交通过桌面 Print Portal。Linux 上的 PDF 阅读和由 PDF 提供的预览使用系统 Poppler GLib 和 Cairo。Ubuntu 24.04 可安装 `libpoppler-glib8t64` 与桌面环境对应的 Portal 后端。中文字体可使用 `fonts-noto-cjk`，表情字形可使用 `fonts-noto-color-emoji`。 [Linux 桌面依赖与 Native AOT 命令](docs/Aot.md#linux-x64-桌面) · [Ubuntu 表情字体](https://packages.ubuntu.com/noble/fonts-noto-color-emoji)

```sh
dotnet restore src/Jalium.Works.Desktop -p:WorksLinuxDesktop=true --locked-mode
dotnet run --project src/Jalium.Works.Desktop --no-restore -p:WorksLinuxDesktop=true -- eng/compatibility/fixtures/word-report.docx
```

### Windows 或 Linux CLI

在仓库根目录运行。示例检查仓库自带的合成 DOCX，并将结构和兼容性信息输出为 JSON。

```sh
dotnet restore src/Jalium.Works.Cli --locked-mode
dotnet run --project src/Jalium.Works.Cli --no-restore -- inspect eng/compatibility/fixtures/word-report.docx
```

CLI 也提供 `convert`、`cell`、`find-pdf`、`render-png` 和 `validate-pdf`，可将文档转换、公式结果读取、PDF 查找、页面渲染及合规验证接入批处理。 [命令入口](src/Jalium.Works.Cli/Program.cs) · [输出和字体配置](docs/SDK.md#固定页面环境和字体)

## Jalium Works SDK

| 产品包 | 无窗口 API | Jalium 控件 |
| --- | --- | --- |
| `Jalium.Works.Word` | `WordSdk` | `WordEditor` |
| `Jalium.Works.Excel` | `ExcelSdk` | `ExcelEditor` |
| `Jalium.Works.PowerPoint` | `PowerPointSdk` | `PowerPointEditor` |
| `Jalium.Works.Pdf` | `PdfSdk` | `PdfReader` |
| `Jalium.Works.Notes` | `NotesSdk` | `NotesWorkspace` |
| `Jalium.Works.Mail` | `MailSdk`、`CalendarSdk`、`ContactsSdk`、`TasksSdk` | `MailWorkspace`、`CalendarWorkspace`、`CalendarReminderCenter`、`ContactsWorkspace`、`TasksWorkspace`、`TaskReminderCenter` |

各产品包的 `net10.0` 目标提供无窗口 API，Windows 目标内嵌该产品的控件和默认主题。Linux 图形宿主可以从源码引用所需产品项目，启用 `WorksLinuxDesktop=true` 后编译同一套控件与模板。`Jalium.Works.Sdk` 提供会话、命令、修订快照和远程客户端，`Jalium.Works.Engine` 提供文档模型与事务编辑，`Jalium.Works.Output` 负责固定版式、转换和导出。应用可以使用同一会话读取指定修订、提交命令、计算结果和生成制品。 [Linux 图形宿主接入](docs/SDK.md#嵌入与换肤)

### 无窗口导出

后台转换服务可以直接引用 `Jalium.Works.Output`。NuGet 会一并还原同仓库的 `Jalium.Works.Engine`。

```csharp
using Jalium.Works.Engine;
using Jalium.Works.Output;

var session = await DocumentStore.OpenAsync("report.docx");
await DocumentOutput.ExportPdfAsync(session.Snapshot, "Report", "report.pdf", overwrite: false);
```

引用 `Jalium.Works.Word` 后，可以在后台把 DOCX 生成 PDF。

```csharp
using Jalium.Works.Word;

await using var session = await WordSdk.OpenAsync("report.docx");
await using var pdf = new FileStream("report.pdf", FileMode.CreateNew);
await session.ExportAsync(pdf, "Report");
```

### 嵌入编辑器与替换模板

产品控件采用 **Lookless Control** 模式。控件处理编辑、命令和状态，产品包的 JALXAML `ControlTemplate` 定义工具栏、窗格、内容布局和视觉状态。宿主可以直接使用默认模板、覆盖深色或高对比度配色，或提供自己的模板。自定义模板通过 `TemplateState` 和约定的 `PART_*` 部件接入交互。 [模板和部件契约](docs/SDK.md#嵌入与换肤)

在 Jalium 应用的资源中合并 Word 主题，然后把 `WordSdk.OpenAsync` 返回的会话赋给 `WordEditor.SdkSession`。宿主关闭编辑器时先解绑会话，再释放会话资源。

```csharp
Resources.MergedDictionaries.Add(WordSdk.CreateTheme());
```

### 运行独立 SDK 示例

在 Windows 从源码生成本地包，再还原和运行示例。

```powershell
dotnet restore Jalium.Works.slnx --locked-mode
dotnet pack Jalium.Works.slnx -c Release --no-restore -p:WarnOnPackingNonPackableProject=false -o artifacts/nuget
dotnet restore samples/Jalium.Works.Sdk.Headless --configfile samples/NuGet.Config --force-evaluate
dotnet run --project samples/Jalium.Works.Sdk.Headless --no-restore -- artifacts/sdk-example.pdf
```

无窗口示例展示工作簿计算、文件往返、PDF 输出和远程会话，还提供 Word 图表、Excel 图表及通讯录专项入口。嵌入示例在宿主窗口中使用 Excel 产品包，可交互验证修改单元格、公式重算和撤销。 [无窗口示例](samples/Jalium.Works.Sdk.Headless/Program.cs) · [嵌入示例](samples/Jalium.Works.Sdk.Embedded/SampleWindow.jalxaml) · [SDK 指南](docs/SDK.md)

## 转换服务

`Jalium.Works.Server` 提供独立 HTTP API。`WorksJobClient` 提交转换任务、查询进度并下载带摘要的制品。`WorksDocumentClient` 管理文档、提交带基线修订的编辑、查询历史版本和恢复旧版本。服务按租户及调用方校验权限，记录所有者可查询的文档审计，并支持调用方预览和下载自己的脱敏诊断。当前部署采用单节点持久队列和独立 CLI 工作进程。管理员可以停机创建备份，并恢复到新的数据目录。 [服务配置与 API](docs/Service.md)

## 发布与验证

完成还原后，可以运行自动化测试，并在安装 Visual Studio C++ 桌面工具与 Windows SDK 的 x64 环境发布原生桌面程序。

```powershell
dotnet test Jalium.Works.slnx -c Release --no-restore
dotnet publish src/Jalium.Works.Desktop -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/desktop-win-x64-aot
```

发布验证覆盖 Windows x64 桌面、CLI、服务和独立 SDK 示例，以及 Linux x64 桌面、无窗口 SDK、CLI 和服务的 Native AOT 产物。实时协作、更多专业办公流程、历史格式深度兼容及其他平台的应用验收仍在推进。 [Native AOT 构建与验收](docs/Aot.md) · [兼容性语料](eng/compatibility/README.md) · [性能基准](docs/Performance.md) · [逐项覆盖状态](docs/requirements.csv)

## 开源许可证

Jalium Works 源码采用 Apache-2.0。第三方依赖沿用各自的许可证。 [LICENSE](LICENSE) · [第三方依赖与声明](docs/ThirdParty.md)
