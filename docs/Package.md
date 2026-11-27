# Jalium Works SDK

Jalium Works SDK provides product-specific document editing, revision snapshots, workbook calculation, fixed-page layout, searchable PDF and cropped PNG output.

| Package | Session entry point | Windows control |
| --- | --- | --- |
| Jalium.Works.Word | `WordSdk` | `WordEditor` |
| Jalium.Works.Excel | `ExcelSdk` | `ExcelEditor` |
| Jalium.Works.PowerPoint | `PowerPointSdk` | `PowerPointEditor` |
| Jalium.Works.Pdf | `PdfSdk` | `PdfReader` |
| Jalium.Works.Notes | `NotesSdk` | `NotesWorkspace` |
| Jalium.Works.Mail | `MailSdk`, `CalendarSdk`, `ContactsSdk` | `MailWorkspace`, `CalendarWorkspace`, `ContactsWorkspace` |

Word, Excel, PowerPoint, and PDF expose `OpenAsync` and a typed `GetDocument` method. Use the session's `GetSnapshot` and `ApplyCommands` to work with revisions. Use `SaveCopyAsync` to write to a host-owned stream. `NotesSdk.OpenOrCreateAsync` opens a local `.jnotes` store. `MailSdk.OpenWorkspaceAsync` opens a local mailbox directory for EML and drafts.

Each Windows product package includes its own replaceable JALXAML templates. A Word host can merge `/Jalium.Works.Word;component/Themes/Word.jalxaml` in JALXAML or add `WordSdk.CreateTheme()` to the application's merged dictionaries in C#. Set `WordEditor.SdkSession` from the host and detach it before disposing the session. The editor accepts a host-owned `DataContext`. Its template accesses presentation state through `TemplateState`. The shared `Jalium.Works.Sdk`, `Jalium.Works.Engine` and `Jalium.Works.Output` packages provide the session, document models and output services.

Use `PdfSdk.ComposePagesAsync` to organize an independent PDF copy. `WorksJobClient` submits conversion jobs and downloads completed artifacts. `WorksDocumentClient` imports documents, commits edit batches against a revision, downloads history, and manages access on a configured Jalium Works service.

Version 0.37.0 adds editable Word charts, Excel chart formatting, local contacts, and remote service audit and diagnostics. PDF conformance features use a host-provided local veraPDF CLI and Java runtime. Windows x64 Native AOT is available to headless and Jalium hosts. Linux x64 headless hosts use native SkiaSharp, HarfBuzz, system ICU and fontconfig for output. Set `PublishAot` in the host project. The Windows controls target Jalium.UI 26.11.1 and the embedded sample also sets `UseJaliumNativeAot`.
