# 性能基准

基准记录硬件、操作系统、处理器架构、区域、字体文件摘要、运行配置、被测二进制和样本的 SHA-256。每个序列保留原始观测值及近邻秩 p50、p95。结果用于比较同一台机器和同一基准配置下的版本。

## 运行

从源码工作区构建基准宿主。添加 `-p:WorksBenchmarkVersion=0.15.2` 可让宿主从本地 NuGet 源加载已打包版本。

```powershell
dotnet build eng/performance/Works.Performance.csproj -c Release
./eng/Test-WorksPerformance.ps1 -Harness eng/performance/bin/Release/net10.0/Works.Performance.dll `
    -CliBinary /path/to/Jalium.Works.Cli.exe -DesktopBinary /path/to/Jalium.Works.exe `
    -Iterations 20 -StartupRuns 5 -Concurrency 4
```

启动验证仅使用合成文件、隔离配置和测试进程自己的 UI Automation 窗口。省略某个二进制时，相应入口标为待测。Linux 无界面环境可提供 Linux CLI，省略 Windows 桌面参数。结果目录含 `performance.json`、原始时间及生成的样本。默认放在源码工作区的 `artifacts` 中。

## 测量范围

| 场景 | 测量范围 |
| --- | --- |
| Excel 样本 | 同一组公式与两个填充密度。2.5 万或 25 万个输入分布在工作表的 1,048,576 行，另有 512 个查询公式 |
| 普通单元格提交 | 对已打开的工作簿提交一次 `SetCells`，每次输入不同并校验修订推进 |
| 增量重算 | 编辑后通过 SDK 查询 512 个公式，逐个对照新建计算图的结果。另记新建计算图及读取相同公式的用时 |
| 桌面首屏 | 从新进程启动到目标工作簿的首个公式单元格显示预期值，可通过 UI Automation 读取 |
| 桌面输入与定位 | 通过界面输入后等待相依公式可读，或调用地址定位后等待最后一行进入视口 |
| Word 首个固定页 | 用固定样本输出页面 1 的 96 DPI PNG，分开记录已预热 SDK 和新 CLI 进程 |
| 混合输出 | 按配置并发提交 PDF 和 PNG 请求，记录整批时间并在计时后检查 PDF 文本 |

新进程测量保留操作系统文件缓存。每轮桌面启动使用新配置。SDK 的三个预热样本不进入统计。峰值内存使用被测进程的工作集峰值，托管分配来自基准宿主进程的分配计数。p95 受样本数限制，桌面启动的默认 5 个样本中 p95 等于最大值。后台系统负载随运行环境变化。实体打印机、PowerPoint 与 PDF 编辑器交互、Windows Arm64 和 Linux 桌面待单独验收。

## Windows x64 实测

在 Windows 构建 26340 上，以同一份包含 25 万个输入和 512 个公式的工作簿比较 0.15.2 与 0.16.1。以 SHA-256 核对了两次的三个样本。桌面使用各版本的 Native AOT 产物，SDK 使用各版本独立 NuGet 包。

| p95 | 0.15.2 | 0.16.1 |
| --- | ---: | ---: |
| SDK 编辑后查询 512 个公式 | 50.06 ms | 0.81 ms |
| 桌面输入至相依值更新 | 66.09 ms | 8.88 ms |
| 桌面定位到第 1,048,576 行 | 待测 | 17.61 ms |
| 桌面首屏 | 2,484.67 ms | 2,128.41 ms |

前三项每组 20 次，首屏每组 5 次。0.16.1 桌面工作集峰值为 481,415,168 字节。不同硬件、样本密度和公式结构需要重新测量。
