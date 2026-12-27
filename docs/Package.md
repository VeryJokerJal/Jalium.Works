# Jalium Works SDK

Jalium Works SDK provides product-specific document editing, revision snapshots, workbook calculation, fixed-page layout, searchable PDF and cropped PNG output.

| Package | Session entry point | Windows control |
| --- | --- | --- |
| Jalium.Works.Word | `WordSdk` | `WordEditor` |
| Jalium.Works.Excel | `ExcelSdk` | `ExcelEditor` |
| Jalium.Works.PowerPoint | `PowerPointSdk` | `PowerPointEditor` |
| Jalium.Works.Pdf | `PdfSdk` | `PdfReader` |
| Jalium.Works.Notes | `NotesSdk` | `NotesWorkspace` |
| Jalium.Works.Project | `ProjectSdk` | `ProjectWorkspace` |
| Jalium.Works.Visio | `VisioSdk` | `VisioWorkspace` |
| Jalium.Works.Publisher | `PublisherSdk` | `PublisherWorkspace` |
| Jalium.Works.Mail | `MailSdk`, `CalendarSdk`, `ContactsSdk`, `TasksSdk` | `MailWorkspace`, `CalendarWorkspace`, `ContactsWorkspace`, `TasksWorkspace` |

Use `ProjectSdk.Schedule` to calculate a work breakdown structure, critical tasks, daily resource usage and costs. `ProjectSdk.OpenOrCreateAsync` opens a revisioned local `.jplan` file. In a Jalium host, merge `ProjectSdk.CreateTheme()` and bind `ProjectWorkspace.StoragePath`. The scheduler uses project-local dates and supports whole-task leveling.

Use `PublicationDraft.Create(PublicationKind.Label)` for a single label or a list of recipients. Set `Mode` and `List` to merge CSV or tab-separated data by header. `Compose` returns a proof with record and page numbers, linked text ranges and issues. Check `CanExport` before calling `RenderPressPdfAsync` or `CreateEditableCopy`. Local `.jpub` drafts include the entire plaintext list. To embed the studio, merge `PublisherSdk.CreateTheme()` and supply the file and copy callbacks on `PublisherWorkspace`.

Review legacy `.pub` files with `PublisherSdk.PreviewMigration` or `PreviewMigrationAsync`. Compare the optional original thumbnail with each reconstructed page. Check `Issues` and `CanExport` before passing the user's decision to `CreateEditableCopy` or `RenderPdfAsync`. Fallback text recovery can include previously hidden content. Check before sharing. There is no `.pub` writer.

Use `VisioSdk.Create("Purchasing", DiagramTemplate.Flowchart)` to start a drawing. `VisioSdk.FromDocument` creates an in-memory session and `VisioSdk.OpenOrCreateAsync` opens a revisioned `.jdiagram` store. Change shapes and connections with `WithShape`, `Move` and `WithConnector`, then commit the draft with `ApplyAsync`. `GetScene` derives routed paths. `RenderSvg` and `RenderPdfAsync` include visible, printable layers. Merge `VisioSdk.CreateTheme()` in a Jalium host and set `VisioWorkspace.StoragePath` to enable local autosave.

Use `DiagramTable` to bind a field to a row key and column. Refresh an explicit snapshot with `VisioSdk.RefreshData`. For offline review, keep a trusted copy from `CreateReviewCopy`, compare the returned file with `PlanReview` and check conflicts before applying the draft. `PreviewMigrationAsync` reads a subset of VSDX and VSDM. Review its compatibility report before saving a new `.jdiagram` file. The importer leaves the original unchanged and never runs macros.

Word, Excel, PowerPoint, and PDF expose `OpenAsync` and a typed `GetDocument` method. Use the session's `GetSnapshot` and `ApplyCommands` to work with revisions. Use `SaveCopyAsync` to write to a host-owned stream. `NotesSdk.OpenOrCreateAsync` opens a local `.jnotes` store. `MailSdk.OpenWorkspaceAsync` opens a local mailbox directory for EML and drafts.

Each Windows product package includes its own replaceable JALXAML templates. A Word host can merge `/Jalium.Works.Word;component/Themes/Word.jalxaml` in JALXAML or add `WordSdk.CreateTheme()` to the application's merged dictionaries in C#. Set `WordEditor.SdkSession` from the host and detach it before disposing the session. The editor accepts a host-owned `DataContext`. Its template accesses presentation state through `TemplateState`. The shared `Jalium.Works.Sdk`, `Jalium.Works.Engine` and `Jalium.Works.Output` packages provide the session, document models and output services.

Use `PdfSdk.ComposePagesAsync` to organize an independent PDF copy. `WorksJobClient` submits conversion jobs and downloads completed artifacts. `WorksDocumentClient` imports documents, commits edit batches against a revision, downloads history, and manages access on a configured Jalium Works service.

`Jalium.Works.Output` uses only .NET and `Jalium.Works.Engine` at runtime. Word, Excel, and PowerPoint fixed-page rendering uses Works layout, vector PDF, and tiled PNG output. Hosts need installed or registered fonts for the scripts they render. PDF conformance checks use a host-provided local veraPDF CLI and Java runtime. Native AOT supports Windows x64 and headless Linux x64. Set `PublishAot` in the host project. The Windows controls target Jalium.UI 26.11.1 and the embedded sample also sets `UseJaliumNativeAot`.
