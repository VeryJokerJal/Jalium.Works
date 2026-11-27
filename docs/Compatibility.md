# 兼容基准与发布覆盖

PowerPoint 基准使用自有合成的品牌评审文稿。配置记录 Microsoft PowerPoint 的平台、版本、渠道、界面语言和可执行文件摘要，并记录对照机器的 Windows 构建、区域、时区及四个字体文件的摘要。参考图由 PowerPoint 的 `Slide.Export` 生成，画布为 960 × 540 像素。打印驱动验收独立记录。源码中的基准配置和样本位于 `eng/compatibility`。[PowerPoint Slide.Export](https://learn.microsoft.com/en-us/office/vba/api/powerpoint.slide.export) · [Office 更新渠道](https://learn.microsoft.com/en-us/intune/configmgr/sum/deploy-use/manage-office-365-proplus-updates)

使用源码工作区保留的参考像素复测。传入 `-CaptureReference` 可在符合基准配置且 PowerPoint 空闲的机器上重导出参考图，并核对解码后的像素。脚本分别计算纯色形状边界和文字行边界，按区域记录通过、文字缺失、行数差异和布局偏移，文字墨迹还区分边沿一像素噪声。报告包含被测 CLI、样本、基准和输出图的摘要。

```powershell
./eng/Test-PowerPointVisualBaseline.ps1 -CliPath ./artifacts/cli-win-x64-aot/Jalium.Works.Cli.exe
```

当前版本通过 3 个形状区域和标题文字，共 4 个区域。七处文字的边界误差均在 2 像素以内，其余六处文字仍有超过阈值的笔画差异。复测会写出 `report.json`，任何超阈值区域均计为差异。整套文稿的其他页面和其他格式仍需扩充测试语料。

Windows 发行脚本生成 `docs/release-coverage.json`，分开统计优先级、读取、呈现、编辑、计算、执行、导出和往返，并列出所有未完成的 P0。`-VerifyVisual` 使用待打包的 CLI 和 SkiaSharp 库重新渲染并对照，随后校验暂存文件的摘要。`-RequireCompleteMatrix` 还检查全部需求、视觉对照和 P0/P1 语料分类覆盖。阶段发布记录这些差异。真机平台和完整语料验收还需核对各自的证据。

合成兼容语料包含正常、边界和无效文件，按需求编号记录来源、预期结果和摘要。`-VerifyCorpus` 用待打包的 CLI 执行语料，发行报告记录通过数与 P0/P1 用例分类覆盖。真实脱敏语料及其余需求的用例仍待补充。[语料与复测](../eng/compatibility/README.md)
