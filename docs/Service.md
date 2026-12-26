# Jalium Works 转换服务

服务可以独立运行，并由 Jalium Works SDK 调用。`WorksJobClient` 提交转换任务，`WorksDocumentClient` 管理文档及其版本。转换进程从本地队列读取任务，提交成功状态后才发布制品。

## 本地启动

构建解决方案。在仅当前账户可访问的目录中创建 JSON 身份清单。每条记录包含 `tenantId` 和 `subjectId`，两者各用一个 GUID。个人服务令牌和作业账户还需提供 `tokenSha256`。为这些账户分配使用安全随机源生成的高熵令牌，服务保存令牌的 UTF-8 SHA-256 十六进制摘要。[组织账户](#组织登录和设备会话)使用 `externalSubject`。可选的 `displayName` 用于协作者列表和通知。调用方可通过 SDK 将实际令牌保存在 Windows 凭据管理器，或使用宿主的系统凭据库。下面的命令使用已准备好的身份清单。[SDK 凭据配置](SDK.md#远程转换)

```powershell
dotnet build Jalium.Works.slnx --no-restore
$env:JALIUM_WORKS_SERVICE_KEYS = (Resolve-Path './service-keys.json').Path
$env:JALIUM_WORKS_SERVICE_DATA = Join-Path $PWD 'artifacts/service-data'
$env:JALIUM_WORKS_WORKER = (Resolve-Path './src/Jalium.Works.Cli/bin/Debug/net10.0/Jalium.Works.Cli.dll').Path
$env:JALIUM_WORKS_WORKERS = '2'
dotnet run --project src/Jalium.Works.Server --no-build -- --urls http://127.0.0.1:5184
```

数据目录由单个服务实例独占，包括上传、任务记录和制品。复制部署时一并携带 CLI 发布目录，`JALIUM_WORKS_WORKER` 可指向该目录的 DLL 或自包含可执行文件。公网入口需要 HTTPS，环回地址用于本地开发。通过 ASP.NET Core 配置证书和监听地址。[Native AOT 服务与工作进程](Aot.md)

`WorksDocumentClient.SearchAsync` 搜索当前有权读取的文档名称、正文和批注，可按产品类型、字段或文档筛选。结果包含当前修订和类型化 UTF-16 锚点。`ResolveSearchHitAsync` 重新验证文档权限和修订。服务在发出摘要和定位结果前分别校验权限，撤权和过期授权会阻止暖缓存继续提供文本。PDF 默认仅检索文件名。按请求可分别启用可选择的正文和可见批注。搜索服务尚不执行 OCR，也不跨进程共享索引。

## Linux 无窗口部署

在 Ubuntu 24.04 x64 运行 Native AOT 服务时，分别挂载服务和 CLI 的完整发布目录，令 `JALIUM_WORKS_WORKER` 指向容器内的 CLI 可执行文件。以专用账户运行，单独挂载可写的数据目录，并将身份清单和 HTTPS 证书作为只读文件提供。可用静态 OpenType 字体放在 `/usr/local/share/fonts` 或任务配置的受控字体目录。

含文字的 PDF 或 PNG 渲染找不到可用字体时，作业返回 `FIXED_PAGE_FONTS_UNAVAILABLE`，不发布制品。安装适用字体后可使用新的幂等键重新提交。CI 额外在干净的 Ubuntu 24.04 运行时容器中验证固定字体的文本 PDF、PNG 裁剪、文档验证和缺字体失败。 [容器验收](Aot.md#linux-容器验收)

## 停机备份与恢复

先停止使用该数据目录的服务和工作进程。服务可执行文件提供 `backup` 和 `restore` 命令，使用同一份目录锁判断数据是否处于可备份状态。备份文件应写入数据目录之外的受控位置，恢复应使用尚不存在的新目录。

```powershell
./Jalium.Works.Server.exe backup --data D:/works/data --output D:/works/backups/checkpoint.zip --keys D:/works/principals.json
./Jalium.Works.Server.exe restore --backup D:/works/backups/checkpoint.zip --data D:/works/restored
```

备份保存文档、历史版本、权限、转换状态和制品、引用资源、组织策略历史及审计链。备份与恢复均校验可达资源和摘要。恢复在相邻临时目录完成校验，再将目录发布到目标路径。管理员可以先用恢复目录运行隔离验证，再切换 `JALIUM_WORKS_SERVICE_DATA`。

恢复后的待上传文件可使用原始上传计划从第一个分块重新发送。恢复前已提交的文档随版本档案一起恢复，可按原幂等键取回。

备份采用未加密 ZIP，内含审计完整性密钥。`--keys` 可选，给定后会保存服务身份摘要清单，恢复位置为新目录下的 `configuration/principals.json`。使用恢复清单时将 `JALIUM_WORKS_SERVICE_KEYS` 指向该文件。真实令牌、TLS 证书、工作进程文件和外部环境配置由部署方管理。备份目录应保留管理员访问控制。

```powershell
./eng/Verify-ServiceBackup.ps1 -ServerPath artifacts/server-win-x64-aot/Jalium.Works.Server.exe `
    -WorkerPath artifacts/cli-win-x64-aot/Jalium.Works.Cli.exe -OutputDirectory artifacts/backup-proof
```

## 组织登录和设备会话

个人账户可以用已有服务令牌签入。组织账户通过系统浏览器登录，Works 不接收组织密码。每个账户最多保留 12 个活动设备会话。服务进程最多保留 4096 个会话，每个会话最多轮换 256 次。重启服务会注销全部设备，备份和还原不会复活会话。每个会话默认有效 12 小时，短期访问令牌默认有效 15 分钟，均受会话到期时间限制。

| 配置 | 用途 |
| --- | --- |
| `JALIUM_WORKS_SESSION_MINUTES` | 会话绝对时限，1 至 1440 分钟。刷新不会延长时限 |
| `JALIUM_WORKS_ACCESS_MINUTES` | 单个访问令牌时限，1 至 60 分钟 |
| `JALIUM_WORKS_IDENTITY` | 可选的组织配置 JSON 文件路径。存在组织账户时必须设置 |
| `JALIUM_WORKS_IDENTITY_SECRET` | 由宿主的密钥管理服务在启动时注入进程环境。应用读取后清除此环境变量，转换工作进程不继承该值 |

### 配置组织身份

在身份提供方登记 Works 客户端，允许授权码流程、S256 PKCE 和回调地址 `http://127.0.0.1:{随机端口}/works/callback`。浏览器使用[原生应用环回回调](https://www.rfc-editor.org/rfc/rfc8252.html#section-7.3)和 [PKCE](https://www.rfc-editor.org/rfc/rfc7636.html)。令牌交换与[令牌内省](https://www.rfc-editor.org/rfc/rfc7662.html)在服务端完成，两者使用相同客户端的 HTTP Basic 认证。实际部署使用 HTTPS。测试环境还允许地址为 `127.0.0.1` 的 HTTP 身份服务。

下面是组织配置文件示例。每个服务进程使用一个签发方。客户端密钥通过上表中的环境变量单独注入。

```json
{
  "issuer": "https://login.example.com",
  "audience": "works-api",
  "clientId": "works",
  "authorizeEndpoint": "https://login.example.com/authorize",
  "tokenEndpoint": "https://login.example.com/token",
  "introspectionEndpoint": "https://login.example.com/introspect",
  "scope": "works",
  "requireMfa": true
}
```

在 `JALIUM_WORKS_SERVICE_KEYS` 的 JSON 数组中为该账户加入一条组织映射。将示例主体替换为身份提供方返回的稳定 `sub`。一个外部主体只能对应一个 Works 账户，组织账户不能再配置个人服务令牌。

```json
{
  "tenantId": "d133319f-3d56-42cc-8595-5490a1b9eb40",
  "subjectId": "727f0876-7735-4b26-bfe1-d8f817963b78",
  "externalSubject": "employee-1037",
  "displayName": "林然"
}
```

身份提供方应在授权时执行多因素认证，并在内省响应的 `amr` 中返回 [`mfa` 标记](https://www.rfc-editor.org/rfc/rfc8176.html)。`requireMfa` 默认为真。登录还会校验 `active`、`iss`、`sub`、`aud`、`client_id`、`scope`、`exp` 和可选的 `nbf`。组织会话的到期时间不会晚于该次授权的到期时间。Works 当前仅在登录时执行内省。需要立即注销时使用 Works 设备管理，身份服务后续单独撤销授权不会主动通知 Works。

### 限制作业账户

为自动转换创建独立的租户内主体，在令牌摘要条目上设置 `"conversionOnly": true`。该账户只能提交转换及验证作业，查看、取消、重试或重放自己的作业并下载自己的制品。禁止访问文件空间、共享链接、会话和组织管理。作业账户不能具有管理员权限。同一主体的多条令牌记录必须具有相同的授权范围。

### 设备接口

| 方法与路径 | 操作 |
| --- | --- |
| `POST /v1/sessions` | 用个人服务令牌及 JSON 字段 `deviceName` 创建会话。现有设备会话不能再派生会话 |
| `GET /v1/sessions/organization` | 返回组织授权页地址、签发方、客户端 ID、作用域与多因素要求 |
| `POST /v1/sessions/organization` | SDK 提交设备名、授权码、环回端口和 PKCE 校验值。服务只访问配置的身份服务端点 |
| `POST /v1/sessions/refresh` | 在 Bearer 请求头中传入当前刷新令牌。返回新的访问和刷新令牌 |
| `GET /v1/sessions` | 查询当前账户的设备、登录方式、最近认证和到期时间。设备请求同时返回当前设备 ID |
| `DELETE /v1/sessions/{id}` | 注销本账户指定设备 |
| `DELETE /v1/sessions/others` | 注销除当前设备之外的会话 |

刷新使用[单次轮换和重放检测](https://www.rfc-editor.org/rfc/rfc9700.html#section-4.14)。服务在内存中保留令牌摘要。重用旧刷新令牌会注销对应设备。注销后，原访问和刷新令牌均不可用，从该设备打开的共享文档、共享文件夹及其子文件的访问凭据也会失效。已完成的下载、原始共享链接和个人服务令牌各自独立。要撤销原始链接或替换个人令牌，需通过相应的链接管理或服务密钥清单操作。

## 组织管理与服务控制台

在服务端密钥清单中，为指定账户的条目添加 `"administrator": true`，然后重启服务。同一租户中同一账户的所有凭据条目必须指定相同角色。省略该字段时为普通成员。普通成员不能读写控制台，同一组织的文档所有者也须单独获得管理员角色。管理入口不会授予读取其他成员文档、下载制品或访问其他组织的权限。

桌面端连接文件空间后，管理员可从左栏打开「服务控制台」。可见性由 `GET /v1/files` 返回的 `canAdministerService` 提示。两个管理接口各自重新校验登录身份。

| 接口 | 作用 |
| --- | --- |
| `GET /v1/administration` | 返回当前组织的有效策略、部署上限、成员角色、最近 64 个策略版本、队列计数、最近 30 项作业及最多 50 项错误、断连或策略变更事件 |
| `POST /v1/administration/policy` | 提交 `tenantId`、`requestId`、`baseRevision` 以及 `policy` 或 `restoreRevision` 其中一项，返回已发布的版本和审计追踪标识 |

运行概览中的转换程序状态表示配置的工作进程文件是否存在。槽位数来自服务并行度配置。共享席位只统计启用容量控制的文档。作业存储包括输入、已生成输出和正在预留的空间。分块上传按已登记文件的总长度预留。各指标分别采样，刷新时会丢弃本地尚未提交的更改。

| 策略字段 | 作用与上限 |
| --- | --- |
| `activeJobs` | 活跃作业上限，最少 1 个，受 `JALIUM_WORKS_JOB_TENANT_ACTIVE` 限制 |
| `jobStorageMiB` | 作业空间，最少 1 MiB，受服务总量和 `JALIUM_WORKS_JOB_TENANT_MIB` 限制 |
| `uploadStorageMiB` | 上传暂存，最少 1 MiB，受服务总量和 `JALIUM_WORKS_UPLOAD_TENANT_MIB` 限制 |
| `jobsEnabled`、`uploadsEnabled` | 分别控制提交新作业和登记新的分块上传 |
| `suspendedMembers` | 暂停上述两类提交的普通成员 ID 列表，不能包含管理员、重复 ID 或其他租户的账户 |

策略不会中止在途任务、清理存档、撤销已有文档权限或阻止续传。新产生的作业，包括重放和手动重试，均受新策略约束。恢复历史版本按当前部署上限与成员清单重新验证。服务重启时若降低部署上限，当前有效值取新上限与原策略中较小的值，历史内容保持不变。

每个组织用 `policies/<租户标识>.json` 同时保存当前策略与变更记录。服务先完成原子写入再公布版本。版本 0 代表首次变更前的配置。撤销通过创建新版本恢复历史配置，保留操作人、时间、来源版本与追踪标识。请求以 `ReadAdministration` 和 `ChangeTenantPolicy` 进入服务审计，包含拒绝结果。变更历史和通用审计各有保留窗口。

未授权访问会返回 `ADMIN_REQUIRED`，提交被策略暂停时返回 `POLICY_DENIED`，旧版本写入返回 `REVISION_CONFLICT`。网络中断时可在保留窗口内用原请求标识及相同内容重试。切换组织或收到冲突后请先刷新并核对当前版本。

该版本通过服务配置管理组织和管理员身份。控制台支持成员提交权限、作业与上传策略。成员可在文件空间单独管理自己的设备。连接器和模板管理尚未接入。

## v1 接口

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| GET | `/healthz` | 启动完成后返回 `ready` |
| POST | `/v1/render-jobs?format=Pdf&allowLoss=false&priority=Normal&maximumAttempts=3` | `application/octet-stream` 文件内容，`Idempotency-Key` 为 GUID，`X-Works-Filename` 为 URL 编码后的名称。返回 `202`、作业状态及状态地址 |
| POST | `/v1/render-jobs/png?page=1&dpi=144` | 使用同样的文件内容与请求头提交单页 PNG，返回 `202`、作业状态及状态地址 |
| POST | `/v1/validation-jobs?priority=Normal&maximumAttempts=3` | 使用同样的文件内容与请求头提交只读文档验证，返回 `202`、作业状态及状态地址 |
| GET | `/v1/jobs/{id}` | 阶段、优先级、已开始的尝试次数、下次尝试时间和失败原因。成功时提供 SHA-256、字节数和可用的页数 |
| POST | `/v1/jobs/{id}/replay` | 按已完成的 PDF 或 PNG 作业的原始输入和渲染环境创建新作业。使用新的 `Idempotency-Key` |
| POST | `/v1/jobs/{id}/retry` | 为本人已耗尽重试次数的作业创建新作业，沿用原始输入、格式、优先级和尝试预算。使用新的 `Idempotency-Key` |
| DELETE | `/v1/jobs/{id}` | 请求取消；运行中的任务提交取消后会终止转换子进程 |
| GET | `/v1/jobs/{id}/artifact` | 成功提交的文件，支持范围下载。PNG 使用 `image/png`，验证报告使用 `application/json` |

所有 v1 调用使用 `Authorization: Bearer <token>`。再次提交前把输入流移回原来的位置。相同调用方以同一键提交同一字节及转换参数时复用原任务。键与参数不匹配时返回 `409` 和 `IDEMPOTENCY_CONFLICT`。服务对越权或不存在的作业使用 `404`，避免暴露其他调用方的任务标识。

队列每个作业的输入上限为 96 MiB，活动作业上限为 64，每个调用方上限为 12。子进程并发数为 1–4，单次尝试超时为 3 分钟。当前持久化使用带独占租约的单节点文件系统，服务重启后会读取同一目录。工作进程以服务账户运行，身份清单在启动时加载。部署时依据使用环境配置服务账户权限、目录访问和制品留存周期。

`priority` 接受 `Low`、`Normal` 和 `High`，默认 `Normal`。`maximumAttempts` 包含首次执行，接受 1 至 5，默认 3。所有可派发作业按有效优先级选取。在同一优先级内，先在租户之间轮转，再在租户成员之间轮转，同一成员按入队时间派发。作业就绪后每等待 15 秒提升一级，最高至 `High`。尚未到达重试时刻的作业会等待。

子进程异常终止、执行超时、服务中断或短暂无法启动和保存制品时，剩余尝试按 1、2、4、8 秒退避重新排队。该状态包含 `nextAttemptAt` 和 `lastAttemptError`，服务重启后继续使用已保存的时刻。转换作业遇到输入格式错误或明确的兼容性拒绝时直接进入 `Failed`。可重试错误耗尽预算后，终态同为 `Failed`，并标记 `deadLettered`。所有者可以明确重试，服务核对留档输入摘要，为新作业保存 `retriedFromJobId`。提交幂等性包含格式、兼容性选项、优先级和尝试预算。

文档验证接受 `priority` 和 `maximumAttempts`。它使用只读解析器检查文档结构，并解析 PDF 页树以核对真实页数。任务的 `format` 为 `Validation`。状态中的 `validation` 与下载的 JSON 报告包含相同的 `status`、可识别的格式和文档类型、可用的 PDF 页数及 `findings`。诊断有稳定代码、严重程度和说明。验证报告使用固定的诊断文字，省去文档正文、源路径及异常堆栈。

验证报告的 `status` 可为 `Valid`、`Invalid`、`PasswordRequired` 或 `Unsupported`。文档解析完成后，即使发现结构损坏、需打开密码或格式不受支持，报告也会发布，任务状态为 `SucceededWithWarnings`。若验证进程异常退出，服务按调度预算重试，耗尽后任务进入 `Failed`。验证覆盖 Works 读取器支持的结构和已识别的兼容性问题，适用于导入前检查。

PNG 页码从 1 开始，允许 1 至 1,000，默认 1。`dpi` 允许 36 至 600，默认 144。`crop=x,y,width,height` 以页面左上角为原点，单位为点，每英寸 72 点。省略时输出整页。`background` 接受 `Document`、`White`、`Transparent`，默认 `Document`。裁剪必须在实际页幅内。每边最多 32,768 像素，单张最多 1.6 亿像素。

`at` 使用带时区偏移的 ISO 8601 时间。省略时以原作业受理时间计算日期等字段，自动和手动重试沿用该时间。`culture` 可指定 `zh-CN` 等区域，默认使用不变区域。PNG 参数也参与幂等校验。状态的 `format` 为 `Png`，`pngOptions` 记录请求参数，成功后的 `pngPage` 包含文档修订、页码、DPI、像素宽高、页面区域、背景和 sRGB 色彩空间。`pngEnvironment` 提供实际排版与渲染版本、运行平台、UTC 计算时间、区域、原始页幅和字体清单，包括参与分页和绘制准备的字体指纹、替换与缺字诊断。使用缺少字体来源的旧布局度量时，`fontManifestComplete` 为 `false`。`pixelSha256` 按图像自上而下、从左到右的 RGBA 像素字节计算，排除 PNG 滤镜及压缩数据。非法参数在提交时返回 `400`。页码超出文档实际页数或裁剪超出页面时，作业失败，生成的文件不会发布。

取消和完成在同一作业锁下提交。先提交取消时，运行中的子进程被终止，制品不可下载。先完成时，后来取消返回原成功状态和制品。每次尝试使用独立的文件路径，只有成功记录引用的文件可以发布。重启会清理已登记作业的未提交制品，旧版成功作业的原文件名仍可下载及备份。如果尝试状态在文件写入重试后仍无法持久化，服务会停止处理。恢复存储并重启后，按最后提交的记录继续。

生成 PDF 的作业返回 `renderEnvironment`，包含区域、时区、计算时间、布局版本、运行平台、实际字体及缺字信息。服务保存该报告和输入摘要。SDK 的 `WorksJobClient.ReplayAsync` 使用原始输入和同一计算设置重放，并校验真实字号布局所形成的页数、文字位置和字体清单。匹配失败时作业报告 `RENDER_ENVIRONMENT_MISMATCH`，制品下载只接受成功的作业。PNG 重放沿用原始页码、DPI、裁剪、背景和有效计算时间，核对原始输入、页幅、字体清单、像素摘要和已编码 PNG 摘要后再发布。有输出但缺少完整环境的作业，包括旧版 PNG 作业，仍可下载。对此类作业请求重放返回 `REPLAY_NOT_AVAILABLE`。

PDF 到 DOCX 的任务使用 `format=Docx&allowLoss=true`，从文字层生成可编辑段落。成功状态为 `SucceededWithWarnings`，`pdfTextRecovery` 提供页码、恢复段落范围、阅读顺序策略、无文字页和图形省略说明。源 PDF 保留在作业数据中。这一路径每次最多处理 160 页。

可编辑格式作业使用现有的 `format` 参数。XLSX 转 ODS 使用 `format=Ods`，文字文档转 RTF 使用 `format=Rtf`。接收 RTF、DOC 或 DOT 时，可按兼容性预览迁移到 DOCX 或其他文字格式。新版工作进程的成功结果在 `conversion` 字段包含源文档标识、修订、源与目标格式、`allowLoss` 和逐项兼容性诊断。SDK 通过 `WorksJob.Conversion` 读取同一报告。 [OpenDocument 转换与 SDK](SDK.md#opendocument-电子表格) · [RTF 与 SDK](SDK.md#rtf-文字文档) · [旧版 Word 文档和模板](SDK.md#旧版-word-文档和模板)

### 转换作业配额

| 环境变量 | 默认值 | 允许范围 |
| --- | ---: | ---: |
| `JALIUM_WORKS_JOB_STORE_MIB` | 8192 MiB | 1–65536 MiB |
| `JALIUM_WORKS_JOB_TENANT_MIB` | 2048 MiB | 1–65536 MiB |
| `JALIUM_WORKS_JOB_OUTPUT_KIB` | 98304 KiB | 1–98304 KiB |
| `JALIUM_WORKS_JOB_TENANT_ACTIVE` | 24 个作业 | 1–64 个作业 |
| `JALIUM_WORKS_JOB_CPU_SECONDS` | 120 秒 | 1–3600 秒 |
| `JALIUM_WORKS_JOB_MEMORY_MIB` | 1024 MiB | 8–8192 MiB |

作业存储按节点和租户计算，包括正在上传的输入、留档输入、已发布制品及活动作业的输出预留。验证报告最多预留 128 KiB。租户的有效存储上限同时受节点上限约束。新作业超限时返回 HTTP 429，调用方可通过 `JOB_TENANT_STORAGE_LIMIT` 和 `JOB_STORE_STORAGE_LIMIT` 区分原因。活动作业数达到租户上限时返回 `JOB_TENANT_QUEUE_LIMIT`。全节点最多同时读取 8 份作业上传，每租户占用其中至多 4 份，租户达到该限制时返回 `JOB_TENANT_INGRESS_BUSY`。

服务在作业终止并清理暂存文件后释放未使用的预留空间。重启时依据留档文件和活动作业恢复用量，清理上次进程遗留且未入队的上传暂存。调低上限后继续保留已提交的数据。缺少有效作业记录的孤立输入仍占用容量，可在服务停止后由管理员检查和归档。同一调用方重放已存在的幂等键时，服务直接核对流的摘要，无须写入第二份输入。作业元数据和独立文档库使用各自的限制。

内置工作进程在写入暂存制品时执行输出文件上限。自定义外部工作进程在退出后接受制品大小检查。服务在 Windows 和 Linux 每约 100 毫秒采样直接工作进程的累计 CPU 用时及驻留内存，触及预算后终止工作进程。输出、CPU 和内存超限分别记录为 `WORKER_OUTPUT_LIMIT`、`WORKER_CPU_LIMIT` 和 `WORKER_MEMORY_LIMIT`，作业直接进入失败终态。服务无法确认工作进程退出时，在当前服务实例中保留该作业的输出预留，并停止自动重试。进程树的操作系统硬限制、GPU 配额和各内容缓存的独立预算仍待实现。

## 文档、版本与共享

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| POST | `/v1/documents` | 上传文档字节，附带 `Idempotency-Key` 和 `X-Works-Filename`。返回文档标识和起始版本 0 |
| GET | `/v1/documents/{id}` | 调用方角色、当前版本及导入差异 |
| GET | `/v1/documents/{id}/capabilities` | 当前角色和文档类型对应的能力 |
| POST | `/v1/documents/{id}/commands` | 提交 `baseRevision`、`idempotencyKey`、`edits` 和可选 `allowLoss` |
| GET | `/v1/documents/{id}/versions` | 按 `after` 修订游标和 `limit` 页大小查询历史 |
| GET | `/v1/documents/{id}/changes` | 按同一游标读取新版本及受影响的对象标识 |
| GET | `/v1/documents/{id}/versions/recent` | 倒序读取版本，支持 `before` 独占上界和 `limit`。响应含当前修订、权限、冲突来源和下一页游标 |
| POST | `/v1/documents/{id}/versions/{revision}/label` | 编辑者提交 `label` 和 `expectedLabel`，按现有名称设置或清除版本名称 |
| POST | `/v1/documents/versions/compare` | 提交 `before` 和 `after`，各含 `documentId` 与 `revision`。对两个同类型版本分别验证读取权并返回差异 |
| GET | `/v1/documents/{id}/artifact` | 下载当前版本，响应包含内容摘要 ETag |
| GET | `/v1/documents/{id}/versions/{revision}/artifact` | 下载历史版本，支持范围读取 |
| POST | `/v1/documents/{id}/versions/restore` | 提交当前基线、源版本和幂等键，将旧版本作为新版本恢复 |
| POST | `/v1/documents/{id}/shares` | 所有者为同租户的登记主体设置 `Reader` 或 `Editor`，可附带到期时间 |
| DELETE | `/v1/documents/{id}/shares/{subject}` | 所有者撤回该主体的访问权 |
| GET | `/v1/documents/{id}/audit` | 文档所有者分页查看审计事件，支持 `after` 游标和 `limit` |

导入版保留上传字节。改变语义的命令会生成独立的 JWORK 版本。服务在提交前复核写入者权限和基线版本，更新了基线的并发写入返回 `REVISION_CONFLICT`。相同操作者以同一键和参数重试时返回已有修订。恢复创建新的修订，`restoredFrom` 指向来源，`restoredOverRevision` 指向恢复前的当前修订。两者仍可独立下载、比较和再次恢复。

倒序列表默认返回 25 项，可请求 1 至 100 项。继续翻页时用 `nextBeforeRevision` 作为下一次的 `before`，随后追加的版本不会改变较早页的边界。版本名称可用最多 80 个单行字符，`null` 和空白用于清除。名称与制品分开保存，同时改名时返回 `VERSION_LABEL_CONFLICT`。内容历史包含修订和摘要，访问审计记录操作者、操作和状态。版本比较和改名的审计事件不包含名称及比较摘录。

比较按段落、工作表、单元格地址及演示对象定位变化。响应包含完整计数和最多 160 项明细。PDF 与仅影响封装的变更使用文件字节比较。冲突副本可对照原文件的任意有权读取的版本。 [比较模型与 SDK](SDK.md#版本化文档)

文档上传上限为 96 MiB，类型化命令请求上限为 8 MiB。单租户最多创建 256 份文档，每份文档最多保留 128 个版本及 512 MiB 独立制品。按租户保存版本和内容摘要。同租户的访问者须具有显式角色，撤回后新请求需要重新授权。

## 全文搜索与索引恢复

`POST /v1/documents/search` 接受 `RemoteDocumentSearchQuery`。关键词去掉首尾空格后长度须为 1 到 128 个 UTF-16 代码单元，不能含控制字符。`limit` 为 1 到 100，默认 25。可以指定 `documentId`、`kind` 和 `field`。名称字段还包括工作表名称，正文包括可见的单元格输入、幻灯片文字和讲者备注。

文件空间按该修订中的显示设置建立索引。摘要、预览摘录、命中数和定位使用相同的字段。隐藏内容不会占用结果名额。

- Word 段落含隐藏文字时会整段跳过，避免拼接剩余文字造成位置偏移。相关脚注、尾注和跨过这些段落的批注也不参与检索。无法定位的批注不返回。
- Excel 跳过隐藏工作表及其名称、隐藏或折叠的行列、筛选排除的行和这些位置上的备注与批注。受保护的工作表按单元格的隐藏公式设置决定是否索引公式输入。筛选结果不完整时，服务跳过该表的单元格、备注和批注，并返回 `incomplete: true`。
- PowerPoint 跳过隐藏的幻灯片、隐藏对象及相关讨论。可见幻灯片的讲者备注仍属于正文。

这些规则只控制文件空间的搜索结果。有权下载原件的用户仍可按照原文件权限打开和查看内容。

`field` 取 `Comment` 时会查 Word、PowerPoint 的批注和回复及 Excel 的传统备注。需要工作表线程批注时，另传 `"includeWorksheetComments": true`。批注与回复逐条返回。每个字段只返回首处完整匹配，起点和长度均按 UTF-16 计算。索引截断、摘要和定位都保留完整的 Unicode 文本元素。

| 位置类型 | `targetId` | `containerId` | 坐标 |
| --- | --- | --- | --- |
| `TextComment`、`SlideComment` | 消息 ID | 线程 ID | 无 |
| `WorksheetComment` | 消息 ID | 工作表 ID | `row` 和 `column` 从 0 开始 |
| `WorksheetNote` | 备注 ID | 工作表 ID | `row` 和 `column` 从 0 开始 |
| `PdfPageText` | PDF 模型 ID | 无 | `pageNumber` 从 1 开始，`start` 从本页的 0 开始 |
| `PdfAnnotation` | 消息 ID | 线程 ID | `pageNumber` 从 1 开始，`start` 从该消息的 0 开始 |

查询未加密 PDF 正文时，传 `"includePdfText": true`，并将 `field` 设为 `Content` 或省略。服务按页返回首处命中。未启用该选项时不返回 PDF 正文。页码对应原文件，跳过无文字层的页面时保留原页码。索引不执行 OCR，也不会尝试解锁受保护的文件。单页最多索引 32,768 个 UTF-16 代码单元。

查询 PDF 讨论时，传 `"includePdfAnnotations": true`，并将 `field` 设为 `Comment` 或省略。该选项与正文开关独立。两项均未启用时，只检索 PDF 文件名。服务检查前 256 页，沿用共享审阅的消息 ID、线程 ID 和可见性规则。隐藏、无法辨认原批注、回复关系成环和超过层数限制的消息不参与搜索。单条批注最多保留 16,384 个 UTF-16 代码单元。正文与批注各自有索引和重试状态。

服务先按租户、访问权和回收站状态筛选候选文档，再建立索引。生成响应前重新核对权限、版本和名称。只有仍然可见的结果才影响摘要、`hasMore` 和 `incomplete`。修订在查询期间变化时，服务跳过旧版本。客户端打开结果前须调用 `POST /v1/documents/{id}/search/resolve` 并提交该结果的 `revision` 和 `location`。失去读取权后，旧定位请求返回 404。定位响应本身不授予下载权限。

索引单独使用两个并发名额。同一修订已有解析任务、名额用完、正文读取失败或超出预算时，服务可继续匹配文件名。一次查询给新索引分配约 12 秒，单份冷启动解析在 3 秒后请求取消。读取失败的修订先等待 5 秒，再由后续查询尝试恢复。等待时间逐次翻倍，最长 1 分钟。新修订有独立的恢复状态。

`incomplete: true` 表示授权范围内有内容未参与检索，原因可能是未启用 PDF 正文、某页无法提取文字或索引达到字段、字符上限。此时不能凭零条命中判定文档内没有该词。暂时无法核实正文位置时，服务返回 HTTP 503 和 `SEARCH_INCOMPLETE`。可以稍后重新搜索。 [桌面控件与 SDK](SDK.md#全文搜索与结果定位)

### 核对原文摘录

`POST /v1/documents/search/excerpts` 是只读接口。请求体上限为 16 KiB。`text` 为本次搜索使用的关键词。`sources` 按用户选择顺序提交 1 到 8 条不同来源，每条只含 `documentId`、`revision` 和搜索返回的 `location`。不接受文件名命中、空列表、额外的动作参数或客户端提供的摘录正文。请求无需发送文档内容。

服务按当前账户和租户检查所有文档，复核修订及关键词在该字段中的位置，再从索引读取最多 512 个 UTF-16 代码单元。结果返回前，服务再次核对访问权、回收站状态及各个修订。有一项无法确认时，整批请求失败。失去权限返回 404，版本变化返回 409，索引暂不可用返回 503。错误响应不包含已通过检查的其他摘录。

成功时，`items` 按原顺序包含来源 `source`、片段起点 `sourceStart` 及是否还有后文的 `continues`。原文位于 `source.snippet`。服务不执行原文、访问其中的链接或调用外部模型。审计操作为 `ReadDocumentExcerpts`，不记录关键词和原文。

## 文件共享链接

每份文件可创建最多 32 个有效链接。所有者选择指定账户、组织账户或持有链接的任何人，并配置最长 90 天的有效期及可选密码。指定账户和组织链接使用登记在该租户的 Works 账户。公开链接可匿名打开。查看和评论权限提供按当前修订生成的 PDF 页面预览。评论权限可追加支持的 Word、Excel 和 PowerPoint 批注。编辑权限还可读取 JWORK 编辑快照并提交修订。下载权限单独授权当前版本的完整文件。PDF 文件可以创建查看或评论链接。评论在兼容的未加密、未签名 PDF 中保存为新的原生修订。

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| GET | `/share/` | 浏览器链接入口。复制的链接将密钥放在地址片段中 |
| POST | `/v1/documents/{id}/links` | 所有者或受托账户创建链接，响应中返回一次链接密钥 |
| GET | `/v1/documents/{id}/links` | 按调用者可管理的范围返回权限、受众和到期时间 |
| DELETE | `/v1/documents/{id}/links/{link}` | 撤销调用者可管理的链接 |
| POST | `/v1/shared/open` | 提交链接密钥和可选密码。使用账户链接时附带该账户的 Bearer 令牌。返回文件信息和链接会话令牌 |
| GET | `/v1/shared` | 查询当前版本及链接权限 |
| POST | `/v1/shared/preview` | 将当前版本的 PDF 页面预览入队或查询同一预览的状态 |
| GET | `/v1/shared/preview/{revision}` | 读取已生成的当前版本页面预览。生成中返回 `409 ARTIFACT_NOT_READY` |
| GET | `/v1/shared/artifact` | 下载授权的当前版本，支持 Range 与可选的 `revision` 前置检查 |
| GET | `/v1/shared/review` | 评论及编辑角色读取可见位置和分页批注，接受 `position`、`cell`、`offset`。PDF 的 `position` 为页码。Word 编辑会话传入 `detached=true` 后按线程读取失去定位的批注 |
| POST | `/v1/shared/review` | 评论及编辑角色提交 `RemoteReviewPost`，追加批注或回复 |
| POST | `/v1/shared/review/resolution` | 编辑角色提交 `RemoteReviewResolution`，解决或重开当前 Word、Excel 或 PowerPoint 线程 |
| POST | `/v1/shared/review/anchor` | 编辑角色提交 `RemoteReviewAnchorRepair`，将失去定位的 Word 线程明确关联到新段落 |
| GET | `/v1/shared/editing/{revision}` | 编辑者读取指定当前版本的 JWORK 模型 |
| PUT | `/v1/shared/editing` | 提交 JWORK，附带 `X-Works-Base-Revision` 和 `Idempotency-Key` |
| POST | `/v1/shared/commands` | 提交编辑命令，评论会话仅可追加授权类型的批注 |

使用链接会话令牌访问 `/v1/shared` 及其受保护端点。会话最多持续 45 分钟，最迟随链接到期。服务在每次操作及新修订提交前复核当前权限。撤销、到期或回收文件后，旧会话无法发起新的预览、下载或保存。包含链接凭证与制品的响应使用 `Cache-Control: no-store`。已经合法取得的页面和文件副本由接收者管理。

同一基线只接受一个新的修订。使用原请求和幂等键重试会取得已有结果。编辑及批注提交生成 JWORK，保留先前版本。桌面和浏览器均提供预览旁的批注界面，桌面另提供原生编辑器。服务从已授权身份生成批注署名，并在读取审阅数据及提交前复核访问权限与文档修订。批注响应使用 `Cache-Control: no-store`。原生 PDF 的预览作业与 Office 转换共用持久队列、并发限制、超时和重试。服务按租户、文档、修订、源摘要和预览权限复用结果。它分别保存仅页面和带审阅标记的制品，服务重启后可继续读取。查看链接只得到重建页面，评论及编辑链接可看到由兼容批注几何重新绘制的标记。两种预览都省去原批注的正文、作者及操作，审阅接口单独返回授权讨论内容。每次下载前重新验证修订及标记权限。受密码保护或无法生成独立页面的 PDF 会得到 `SHARE_PREVIEW_UNSUPPORTED`。

线程状态与重新定位沿用文档修订及幂等键，提交前再次核对编辑权限和目标。审计记录分别使用 `SetSharedReviewResolution` 和 `RepairSharedReviewAnchor`。Word 失去定位的线程保留原引用，只向编辑会话提供。 [审阅 SDK](SDK.md#共享审阅)

编辑授权响应提供 `draftScope`，用于跨会话及服务重启匹配本机草稿。它绑定租户、链接、文件和实际访问者。读取和提交继续使用当前有效的链接会话。恢复同步前，SDK 查询当前授权。服务在读取编辑上传流前及正式提交前分别核验访问权限。 [离线草稿接口](SDK.md#离线共享草稿)

### 审阅任务

| 方法 | 路径 | 行为 |
| --- | --- | --- |
| POST | `/v1/shared/review/tasks` | 核对评论或编辑链接、当前文档账户访问权、修订及源批注，分派任务 |
| GET | `/v1/review-tasks` | 按 `scope`、`completed` 和 `offset` 查询任务，或用 `reveal` 定位任务所在页 |
| POST | `/v1/review-tasks/{documentId}/{taskId}/state` | 按任务的 `baseVersion` 完成或重开 |

分派将任务及符合接收偏好的通知一起提交到存档元数据，文档内容沿用原修订。已有任务保留原批注的修订、位置和摘录。文件所有者、创建者和负责人在具有当前文档访问权时可读取和更新任务。备份和恢复包含任务及通知。 [审阅任务 SDK](SDK.md#审阅任务)

### 版本审批

| 方法 | 路径 | 行为 |
| --- | --- | --- |
| GET | `/v1/documents/{id}/approvals` | 读取当前修订、授权可见的审批记录和可选审批人 |
| POST | `/v1/documents/{id}/approvals` | 按当前修订和审批人顺序提交审批 |
| POST | `/v1/documents/{id}/approvals/{approvalId}/decision` | 按审批版本提交通过、退回或撤回决定 |

提交时记录文档修订和 SHA-256。编辑或还原会生成新的修订。审批人通过后流转到下一位，全部通过即结案。服务在每次读取和决定时核对当前账户访问权，决定记录和通知在同一次存档更新内提交。备份包含审批历史及通知。 [版本审批 SDK](SDK.md#版本审批)

### 共享会话容量

可以按 `Text`、`Workbook`、`Presentation` 或 `Pdf` 配置文件或文件夹共享链接中的文档会话。为每种需要限制的类型设置对应的环境变量。以下示例把同一文档的编辑及批注席位设为 4、观看席位设为 24。

```powershell
$env:JALIUM_WORKS_SHARED_CAPACITY__Text__Editors = '4'
$env:JALIUM_WORKS_SHARED_CAPACITY__Text__Viewers = '24'
$env:JALIUM_WORKS_SHARED_CAPACITY__Text__WritesPerMinute = '60'
$env:JALIUM_WORKS_SHARED_CAPACITY__Text__IdleSeconds = '90'
```

| 选项 | 取值范围 | 已配置类型的缺省值 |
| --- | --- | --- |
| `Editors` | 0–64 | 8 |
| `Viewers` | 0–256 | 32 |
| `WritesPerMinute` | 1–6000 | 60 |
| `IdleSeconds` | 10–900 | 90 |

两个席位配置至少有一个大于零。编辑和批注共用写入席位，写入席位满时可使用空余的观看席位。所有可用席位满时返回 `429 SHARE_CAPACITY_FULL`。超出写入速率时返回 `429 SHARE_OPERATION_RATE`。写入预算按账户和文档计算，同一链接的访客共享预算。重新进入沿用当前预算。读取、保活和释放席位可继续进行。直接以账户访问文档的接口沿用文档访问权限。未配置的文档类型沿用现有共享会话行为。

服务为已入场的会话保留席位，空闲到期、关闭或权限失效后释放。写入在处理期间保留已获席位，提交时仍复核共享权限。客户端可调用 `DELETE /v1/shared/admission` 关闭启用容量管理的文档会话。 [共享容量 SDK](SDK.md#共享会话容量)

### 通知收件箱

| 方法 | 路径 | 行为 |
| --- | --- | --- |
| GET | `/v1/shared/review/recipients` | 具有当前文档账户访问权的审阅者读取可提及或分派任务的协作者 |
| POST | `/v1/shared/review` | 可在 `RemoteReviewPost.mentionedSubjects` 中选择最多八个协作者 |
| GET | `/v1/inbox` | 使用账户凭据读取当前已到达的通知、未读数及偏好 |
| PUT | `/v1/inbox/preferences` | 按 `baseVersion` 保存文件分享、批注提及、审阅任务、版本审批、同步冲突和免打扰设置 |
| POST | `/v1/inbox/read` | 用 `ids` 标记选中通知，或用 `all: true` 标记当前已到达通知 |

通知随直接分享、批注修订、任务分派或审批状态变更一起原子提交。重试批注沿用同一幂等键，重复相同的文件授权沿用现有通知。提及接收者必须仍具有该文档的账户访问权。查看收件箱及打开所关联的历史修订均会重新核对文件权限。备份包含通知事件、阅读状态和接收偏好。 [SDK 访问示例](SDK.md#通知收件箱)

离线冲突通知随提交者的独立副本一起写入，指向副本创建时的修订。共享三方合并遇到正文、单元格或幻灯片冲突时，服务核对参与比较的服务器修订，再为具备账户访问权的提交者保留通知。通知携带基线和冲突修订号，打开时重新检查当前权限。使用原幂等键重试不会重复投递。 [冲突通知字段](SDK.md#通知收件箱)

### Word 共享正文合并

`PUT /v1/shared/editing/merge` 接收基于旧修订编辑的 JWORK，使用与普通编辑提交相同的基线和幂等键请求头。服务对照存档中的共同基线、提交副本和当前修订，按段落 ID 和 UTF-16 文字位置提取修改。服务在读取上传前及提交新修订前均检查编辑权限。相同请求按原幂等键取得既有结果。

同一段落内不重叠的文字改动按当前版本的位置应用。同点输入、与删除范围相交的输入、无法明确定位的重复文字改动，以及本机格式或段落结构变化会报告冲突。段落被删除后无法继续自动合并该段。完全一致的替换或删除只应用一次。既有批注、书签与脚注锚点沿文字改动重新定位。开启修订跟踪或保护的文档需核对后合并。提交保留有序修订，保存从同一基线合并的正文结果。

`GET /v1/shared/editing/merge/{key}` 返回该提交的 JWORK，`?before=true` 返回合并前一修订的编辑副本。读取按原来的链接、文档、账户和操作键约束，并复核当前编辑权限。 [SDK 和草稿行为](SDK.md#word-共享正文合并)

### Excel 共享单元格合并

`PUT /v1/shared/editing/merge-workbook` 使用 `X-Works-Base-Revision` 和 `Idempotency-Key` 接收以旧版工作簿为基线编辑的 JWORK。`GET /v1/shared/editing/merge-workbook/{key}` 返回该次提交保存的编辑副本，`?before=true` 返回合并前的服务编辑副本。回执按原链接、文档、访问者和操作键约束，重试须重新通过当前权限检查。

支持合并的 Excel 编辑授权包含 `supportsWorkbookReconciliation`。客户端可在下载当前 JWORK 编辑副本时发送 `X-Works-Workbook-Coordinates: 1`，取得随修订保存的行列和排序记录。服务以工作表标识定位原单元格，按实际接受的插入、删除、移动和排序映射目标。插删或移动行列沿用工作簿的引用重写规则，排序按公式搬移规则调整随记录移动的相对引用。受影响的活动单元格沿同一映射移动，需要重新定位的多格选区可收敛到活动单元格。

不同单元格的修改以及同格独立的内容和格式修改可以合并。双方对同一字段作出不同修改、目标已删除、本机草稿含工作簿结构编辑，或者历史不足以安全定位时，提交会返回修订冲突，草稿留在本机。工作簿保留最近 128 次坐标变更及有界的排序映射。被替换或无法追溯的区域需要人工核对。 [SDK 与草稿恢复](SDK.md#excel-共享单元格合并)

### PowerPoint 共享对象合并

`PUT /v1/shared/editing/merge-presentation` 使用 `X-Works-Base-Revision` 和 `Idempotency-Key` 提交以旧版演示为基线编辑的 JWORK。`GET /v1/shared/editing/merge-presentation/{key}` 读取该次已提交修订，`?before=true` 读取合并前的服务副本。合并与回执读取都复核原文件、链接及账户的编辑权限。

服务按幻灯片、对象和组成员的标识定位修改。同一对象的位置、文字、颜色和其他独立属性可以合并。重叠的属性修改、删除与编辑冲突，以及同一层中不一致的成员结构和顺序会保留本机草稿。组合内的对象保留各自的坐标空间，移动组可以与编辑组成员文字合并。页面尺寸或母版变化时，依赖旧版式的对象修改需要核对。

编辑者可用 `PUT /v1/shared/editing/presentation-lease` 或 `PUT /v1/documents/{id}/presentation-lease` 为一项复杂操作取得当前修订的写入租期。请求提供 `baseRevision` 和 `idempotencyKey`，成功返回到期时间。文稿在最多 15 秒内只接受该授权和操作键的提交，读取仍可继续。用相同参数续期，或对同一路径加 `/{key}` 发送 DELETE 提前释放。成功提交、到期、撤销访问或服务重启会结束租期。争用时返回可重试的 `PRESENTATION_LOCKED`。 [SDK 与草稿恢复](SDK.md#powerpoint-共享对象合并)

### 协作会话

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| GET | `/v1/documents/{id}/presence` 或 `/v1/shared/presence` | 读取当前修订和在线列表 |
| POST | 同上 | 发送 `RemotePresencePulse`，加入会话、续期或更新逻辑位置，并返回当前列表 |
| DELETE | 上述路径加 `/{connection}` | 退出调用者持有的连接 |

每次请求都会复核文档访问、链接权限和共享目录范围。列表使用临时匿名别名。读取权限仅允许观看。评论和编辑权限可以发布光标与选区，只有与当前已提交修订匹配的位置才会返回。响应使用 `Cache-Control: no-store`。

会话保存在当前服务进程的内存中。心跳租期为 15 秒，每份文档最多 64 个在线连接，一个进程最多容纳 256 个活跃文档。服务依据递增序号接受新状态。断线超时或重启后，客户端可使用新连接 ID 重新加入。 [SDK 用法](SDK.md#协作会话)

桌面编辑会话可以按协作心跳返回的当前修订自动同步。读取编辑副本、提交草稿和合并回执继续复核原链接及编辑权限。读取期间如果发生新提交，SDK 在下一轮获取较新版本。在线选区按共同修订发布，编辑副本合并后重新对齐当前会话。

### PDF 共享审阅

`GET /v1/shared/review?position=2` 返回 PDF 当前修订中第二页的审阅目标。目标提供 `pdfPageNumber`，分页消息可包含原生标记类型和标准化范围。浏览器可以提交页级便笺和回复，桌面和 SDK 还可提交指定区域的标记。客户端在 `RemoteReviewPost.PdfPlacement` 中提供页码、可选标记类型、区域和手绘轨迹。回复使用当前线程标识，服务从授权账户或访客会话生成署名。

服务只追加原生批注和回复。每次提交均验证链接权限与基线修订，并保留原件和旧修订。回执重放沿用原请求及幂等键。分发预览时重建页面，支持评论的会话可看到从可见批注的几何重新绘制的标记。审阅接口独立返回经授权的讨论内容。受保护、已签名或无法安全编辑的 PDF 继续受相应限制。 [PDF 审阅 SDK](SDK.md#共享-pdf-批注)

### 文件夹链接

文件夹链接覆盖指定目录及其子目录。接收者可以访问目录所有者拥有且当前位于其中的文件。团队成员保有各自文件的分享权限。接收者沿用链接中配置的角色、到期时间和下载权。PDF 沿用查看角色，评论或编辑目录链接最高授予 PDF 批注权。

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| POST | `/v1/files/folders/{id}/links` | 目录所有者或受托账户创建链接，响应中返回一次链接密钥 |
| GET | `/v1/files/folders/{id}/links` | 按调用者可管理的范围返回目录链接 |
| DELETE | `/v1/files/folders/{id}/links/{link}` | 撤销调用者可管理的目录链接 |
| POST | `/v1/shared-folder/open` | 使用链接密钥、可选密码及适用的账户令牌，取得目录会话 |
| GET | `/v1/shared-folder` | 使用目录会话读取授权子目录和文件 |
| POST | `/v1/shared-folder/files/{file}` | 使用目录会话打开目录内的授权文件，取得该文件的会话 |

复制的目录链接使用 `/share/#folder.<密钥>`。打开文件后，使用文件会话访问 `/v1/shared` 下的端点。每次请求及修订提交前都复核现行目录权限、文件所有权、当前位置及回收状态。文件移出目录、被回收、目录删除或链接撤销后，已发出的会话无法发起新的受保护操作。文件在目录内移动或目录更名时保持访问。独立文件链接沿用各自的授权。

### 分享委派

文件与目录所有者可为同租户的登记账户设置独立分享权。每个资源最多登记 200 个账户。委派包含受众上限、访问级别上限、到期时间和独立下载开关。受托账户通过原链接端点创建链接，可列出和撤销自己在当前委派下创建的链接。常规文件访问、团队成员资格及目录管理继续由各自的权限控制。文件夹链接沿用该目录的所有者及子树范围。

| 方式 | 文件路径 | 目录路径 | 请求与结果 |
| --- | --- | --- | --- |
| GET | `/v1/documents/{id}/link-delegations` | `/v1/files/folders/{id}/link-delegations` | 所有者列出委派 |
| POST | `/v1/documents/{id}/link-delegations` | `/v1/files/folders/{id}/link-delegations` | 所有者提交 `RemoteLinkDelegationRequest`，修改已有策略时提供 `ExpectedId` |
| DELETE | `/v1/documents/{id}/link-delegations/{grant}` | `/v1/files/folders/{id}/link-delegations/{grant}` | 所有者撤销该委派标识及其链接 |

相同策略重复提交返回同一标识。更新策略或撤销委派会在一次持久化写入中移除该委派创建的链接。服务在打开及使用每个链接时复核其委派。委派到期或受托账户停用后，先前发出的会话也不能继续请求预览、制品、审阅数据或新修订。审计记录保留授予和撤销事件。已有的文档和目录记录可直接读取，首次委派时写入策略。 [桌面与 SDK 使用方式](SDK.md#分享委派)

## 文件空间与数据导出

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| GET | `/v1/files` | 文件空间修订、当前租户与主体、可见的团队和文件夹、文档位置、收藏、最近打开时间、回收状态及收到的分享委派 |
| POST | `/v1/files/changes` | 使用 `baseRevision` 和类型化 `change` 管理团队成员、文件夹、文件移动、收藏、最近打开及回收状态 |
| POST | `/v1/documents/portability` | 指定 1–8 个文档 ID，下载含 `manifest.json` 的 ZIP，归档内容预算为 96 MiB |

`WorksFileSpaceClient.GetAsync` 返回文件空间快照。写入时将其 `Revision` 传入 `RemoteFileSpaceRequest`，冲突后重新读取再决定是否重试。移动沿用文档 ID。团队成员资格控制文件夹可见范围，文档读取和编辑仍按文档级授权判断。团队文件夹内的名称使用统一的冲突检查。收藏及近期记录按主体保存。所有者可恢复回收站文件，重名时服务分配可用名称。

文件和授权共享下载的制品响应携带 SHA-256 ETag 与修改时间。续传指定修订并发送 `Range` 与 `If-Range`，收到 `206` 后检查返回区间、总长度和摘要。共享制品的 `revision` 参数只接受当前修订，版本已变化时返回 `409 REVISION_CONFLICT`。每次续传都先核验文档或链接授权。

文件导入可同时提供 `X-Works-File-Modified` 和 `X-Works-File-ReadOnly`。前者为 UTC 的 ISO 8601 往返格式，后者为 `0` 或 `1`。属性随原始版本记录，使用带属性的幂等键重新提交时也核对属性。 [SDK 与离线缓存](SDK.md#断点下载与离线文件)

`WorksDocumentClient.ExportPortabilityAsync` 将文档所有者可获取的原件、当前版本及可生成的标准格式写入宿主流。`ReadPortabilityManifestAsync` 读取各版本的路径、格式、摘要、现行授权、回收状态和省略原因。资源随各版本文件嵌入，历史中间版本可通过版本接口获取。现有文档格式存在保真差异时，归档清单记录省略原因，宿主可通过 `AllowLoss` 明确允许相应转换。

### 断点上传

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| POST | `/v1/documents/uploads` | 提交 `RemoteBeginDocumentUpload`，返回已确认字节、分块上限及有效期。重复提交已归档的文件时返回文档 |
| PUT | `/v1/documents/uploads/{id}/chunks/{offset}` | 按字节偏移写入内容，提供 `Content-Length` 和 `X-Works-Chunk-Sha256`，响应为更新后的回执 |
| POST | `/v1/documents/uploads/{id}/complete` | 校验全部内容和文件格式，再发布原始修订。相同上传再次完成时返回同一文档 |
| DELETE | `/v1/documents/uploads/{id}` | 释放暂存文件和配额 |
| POST | `/v1/documents/uploads/cancel` | 提交 `RemoteCancelDocumentUpload`，按原始幂等键释放暂存 |

服务每次根据现行凭据验证租户与主体。暂存回执绑定发起账户、文件摘要、原始属性和幂等键。重试相同分块可再次取得回执，分块冲突或跳过未确认区间返回 `409`。服务先持久化分块字节，再记录确认位置。服务重启后恢复确认位置，重试时重新写入未确认的部分。

每个文件上限 96 MiB，每个分块上限 4 MiB。待上传记录在最后一次接收新字节 24 小时后过期。服务最多同时保留 128 条待上传记录，每个账户最多 8 条。暂存按文件的声明大小计费，默认全局 768 MiB、每个租户 256 MiB。可分别用 `JALIUM_WORKS_UPLOAD_STORE_MIB` 和 `JALIUM_WORKS_UPLOAD_TENANT_MIB` 配置。达到配额时返回 `507 UPLOAD_QUOTA`，完成、放弃或清理过期会释放暂存预算。 [SDK 调用方式](SDK.md#断点上传)

### 离线修订

上传计划可通过 `revisionTarget` 指定文档 ID、基线修订和基线 SHA-256。服务在开始上传、接收分块和发布版本时验证文件状态与编辑权限。客户端确认服务返回的目标和基线一致后才发送 JWORK 编辑快照。最后用原计划调用 `POST /v1/documents/uploads/{id}/complete-revision`，取得准确的版本回执。客户端取消时可同时提供目标文档 ID 和原幂等键。

服务在版本提交时比较当前修订。基线一致时追加修订。基线仍可验证且已有后续修订时，在当前账户的个人文件中创建冲突副本，并在起始版本中记录原文档 ID 和基线修订。重复提交返回同一修订或冲突副本。回收、撤权或基线缺失时拒绝提交，客户端保留本机快照。 [SDK 离线编辑流程](SDK.md#离线编辑与同步)

## 审计与诊断

审计覆盖经过身份验证的文档导入、读取、搜索、编辑、版本恢复、下载、授权和撤权，以及转换作业的提交、取消、重放、执行和下载。事件包含主体标识、操作、时间、阶段、结果及追踪标识。服务取得文档或作业标识后会关联资源，文档操作在取得对应修订时记录修订号。文档权限变更还可记录授权对象和角色。

文档审计只向当前所有者提供。读者和编辑者收到 `403`，撤权后的访问者和其他租户收到 `404`。每页按最近事件排序，默认 50 条，可请求 1–100 条。用响应中的 `nextCursor` 作为下一页的 `after`，失效或不属于当前文档的游标返回 `410 AUDIT_CURSOR_EXPIRED`。SDK 对应方法为 `WorksDocumentClient.ListAuditAsync`。

每个租户的审计保留最近 90 天内最多 2,048 个阶段事件。服务以同一条追踪标识关联请求入口、响应或断开连接。HTTP 响应的 `X-Works-Trace-Id` 可用于查找诊断事件。后台转换的开始及终态复用提交时的追踪标识，后台错误也会出现在对应作业的状态中。记录仅包含约定的标识、状态和错误代码。

服务使用独立保管的本地密钥和 HMAC-SHA256 验证租户日志链。已签名序列的篡改或截断将返回 `503 AUDIT_INTEGRITY_FAILED`。审计存储不可用时，需先记录的请求会返回 `503 AUDIT_UNAVAILABLE`。若操作已执行而完成事件无法落盘，入口记录仍可用于追查。完整性验证依赖服务账户控制的本地数据和密钥，整体存储回滚需要独立的可信检查点。

| 方式 | 路径 | 请求与结果 |
| --- | --- | --- |
| GET | `/v1/diagnostics` | 预览当前认证主体的诊断 JSON，包含服务和运行环境、分类计数以及最近 100 个阶段事件 |
| GET | `/v1/diagnostics?download=true` | 将同一结构下载为 `jalium-works-diagnostics.json` |

诊断导出的字段限于版本、运行时、操作系统、架构、时间、阶段、状态、时长、错误分类和追踪标识。令牌、正文、批注、查询词、文件名、私人路径、资源与主体标识均被排除。宿主可通过 `GetServiceDiagnosticsAsync` 先呈现可检查的预览，再通过 `DownloadServiceDiagnosticsAsync` 写入调用方提供的流。可选复现文件和桌面诊断面板尚待接入。

## 验证

```powershell
./eng/Verify-Service.ps1
```

此脚本在环回地址启动临时实例，验证转换、100 次重复提交、同基线并发写入、版本恢复、跨租户隔离、权限撤回、制品摘要和重启持久性。脚本在 `artifacts` 中保留本次验证的 PDF、JWORK、授权错误和日志，并扫描这些文件及归档条目，确认生成的测试令牌没有泄露。

`eng/Verify-ServiceAudit.ps1` 接收 `-ServerPath`、`-WorkerPath` 和 `-OutputDirectory`。它使用隔离的合成文件与临时身份，验证审计权限及撤权、HTTP 和后台阶段的追踪关联、重启保留、篡改拒绝和敏感数据排除。无界面的 SDK 示例可通过 `--remote <地址>` 检查类型化审计、诊断预览和下载。

`eng/Verify-ServiceFileSpace.ps1` 接收 `-ServerPath`、`-WorkerPath`、`-SdkSamplePath` 和 `-OutputDirectory`。它为环回服务和 SDK 样例提供临时测试身份，验证稳定文档 ID、授权隔离、修订冲突、回收和重名恢复，并在服务重启后复查记录。

`eng/Verify-ServiceAccessLinks.ps1` 使用 `eng/acceptance/SharedLinks` 构建的 SDK 探针，接收 `-ServerPath`、`-WorkerPath`、`-ProbePath` 和 `-OutputDirectory`。它验证文件与目录权限、密码、到期、预览、批注锚点与回复、修订冲突、幂等重试、撤销、重启，以及审计记录中的凭据排除。目录用例还覆盖团队文件的所有权隔离、目录内外移动、回收与删除。草稿用例覆盖断网、丢失回执、磁盘写入失败、授权匹配及撤权。上传用例模拟丢失回执和重启，验证只补传缺失字节、文件属性、完整校验和暂存配额。为 Native AOT 探针添加 `-RequireNative`。
