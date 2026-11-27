# 兼容性语料

`corpus.json` 记录语料版本、预期行为基线、样本来源、文件摘要、适用需求和逐步检查。当前语料有 12 个合成用例，分别覆盖 DOCX、XLSX、PPTX 和 PDF 的正常、边界与无效输入。合成文档内的文字和数字专为测试编写。现有 PowerPoint 参考图与配置继续由视觉基准维护，语料校验器会核对其文件摘要和来源关系。OOXML 和 PDF 样本按各自的文件结构编写。[ECMA-376](https://ecma-international.org/publications-and-standards/standards/ecma-376/) · [PDF 32000-1](https://opensource.adobe.com/dc-acrobat-sdk-docs/standards/pdfstandards/pdf/PDF32000_2008.pdf)

## 验证

从工作区用 PowerShell 7 启动校验器。将 CLI 路径替换为待验证的可执行文件或托管 CLI DLL。PowerPoint 固定版式搜索用例需要渲染环境具备简体中文字体。

```powershell
./eng/Test-CompatibilityCorpus.ps1 -CliPath 'C:/build/Jalium.Works.Cli.exe'
```

校验器核对样本 SHA-256、来源、视觉配置和规格的 450 个需求编号，在独立运行目录中向 CLI 提交测试。它对照退出码、结构化结果、搜索命中和输出文件。原样副本按字节比对。拒绝转换时检查目标文件未写入。`artifacts/compatibility-corpus-*/report.json` 记录候选文件哈希、每个样本的结果及各需求关联的通过用例。任一用例失败时，校验器保留报告并返回失败。

在 Windows Native AOT 0.15.2 上，12 个用例全部通过。通过用例关联到 13 个需求，其中 6 个具备三类通过用例。关联数统计用例的测试范围，验收状态仍由对应需求的所有条件决定。其余高优先级需求的三类样本、已授权并完成脱敏审查的外部样本以及更广泛的无效文件类型仍待收集。PowerPoint 精确像素对比由 `eng/Test-PowerPointVisualBaseline.ps1` 执行。

## 维护样本

Windows PowerShell 7 下可将生成的样本写入空目录，并与 `corpus.json` 中记录的摘要核对。

```powershell
./eng/compatibility/New-SyntheticFixtures.ps1 -Destination artifacts/corpus-reproduced
```

新增或更新用例时记录来源、生成版本、所覆盖的行为和预期结果。整理外部资料前应先核验授权与脱敏结果，再更新来源审查和可审计的摘要记录。审查范围包括正文、隐藏工作表或幻灯片、文档属性、批注、附件及关系目标。
## PDF 数字签名样本

`fixtures/pdf-signature-synthetic-valid.pdf` 由 `PdfSignatureTests.CreatePdf` 的测试构造生成。它使用仅在本地进程内创建的临时 RSA 私钥及自签名证书，PDF 仅嵌入公钥证书。完整性预期通过，系统证书链预期不受信任。

`fixtures/pdf-signature-synthetic-tampered.pdf` 来自同一输入，其中一个已签名字节发生了变化。字节范围仍覆盖当前文件，分离式 CMS 验证应失败。
