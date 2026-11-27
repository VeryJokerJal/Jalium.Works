# Jalium Works

Jalium Works 是面向 Windows x64 的原生办公工作区。桌面端提供文字文档、电子表格、演示文稿、PDF、本地笔记和邮件。Jalium Works SDK 提供无窗口的文档读取、事务编辑、计算、固定页面布局和导出，并提供可嵌入的 Jalium 控件包。

## 桌面端

使用 .NET 10 SDK 从解决方案构建并启动。

```powershell
dotnet restore Jalium.Works.slnx --locked-mode
dotnet run --project src/Jalium.Works.Desktop
```

- 工作区提供本地最近文件、固定、名称检索、模板、多标签，以及恢复副本。首次启动生成可以编辑的样例。
- 文字编辑支持段落样式、对齐、字符格式、查找替换、纸张和方向。正文画布显示 PNG 和 JPEG 图片，可调整尺寸、裁剪、旋转、定位、环绕和替代文字。固定页面支持中文禁则、标点挤压、中西文间距和段落两端对齐。页眉页脚支持首页、奇偶页和动态页码。
- 工作簿使用稀疏单元格、虚拟网格、跨表引用、选区、基础格式和公式填充。支持冻结窗格、多键排序、命名公式与区域、条件聚合以及 XLOOKUP、INDEX 和 MATCH 等查找与引用函数。普通单元格编辑按已提交的变更地址增量重算。支持整行整列聚合、直接定位单元格和可取消查找。插入或删除工作表行列时，在同一事务中调整受支持的单元格及范围引用。
- 演示支持幻灯片重排、复制、隐藏、文本框、基础形状、PNG/JPEG 图片、表格、演讲备注及放映。表格可合并单元格、调整行列尺寸和格式，并保存为可编辑的 PPTX。
- PDF 支持原生页面显示、页码导航、可展开的书签和命名目标、文字检索、复制本页和打印预览。页面整理可以重排、旋转、裁剪、选页提取和合并，并保存到独立文件。
- Word 正文支持项目符号、多级编号、分节和节内页码重启。目录窗格按标题和书签定位，并可生成带页码和内部链接的 DOCX 目录副本。Excel 支持工作簿结构与工作表编辑保护，可为选区开放编辑并保留 XLSX 规则。
- Word 可插入并更新原生 DOCX 目录域。Excel 可预览分列、编码导入、类型转换及去重。PowerPoint 支持对象点击跳转。PDF 批注支持标记、便笺、手绘、图章和回复，可保存独立副本并重新打开编辑。
- Word 支持正文和表格批注线程。Excel 支持绑定数据的原生 XLSX 图表。PowerPoint 提供自动推进和多种切换效果。PDF 支持原生 AcroForm 填写、校验和外观更新。
- Word 支持图片和表格题注，以及随对象移动更新的交叉引用。Excel 可从单元格检查公式依赖、求值步骤和错误来源。PowerPoint 可编辑随 PPTX 保存的图表数据。PDF 可永久删除标记区域并导出清除原元数据的副本。
- Word 可折叠、移动和调整整章的标题层级。Excel 支持行列大纲和分类汇总。PowerPoint 支持单页排练重录，并可单独编排对象的阅读顺序。
- 文字、工作簿和演示的打印预览可将当前页导出为 144 DPI PNG。SDK 和 CLI 可设置页码、DPI、裁剪区域和透明背景。
- 笔记支持层级组织、空间画布与对象检索。邮件支持本地 EML 导入、原件导出、筛选与持久草稿。
- 通讯录支持个人分组、组织目录快照、vCard 和可撤销的重复项合并。邮件草稿可按姓名、组织或邮箱选择收件地址。
- Word 原生 DOCX 图表可编辑数据，并用于固定页面输出。Excel 原生 XLSX 图表可调整轴、网格、标签与图例，并设置线性趋势线和误差线。

已识别的格式差异会进入界面报告。原包未改动时可以复制原始字节。需要降级的编辑结果走另存副本流程。

## Jalium Works SDK

按产品引用 `Jalium.Works.Word`、`Jalium.Works.Excel`、`Jalium.Works.PowerPoint`、`Jalium.Works.Pdf`、`Jalium.Works.Notes` 或 `Jalium.Works.Mail`。每个包提供 `net10.0` 无界面 API，Windows 目标同时提供专属 Jalium 控件和默认 JALXAML `ControlTemplate`。宿主可通过产品入口的 `CreateTheme()` 加载样式，也可覆写配色或替换模板。共享 SDK 提供文档会话、事务和服务客户端。

```powershell
dotnet pack Jalium.Works.slnx -c Release --no-restore -p:WarnOnPackingNonPackableProject=false -o artifacts/nuget
```

完整接口、包引用、无窗口宿主、桌面嵌入及主题替换用法见 [SDK 接入指南](docs/SDK.md)。

## 转换服务

`Jalium.Works.Server` 提供远程转换、受控文档和版本历史。客户端可以提交转换、下载制品、提交带基线版本的类型化编辑，并恢复历史版本。服务按租户及调用方授权。文档所有者可查询操作审计，调用者可预览和导出自己请求及后台转换的脱敏诊断。[服务部署与验证](docs/Service.md)

## 发布与验证

```powershell
dotnet test Jalium.Works.slnx -c Release --no-restore
dotnet publish src/Jalium.Works.Desktop -c Release -p:WorksNativeAot=true -p:RestoreLockedMode=true -o artifacts/desktop-win-x64-aot
```

当前交付配置为 0.37.0 阶段版。Windows x64 桌面、CLI、服务和独立 SDK 示例提供 Native AOT 发布配置，Linux x64 提供无窗口 SDK、CLI 和服务发布配置。[Native AOT 构建与验收](docs/Aot.md) · [性能基准](docs/Performance.md)

实时协作、专业应用、遗留文件深度兼容、完整 Office 对标语料及其他平台的验收仍待实施。[阶段交付与能力](docs/DeliveryProfile.md)和[公开需求追踪表](docs/requirements.csv)记录逐项编号、状态和实现证据。

## 开源许可证

Jalium Works 源码采用 [Apache-2.0](LICENSE)。依赖项保留各自的许可证。[第三方依赖与声明](docs/ThirdParty.md)
