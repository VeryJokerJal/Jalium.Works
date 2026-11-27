# 第三方依赖

Jalium Works 源码采用 Apache-2.0。项目文件和 NuGet 锁文件记录实际使用的依赖版本。还原或重新分发依赖时以相应版本附带的许可证和声明为准。

| 依赖 | 用途 | 许可证 |
| --- | --- | --- |
| [Jalium.UI](https://github.com/VeryJokerJal/Jalium.UI) | 桌面控件、JALXAML 和渲染 | MIT |
| [SkiaSharp 与 HarfBuzzSharp](https://github.com/mono/SkiaSharp) | 固定版式绘制与文字整形 | MIT，原生包含附加声明 |
| [PDFsharp](https://github.com/empira/PDFsharp) | PDF 操作和输出 | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) | PDF 阅读与文字提取 | Apache-2.0 |
| [MimeKitLite](https://github.com/jstedfast/MimeKit) | 读取和写入邮件 | MIT |
| [.NET 与 ASP.NET Core](https://dotnet.microsoft.com/) | 运行时、AOT 与服务端 | MIT，发布分发包含相应的第三方声明 |

[veraPDF](https://verapdf.org/) 和 Java 由使用 PDF 合规验证的宿主提供。兼容性测试使用为项目编写的合成文档，具体来源和生成方式记录在 [兼容性语料](../eng/compatibility/README.md) 中。

桌面插画 `folio.png` 为本项目生成，文件保留 OpenAI 的 C2PA 来源记录。
