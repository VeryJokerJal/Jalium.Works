# 第三方依赖

Jalium Works 源码采用 Apache-2.0。项目文件和 NuGet 锁文件记录实际使用的依赖版本。还原或重新分发依赖时以相应版本附带的许可证和声明为准。

`Jalium.Works.Output` 运行时只引用 .NET 和仓库内的 `Jalium.Works.Engine`。独立 CLI 直接引用这两个 Works 项目。固定页面的字体读取、排版、图形、图片解码及 PDF 和 PNG 写入由 Works 实现，Windows 也可使用系统 DirectWrite。发布检查读取 NuGet 清单和程序集元数据，核对托管与原生库引用。PDF/A 和 PDF/UA 校验可由宿主显式提供本地 veraPDF。 [发布包依赖检查](../eng/Test-SdkPackageLayout.ps1)

`Jalium.Works.Engine` 在 Linux 和 macOS 上调用操作系统的 C 库，以原子方式发布新文件。NuGet 包包含 Works 程序集，系统库由运行平台提供。

| 依赖 | 用途 | 许可证 |
| --- | --- | --- |
| [Jalium.UI](https://github.com/VeryJokerJal/Jalium.UI) | 桌面控件、JALXAML 和渲染 | MIT |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | `Jalium.Works.Pdf` 的表单外观、内容编辑和脱敏，测试对照、示例素材及旧版性能基准 | MIT，原生包含附加声明 |
| [PDFsharp](https://github.com/empira/PDFsharp) | `Jalium.Works.Pdf` 的兼容注释、表单、保护与签名操作 | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) | SDK 的兼容布局、PDF 编辑和 OCR 文字检查、回归测试的结果对照 | Apache-2.0 |
| [Adobe AFM 字体度量数据](../NOTICE) | PDF 标准 Courier、Helvetica、Times、Symbol 和 Zapf Dingbats 的字形边界及适用字宽 | Adobe AFM 授权条款 |
| [Unicode 18.0.0 字符属性数据](../NOTICE) | 双向字符类别、括号配对、连写属性、镜像、默认忽略字符和竖排字形方向 | Unicode-3.0 |
| [RFC 3454 Unicode 范围数据](../NOTICE) | PDF Unicode 口令的 SASLprep 范围 | RFC 附带的转载与实施条款 |
| [ICC sRGB2014 色彩配置](../NOTICE) | PDF/A-2b 归档的 sRGB 输出色彩声明 | ICC 配置文件授权条款 |
| [MimeKitLite](https://github.com/jstedfast/MimeKit) | 读取和写入邮件 | MIT |
| [MailKitLite](https://github.com/jstedfast/MailKit) | 邮件 SDK 的 IMAP 和 SMTP 连接 | MIT |
| [.NET 与 ASP.NET Core](https://dotnet.microsoft.com/) | 运行时、AOT 与服务端 | MIT，发布分发包含相应的第三方声明 |

Word 编辑器的页面视图、打印预览和打印页面由 Works 自有的分页器和绘制生成，位图和选区来自同一次排版。Linux 桌面的 PDF 阅读和由 PDF 提供的预览使用发行版提供的 Poppler GLib 和 Cairo。桌面包随附 Jalium 的原生组件，Poppler 与 Cairo 由系统包管理器提供。`Jalium.Works.Output` 与无窗口 CLI 的 PDF 和 PNG 输出依赖 .NET 和 Works Engine。 [Poppler GLib API](https://poppler.freedesktop.org/api/glib/PopplerDocument.html)

`Jalium.Works.Output` 使用 .NET 实现 SVG 预览、纯图形幻灯片的标准 PDF 和分块 PNG 输出，以及部分未加密 PDF 的页面属性、导航、文字读取、搜索、单栏文字恢复、页面提取与合并。托管读取器支持符合条件的增量版、线性化版、混合交叉引用和对象流。对于带前导数据的文件，交叉引用偏移可以从文件起点或 PDF 文件头起算。页数读取可容忍部分不影响页树的页面几何缺陷。普通读取支持最多 256 个修订，受总解析预算约束。文字读取覆盖符合条件的 TrueType 和带 ToUnicode 映射的水平复合字体，也支持 WinAnsi Type 1 字体，以及采用 Adobe StandardEncoding、MacRoman 和受支持的字形替换的标准 Courier、Helvetica 和 Times。托管搜索覆盖符合条件的旋转文字、复用内容和语义标记。整本重排保留符合条件的 PDF 永久文件标识、文档信息、目录名称树、印前分色组和文件尾部的私有字符串。摘页可保留存于间接对象中的作者、主题和关键词，并在用户确认后移除受支持的名称树和分色关联。Word PDF/UA 的结构标签由托管写入器生成，合规校验使用 veraPDF。

`.NET` 密码学 API 可校验符合条件的单修订 PDF。传统 RC4 和标准 AES-128 的 ASCII 口令，以及符合托管 SASLprep 范围的 AES-256 Unicode 口令，可验证用户或所有者身份及有效权限。AES-256 写入器应用规范化、双向文字校验和 127 字节限制，并拒绝处理后为空或与用户口令相同的所有者口令。获得提取权限后，可复制、查找及恢复符合条件的文字。用户凭据为空的受保护 PDF 也要求显式授权。

托管文字恢复支持采用 12 款拉丁标准 Type 1 字体的符合条件的 PDF，保留段落顺序、字号和粗斜体，并记录未恢复的图形。托管整本重排也可保留符合条件的 LibreOffice 混合 PDF 中的 ODF 附件，原本失效的文档校验值在重排后仍保持失效。

托管读取器支持符合条件的嵌入式 Type1C、OpenType CFF 以及带 ToUnicode 的水平 CIDFontType0C。文字与字形分别根据 PDF 编码、ToUnicode 和字体字形表解析，查找矩形由 Type 2 轮廓计算。符合条件的单栏拉丁文和中日韩文字可用同一路径恢复。 [CFF 规格](https://adobe-type-tools.github.io/font-tech-notes/pdfs/5176.CFF.pdf) · [Type 2 字形规格](https://adobe-type-tools.github.io/font-tech-notes/pdfs/5177.Type2.pdf)

水平 TrueType 和 CFF 复合字体的托管读取器支持自定义嵌入式 CMap，包括混合码长、字符与范围映射及 `UseCMap` 基础映射。复制与查找使用 ToUnicode 读取文字，查找位置使用 CID 字宽和对应的字体轮廓。Windows 和 Linux 使用仅部署 .NET 与 Works 程序集的环境和 Native AOT 可执行文件，验证了带自定义 CMap 的拉丁文和中日韩 PDF 的复制、查找与 DOCX 恢复。 [PDF CMap 规范](https://opensource.adobe.com/dc-acrobat-sdk-docs/pdfstandards/PDF32000_2008.pdf)

同一托管路径支持 `Identity-V` 及嵌入式 `WMode 1` 的复合字体，并读取 `DW2` 和 `W2` 定位字形。测试使用嵌有三枚 Noto Sans SC 字形的竖排中文 PDF，字体按 SIL OFL 1.1 许可随样本源码和已发布的示例提供。 [字形样本许可](../samples/Jalium.Works.Sdk.Headless/VerticalPdfFont.OFL.txt) · [PDF 32000-1 §9.7](https://opensource.adobe.com/dc-acrobat-sdk-docs/pdfstandards/PDF32000_2008.pdf)

`Jalium.Works.Output` 使用项目自有实现读取 PDF 页数、原样导出和整理页面。页树验证最多支持 512 个修订，受总解析预算约束。原样导出逐字节保留输入文件。文字复制、搜索和恢复可读取 ASCII85、ASCIIHex、Flate，以及 ASCII85 或 ASCIIHex 后接 Flate 的内容流。这些过滤器和默认解码参数也可以通过间接对象声明。

未加密 PDF 的托管复制、搜索和 OCR 重复文字检查支持符合条件的命名 `ActualText` 属性。LibreOffice 导出的符合条件的嵌入式 TrueType 子集通过 `ToUnicode` 读取文字，并用字体的 Macintosh 编码表查找字形和搜索坐标。

`Jalium.Works.Output` 和 CLI 的依赖图已移除 PdfPig。PDF 文字复制、搜索、可编辑恢复和固定页面摘要由自有读取器实现。文字读取支持符合条件的 Type 3 字体，并在缺少逐字映射时使用文档提供的 `ActualText`。水平连续段落或位置分离的文字可按页面坐标恢复，其他已读取的文字可沿 PDF 内容流顺序恢复。超出当前结构、字体或加密支持范围时返回读取错误。

`PdfSdk.ProtectCopyAsync` 可用托管写入器为符合条件的未签名 PDF 生成 AES-128 或 AES-256 副本。写入器加密字符串和流，保留永久文件标识、受支持的表单和页面内容，并应用用户口令的打印、提取、批注和编辑权限。受支持的传统交叉引用和压缩对象流来源均可重写。其他口令及超出托管范围的结构使用 PDFsharp 写入。

关闭文字几何时，SDK 可通过托管代码读取符合条件的导入 PDF 或 Excel、PowerPoint 固定页面的尺寸。符合条件的托管工作表和水平幻灯片文字也可生成单词及坐标。Windows 上，符合条件的托管 PowerPoint PDF 可生成与原版式报告一致的 `works-fixed-page-3` 摘要。

`PdfSdk.CreateOcrSearchableCopyAsync` 可使用 .NET 写入符合条件的未加密扫描 PDF。写入器检查已有的可提取文字，保留原始内容流与图像数据，并只在选中页添加用于搜索的不可见文字层。托管读取器可读取本项目生成的 OCR 文字并返回匹配坐标。超出托管处理范围的输入继续使用 PDFsharp 与 PdfPig 兼容路径。

Windows 上，普通 Word 文档可通过系统 DirectWrite 核对字体匹配，再由托管代码度量字形、分页、写入 PDF 和生成分块 PNG。符合条件的复杂文字可使用 DirectWrite 整形，涵盖采用系统常规字形的部分南亚及东南亚文字。托管 Excel PDF 与 PNG 共用工作表分页，包括重复标题、页眉页脚、图表和图片。PowerPoint 的富文本、形状、表格、图表和图片可输出可搜索的 PDF 和支持透明背景的 PNG。与坐标轴对齐的小字号 PNG 绘制可使用 DirectWrite 的灰度字形。导入 PDF 的部分兼容读写由 `Jalium.Works.Pdf` 和 `Jalium.Works.Sdk` 项目提供。

Works 使用自有托管代码执行 Unicode 18.0.0 双向排序。Word 使用受支持的静态 TrueType 字体时，PDF 和分块 PNG 共用 OpenType 整形得到的阿拉伯文、希伯来文和混排拉丁文字及数字位置。整形器使用字体表计算连写、连字、附标位置和字距。PDF 字体映射保留原文字簇，Works 可读取原文并查询命中位置。该导出和查找流程在 Windows 与 Linux 上均通过仅部署 .NET 和 Works 程序集的测试，并验证了 Native AOT 运行。部分文字或字体仍由兼容路径处理。 [Unicode 双向算法](https://www.unicode.org/reports/tr9/tr9-52.html) · [OpenType 整形规格](https://learn.microsoft.com/en-us/typography/opentype/spec/chapter2)

天城文使用同一输出路径。Works 按正字法音节应用字体的连字、半形、前置元音和附标规则，PDF 的查找选区覆盖整个字簇。Windows 验证了 Nirmala UI，Linux 验证了受控字体目录中的静态 Noto Sans Devanagari，均覆盖常规与粗体。 [天城文 OpenType 规格](https://learn.microsoft.com/en-us/typography/script-development/devanagari)

符合条件的泰文、老挝文和孟加拉文也由 Works 执行 OpenType 整形。Word SDK 已在 Windows 和 Linux 验证常规与粗体字形、可搜索 PDF 和分块 PNG，验证环境包括仅部署 Works 与 .NET 的进程及 Native AOT。PDF 保留连写控制字符，查找选区使用可见字形。 [Unicode 泰文与老挝文规范](https://unicode.org/versions/Unicode17.0.0/core-spec/chapter-16/) · [孟加拉文 OpenType 规格](https://learn.microsoft.com/en-us/typography/script-development/bengali)

Windows 和 Linux 的公开 PowerPoint SDK 可在只部署 .NET 和 Works 程序集的环境中输出符合条件的纯图形、旋转文字和富文本幻灯片 PDF、PNG。符合条件的水平富文本 PDF 同时可以生成字体清单与版式报告。

公开 Word SDK 也在两平台的同类部署中验证了符合条件的多页样式文档 PDF、整页 PNG 和裁剪 PNG。托管输出沿用相同的分页与页内位置。

Linux 渲染器在系统字体目录或 `FONTCONFIG_FILE` 指定的受支持目录中匹配静态 TrueType 和 OpenType CFF 字体。PDF 内嵌许可允许的字体，CFF 按使用字形生成子集。PNG 可提示 9 至 24 个设备像素的受支持直立 TrueType 字形，复合字形、部分附标、旋转文字和 CFF 字体使用轮廓绘制。 [OpenType CFF 规格](https://learn.microsoft.com/en-us/typography/opentype/spec/cff)

具有静态轮廓的字体可用于固定页面。Works 支持 COLR 的版本 0 分层格式及 CPAL 调色板，版本 1 字体也可使用其中的版本 0 记录。只有位图或超出当前彩色绘制范围的字体可能使用单色轮廓或替代字形。 [COLR 规格](https://learn.microsoft.com/en-us/typography/opentype/spec/colr) · [CPAL 规格](https://learn.microsoft.com/en-us/typography/opentype/spec/cpal)

古木基文、古吉拉特文和泰米尔文使用同一个托管音节整形器，并按各自的规则处理元音重排、辅音连写和附标定位。Windows 可对其他适用字体调用系统 DirectWrite。排版超出当前复杂整形支持范围时，导出返回不支持错误。当前源码构建的运行时依赖图已移除 HarfBuzzSharp 及其原生包。测试项目单独引用 HarfBuzzSharp，以对照字形、字簇、字距和位置。 [古木基文 OpenType 规范](https://learn.microsoft.com/en-us/typography/script-development/gurmukhi) · [古吉拉特文 OpenType 规范](https://learn.microsoft.com/en-us/typography/script-development/gujarati) · [泰米尔文 OpenType 规范](https://learn.microsoft.com/en-us/typography/script-development/tamil)

Windows 和 Linux 的托管 Word PDF 和 PNG 路径都可绘制符合条件的行内或锚定 sRGB PNG 及无 ICC 配置的 JPEG，支持图片裁剪、旋转、透明通道、浮动层叠和正文环绕。标准 PDF 导出保留符合条件的 JPEG 原始压缩数据。

支持托管固定页面输出的文档也可生成 PDF/A-2b 候选文件。写入器添加归档 XMP、嵌入 sRGB 色彩配置，并保留适用的字体与透明度。候选文件通过外部 veraPDF 验证后才写入目标位置。

[veraPDF](https://verapdf.org/) 和 Java 由使用 PDF 合规验证的宿主提供。兼容性测试使用为项目编写的合成文档，具体来源和生成方式记录在 [兼容性语料](../eng/compatibility/README.md) 中。

桌面插画 `folio.png` 为本项目生成，文件保留 OpenAI 的 C2PA 来源记录。
