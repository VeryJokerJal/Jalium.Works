using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

public sealed partial class WorksSession : IAsyncDisposable
{
    private const int HistoryWindow = 64;
    private const int IdempotencyWindow = 4096;
    private readonly object _gate = new();
    private readonly object _calculationGate = new();
    private DocumentSession? _session;
    private readonly bool _ownsSession;
    private readonly ImmutableArray<CompatibilityNotice> _compatibility;
    private readonly DocumentOutput.PresentationPageCache? _presentationPages;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _closed = NewSignal();
    private readonly SortedDictionary<long, DocumentSnapshot> _snapshots = [];
    private readonly SortedDictionary<long, WorksChange> _changes = [];
    private readonly Dictionary<Guid, (string Digest, EditResult Result)> _commands = [];
    private readonly Queue<Guid> _commandOrder = [];
    private TaskCompletionSource _changed = NewSignal();
    private bool _closing;
    private bool _cancelIssued;
    private AggregateException? _closeFailure;
    private int _operations;
    private WorkbookCalculation? _calculation;
    private long _calculationRevision = -1;

    internal WorksSession(DocumentSession session, bool ownsSession = true)
    {
        _session = session;
        _ownsSession = ownsSession;
        var initial = session.Snapshot;
        DocumentId = initial.Document.Id;
        Kind = initial.Document.Kind;
        if (Kind == DocumentKind.Presentation) _presentationPages = new();
        _compatibility = session.Notices;
        _snapshots[initial.Revision] = initial;
        _session.Changed += Committed;
    }

    public Guid DocumentId { get; }
    /// <summary>External source permissions and read history shared with editors attached to this session.</summary>
    public WorksSourceAccess SourceAccess => WorksSourceAccess.For(GetEditorSession());
    public DocumentKind Kind { get; }
    internal DocumentOutput.PresentationPageCache GetPresentationCache()
    {
        lock (_gate)
        {
            EnsureOpen();
            return _presentationPages ?? throw WorksSdk.Error("DOCUMENT_KIND_MISMATCH", "render-statistics",
                "当前会话不是演示文稿。", "使用演示文稿会话。");
        }
    }
    public DocumentFormat? SourceFormat
    {
        get { lock (_gate) { EnsureOpen(); return Engine.SourceFormat; } }
    }
    public DocumentSourceInfo SourceInfo
    {
        get { lock (_gate) { EnsureOpen(); return Engine.SourceInfo; } }
    }

    public ImmutableArray<CompatibilityNotice> Compatibility => _compatibility;

    /// <summary>Resolves original file findings to objects in the requested revision.</summary>
    public WorksCompatibilityReport GetCompatibilityReport(long? revision = null) =>
        WorksCompatibility.Review(GetSnapshot(revision), Compatibility);
    private DocumentSession Engine => _session ?? throw WorksSdk.Error("SESSION_CLOSED", "session", "文档会话已关闭。", "打开新的会话。");
    public bool IsDirty
    {
        get { lock (_gate) { EnsureOpen(); return Engine.IsDirty; } }
    }
    public bool IsPasswordProtected
    {
        get { lock (_gate) { EnsureOpen(); return Engine.IsPasswordProtected; } }
    }
    public WorksSessionState State
    {
        get
        {
            lock (_gate)
                return _closed.Task.IsCompleted ? WorksSessionState.Closed : _closing ? WorksSessionState.Closing :
                    Engine.IsReadOnly ? WorksSessionState.ReadOnly : WorksSessionState.Ready;
        }
    }

    internal DocumentSession GetEditorSession()
    {
        lock (_gate)
        {
            EnsureOpen();
            return Engine;
        }
    }

    internal bool TryGetEditorBinding([NotNullWhen(true)] out DocumentSession? engine, out CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (!_closing && _session is { } active)
            {
                engine = active;
                lifetime = _lifetime.Token;
                return true;
            }
            engine = null;
            lifetime = default;
            return false;
        }
    }

    internal Task<EditResult> RemoveSpreadsheetProtectionAsync(Guid? worksheetId, string password, CancellationToken cancellationToken)
        => Start(token => Task.Run(() => Engine.RemoveSpreadsheetProtection(worksheetId, password.AsSpan(), token), token),
            cancellationToken, "spreadsheet-protection");

    internal Task<T> RunTextEditingProtectionAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        => Start(operation, cancellationToken, "word-editing-protection");

    internal Task<EditResult> RemoveTextEditingProtectionAsync(string password, long? expectedRevision, CancellationToken cancellationToken)
        => RunTextEditingProtectionAsync(token => Task.Run(() => Engine.RemoveTextEditingProtection(password, token, expectedRevision), token),
            cancellationToken);

    public ImmutableArray<WorksCapability> GetCapabilities()
    {
        lock (_gate)
        {
            EnsureOpen();
            return
            [
                new(WorksOperation.Read, WorksSupport.Limited, "文档、工作簿、演示或 PDF 的受支持格式子集"),
                new(WorksOperation.Render, WorksSupport.Limited, "固定页面 PDF 布局与逻辑视口"),
                new(WorksOperation.Edit, Engine.IsReadOnly ? WorksSupport.ViewOnly : WorksSupport.Limited, "类型化文档编辑事务"),
                new(WorksOperation.Calculate, Kind == DocumentKind.Workbook ? WorksSupport.Limited : WorksSupport.Unsupported, "工作簿公式子集"),
                new(WorksOperation.Execute, Kind == DocumentKind.Pdf ? WorksSupport.Unsupported : WorksSupport.Limited,
                    Kind == DocumentKind.Pdf ? "不执行活动内容" : "仅支持宿主静态注册的可信扩展，不执行宏、外部查询和脚本"),
                new(WorksOperation.Export, WorksSupport.Limited, "兼容报告与固定修订 PDF 导出"),
                new(WorksOperation.RoundTrip, Compatibility.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss)
                    ? WorksSupport.Preserved : WorksSupport.Limited, "源包未变时可逐字节复制")
            ];
        }
    }

    public DocumentSnapshot GetSnapshot(long? revision = null)
    {
        lock (_gate)
        {
            EnsureOpen();
            if (revision is null)
                return Engine.Snapshot;
            if (_snapshots.TryGetValue(revision.Value, out var snapshot))
                return snapshot;
            var latest = Engine.Snapshot;
            if (latest.Revision == revision)
                return latest;
            throw WorksSdk.Error("REVISION_NOT_AVAILABLE", "snapshot", "请求的修订不在可用快照窗口内。", "读取最新快照。");
        }
    }

    public EditResult ApplyCommands(ApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            EnsureOpen();
            if (Engine.IsReadOnly)
                throw WorksSdk.Error("PERMISSION_DENIED", "commands", "会话为只读。", "使用允许编辑的文档。");
            if (request.DocumentId != DocumentId || request.IdempotencyKey == Guid.Empty || request.Edits.IsDefaultOrEmpty
                || request.Edits.Length > 1024 || string.IsNullOrWhiteSpace(request.ActorId) || request.ActorId.Length > 128
                || string.IsNullOrWhiteSpace(request.Origin) || request.Origin.Length > 64)
                throw WorksSdk.Error("INVALID_ARGUMENT", "commands", "命令缺少有效标识、操作者或编辑数据。", "核对命令契约。");
            string digest;
            try { digest = Digest(request); }
            catch (Exception error) when (error is not (WorksSdkException or OutOfMemoryException)) { throw WorksSdk.Fault(error, "commands"); }
            if (_commands.TryGetValue(request.IdempotencyKey, out var applied))
            {
                if (applied.Digest != digest)
                    throw WorksSdk.Error("IDEMPOTENCY_CONFLICT", "commands", "幂等键已用于另一组命令。", "为新的操作生成独立键。");
                return applied.Result;
            }

            try
            {
                var batch = new EditBatch(request.Edits);
                var result = Engine.Execute(new EditCommand(request.IdempotencyKey, DocumentId, request.BaseRevision,
                    request.ActorId, batch, request.Origin));
                _commands[request.IdempotencyKey] = (digest, result);
                _commandOrder.Enqueue(request.IdempotencyKey);
                if (_commandOrder.Count > IdempotencyWindow)
                    _commands.Remove(_commandOrder.Dequeue());
                return result;
            }
            catch (Exception error) when (error is not (WorksSdkException or OutOfMemoryException))
            {
                throw WorksSdk.Fault(error, "commands");
            }
        }
    }

    public bool Undo() => TraverseHistory(forward: false);
    public bool Redo() => TraverseHistory(forward: true);

    internal bool TraverseWorkbookCells(string actor, long revision, bool forward, CancellationToken cancellationToken)
    {
        using var lease = Enter(cancellationToken, out var engine);
        if (engine.IsReadOnly)
            throw WorksSdk.Error("PERMISSION_DENIED", "commands", "会话为只读。", "使用允许编辑的文档。");
        try { return engine.TraverseWorkbookCells(actor, revision, forward, lease.Token); }
        catch (Exception error) when (error is not (WorksSdkException or OperationCanceledException or OutOfMemoryException))
        { throw WorksSdk.Fault(error, "commands"); }
    }

    private bool TraverseHistory(bool forward)
    {
        using var lease = Enter(default, out var engine);
        if (engine.IsReadOnly)
            throw WorksSdk.Error("PERMISSION_DENIED", "commands", "会话为只读。", "使用允许编辑的文档。");
        try { return forward ? engine.Redo() : engine.Undo(); }
        catch (DocumentSessionClosedException error) { throw WorksSdk.Fault(error, "commands"); }
    }

    internal static T WithEditSessions<T>(WorksSession source, WorksSession destination,
        Func<DocumentSession, DocumentSession, T> edit)
    {
        using var sourceLease = source.Enter(default, out var from);
        using var destinationLease = destination.Enter(default, out var to);
        try
        {
            from.EnsureActive();
            to.EnsureActive();
            return edit(from, to);
        }
        catch (DocumentSessionClosedException error) { throw WorksSdk.Fault(error, "commands"); }
    }

    public Task<CalculationResult> CalculateAsync(Guid sheetId, CellRange range, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = GetSnapshot(revision);
        return Start(token => Task.Run(() =>
        {
            if (snapshot.Document is not WorkbookDocument workbook)
                throw WorksSdk.Error("FEATURE_UNSUPPORTED", "calculate", "当前文档不包含工作表。", "打开工作簿后计算。");
            if (!range.Start.IsValid || !range.End.IsValid)
                throw WorksSdk.Error("INVALID_ARGUMENT", "calculate", "范围包含无效地址。", "选择工作表边界内的单元格。");
            if (range.Count > 20_000)
                throw WorksSdk.Error("RESOURCE_LIMIT", "calculate", "一次查询支持至多 20,000 个结果。", "拆分查询范围。");
            var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == sheetId)
                ?? throw WorksSdk.Error("OBJECT_NOT_FOUND", "calculate", "指定的工作表不存在。", "从文档快照读取工作表标识。");
            var calculation = FunctionResults(snapshot) ?? CalculationFor(workbook, snapshot.Revision);
            var cells = ImmutableArray.CreateBuilder<CalculatedCell>((int)range.Count);
            var errors = ImmutableArray.CreateBuilder<WorksDiagnostic>();
            for (int row = range.Top; row <= range.Bottom; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int column = range.Left; column <= range.Right; column++)
                {
                    var address = new CellAddress(row, column);
                    var cell = sheet.Cells.GetValueOrDefault(address);
                    var reading = calculation.Inspect(sheet.Id, address);
                    var value = reading.Value;
                    var appearance = calculation.GetCellAppearance(sheet.Id, address);
                    var style = appearance.Style;
                    cells.Add(new CalculatedCell(address, cell?.Input, value, value.Display(style, CultureInfo.InvariantCulture, workbook.DateSystem))
                    {
                        ImportedStaleValue = reading.ImportedStaleValue, NeedsRecalculation = reading.NeedsRecalculation,
                        ResultOrigin = reading.ResultOrigin, DisplayStyle = style, DataBar = appearance.DataBar, Icon = appearance.Icon
                    });
                    if (reading.ImportedStaleValue.HasValue && errors.Count < 100)
                        errors.Add(WorksSdk.Diagnostic("FORMULA_STALE_CACHE", $"{sheet.Name}!{address}", "公式缺少当前引擎的可验证结果。",
                            "ImportedStaleValue 保存源文件的旧值。请用支持此公式的计算引擎重算。", severity: WorksSeverity.Warning));
                    else if (reading.NeedsRecalculation && reading.ResultOrigin == WorkbookFormulaResultOrigin.None &&
                        value.Kind == FormulaValueKind.Error && errors.Count < 100)
                        errors.Add(WorksSdk.Diagnostic("FUNCTION_UNAVAILABLE", $"{sheet.Name}!{address}", value.Text ?? "函数未完成计算。",
                            "检查宿主的函数权限与计算报告后重试。"));
                    else if (reading.NeedsRecalculation && errors.Count < 100)
                        errors.Add(WorksSdk.Diagnostic("FORMULA_PENDING_CALCULATION", $"{sheet.Name}!{address}", "手动计算模式下的公式结果待重算。",
                            "调用 ExcelSdk.RecalculateAsync 刷新结果。", severity: WorksSeverity.Warning));
                    else if (value.Kind == FormulaValueKind.Error && errors.Count < 100)
                        errors.Add(WorksSdk.Diagnostic("CALCULATION_FAILED", $"{sheet.Name}!{address}", value.Text ?? "公式计算失败。",
                            "检查公式、引用及当前函数覆盖范围。"));
                }
            }
            return new CalculationResult(snapshot.Revision, sheet.Id, range, cells.MoveToImmutable(), errors.ToImmutable());
        }, token), cancellationToken, "calculate");
    }

    private WorkbookCalculation CalculationFor(WorkbookDocument workbook, long revision)
    {
        lock (_calculationGate)
        {
            if (revision < _calculationRevision) return new WorkbookCalculation(workbook);
            _calculation = _calculation?.WithDocument(workbook) ?? new WorkbookCalculation(workbook);
            _calculationRevision = revision;
            return _calculation;
        }
    }

    internal Task<WorksheetSearchResult> FindWorksheetCellsAsync(Guid sheetId, string query, CellAddress after, long? revision,
        IProgress<WorksheetSearchProgress>? progress, CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument)
            throw WorksSdk.Error("DOCUMENT_KIND_MISMATCH", "find-cells", "当前文档不包含工作表。", "打开工作簿后查找。");
        return Start(token => Task.Run(() => WorksheetSearch.FindNext(snapshot, sheetId, query, after, progress, token), token),
            cancellationToken, "find-cells");
    }

    public Task<LayoutSnapshot> LayoutAsync(long? revision = null, LayoutOptions? options = null,
        CancellationToken cancellationToken = default)
        => Start(token =>
        {
            var snapshot = GetSnapshot(revision);
            return WorksLayout.BuildAsync(snapshot, options ?? new LayoutOptions(), _presentationPages, token, WorksheetSource(snapshot));
        }, cancellationToken, "layout");

    /// <summary>Renders a fixed-layout page from the specified session revision to a caller-owned PNG stream.</summary>
    public Task<PngPageReceipt> RenderPagePngAsync(Stream output, PngPageOptions options, long? revision = null,
        CancellationToken cancellationToken = default)
        => Start(token =>
        {
            var snapshot = GetSnapshot(revision);
            return DocumentOutput.RenderPagePngAsync(snapshot, output, ResolvePngOptions(snapshot, options), _presentationPages, token);
        }, cancellationToken, "render-png");

    /// <summary>Prepares the selected revision's page layout and checks its PNG geometry and output budget.</summary>
    public Task<PngPagePreflight> PreflightPagePngAsync(PngPageOptions options, long? revision = null,
        CancellationToken cancellationToken = default)
        => Start(token =>
        {
            var snapshot = GetSnapshot(revision);
            return DocumentOutput.PreflightPagePngAsync(snapshot, ResolvePngOptions(snapshot, options), _presentationPages, token);
        }, cancellationToken, "render-png");

    /// <summary>Renders the approved revision and checks its PNG preparation before writing to the stream.</summary>
    public Task<PngPageReceipt> RenderPagePngWithPreflightAsync(Stream output, PngPagePreflight preflight,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentOutput.RenderPagePngWithPreflightAsync(GetPngPreflightSnapshot(preflight), output,
            preflight, _presentationPages, token), cancellationToken, "render-png");

    /// <summary>Checks the approved page and exports it to a file using atomic replacement.</summary>
    public Task<PngPageReceipt> ExportPagePngWithPreflightAsync(string path, PngPagePreflight preflight, bool overwrite = false,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentOutput.ExportPagePngWithPreflightAsync(GetPngPreflightSnapshot(preflight), path,
            preflight, overwrite, _presentationPages, token), cancellationToken, "render-png");

    private DocumentSnapshot GetPngPreflightSnapshot(PngPagePreflight preflight)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        if (preflight.DocumentId != DocumentId || preflight.Image is not { } image)
            throw new EditConflictException("PNG 预检与当前文档不匹配，请重新检查导出页面。");
        return GetSnapshot(image.Revision);
    }

    private PngPageOptions ResolvePngOptions(DocumentSnapshot snapshot, PngPageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.WorksheetSource is null && WorksheetSource(snapshot) is { } source
            ? options with { WorksheetSource = source } : options;
    }

    public SavePreview PreviewSave(DocumentFormat format)
    {
        lock (_gate)
        {
            EnsureOpen();
            try { return DocumentStore.PreviewSave(Engine, format); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw WorksSdk.Fault(error, "save"); }
        }
    }

    /// <summary>Checks the exact destination, including whether a legacy JWORK source needs a new path.</summary>
    public SavePreview PreviewSave(string path)
    {
        lock (_gate)
        {
            EnsureOpen();
            try { return DocumentStore.PreviewSave(Engine, path); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw WorksSdk.Fault(error, "save"); }
        }
    }

    /// <summary>Assesses a file save for the current revision and destination before writing.</summary>
    public SavePreflight PreflightSave(string path, bool protectWithPassword = false)
    {
        lock (_gate)
        {
            EnsureOpen();
            try { return DocumentStore.PreflightSave(Engine, path, protectWithPassword); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw WorksSdk.Fault(error, "save"); }
        }
    }

    /// <summary>Assesses a copy to a stream for the current revision and output format.</summary>
    public SavePreflight PreflightSave(DocumentFormat format, bool protectWithPassword = false)
    {
        lock (_gate)
        {
            EnsureOpen();
            try { return DocumentStore.PreflightSave(Engine, format, protectWithPassword); }
            catch (Exception error) when (error is not OutOfMemoryException) { throw WorksSdk.Fault(error, "save"); }
        }
    }

    public Task<WriteReceipt> SaveAsync(string path, SaveOptions? options = null, CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.SaveFileAsync(Engine, path, options, token), cancellationToken, "save");

    public Task<WriteReceipt> SaveCopyAsync(Stream output, DocumentFormat format, bool allowLoss = false,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.WriteCopyAsync(Engine, output, format, allowLoss, token), cancellationToken, "save");

    /// <summary>Writes a copy to a stream after rechecking the preflight revision and format decisions.</summary>
    public Task<WriteReceipt> SaveCopyWithPreflightAsync(Stream output, SavePreflight preflight, bool allowLoss = false,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.WriteCopyWithPreflightAsync(Engine, output, preflight, allowLoss, token), cancellationToken, "save");

    /// <summary>Saves the Office file with an opening password and commits the protection to this session.</summary>
    public Task<WriteReceipt> SaveProtectedAsync(string path, string password, SaveOptions? options = null,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.SaveProtectedFileAsync(Engine, path, password, options, token), cancellationToken, "save");

    /// <summary>Writes a password-protected Office copy to a stream.</summary>
    public Task<WriteReceipt> SaveProtectedCopyAsync(Stream output, DocumentFormat format, string password, bool allowLoss = false,
        CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.WriteProtectedCopyAsync(Engine, output, format, password, allowLoss, token), cancellationToken, "save");

    /// <summary>Writes a password-protected copy after rechecking the preflight.</summary>
    public Task<WriteReceipt> SaveProtectedCopyWithPreflightAsync(Stream output, SavePreflight preflight, string password,
        bool allowLoss = false, CancellationToken cancellationToken = default)
        => Start(token => DocumentStore.WriteProtectedCopyWithPreflightAsync(Engine, output, preflight, password, allowLoss, token),
            cancellationToken, "save");

    internal Task<WriteReceipt> SaveCompactPresentationCopyAsync(Stream output, DocumentFormat format, long? revision,
        bool allowLoss, CancellationToken cancellationToken) =>
        Start(token => DocumentStore.WriteCompactPresentationCopyAsync(Engine, output, format, revision, allowLoss, token),
            cancellationToken, "save");

    internal Task<WriteReceipt> SaveFinalPresentationAsync(Stream output, DocumentFormat format, long revision,
        bool allowLoss, string? password, CancellationToken cancellationToken) =>
        Start(token => DocumentStore.WriteFinalPresentationAsync(Engine, output, format, revision, allowLoss, password, token),
            cancellationToken, "save");

    public Task<PdfArtifact> ExportAsync(Stream output, string title, long? revision = null, bool allowLoss = false,
        CancellationToken cancellationToken = default)
        => ExportCoreAsync(output, title, revision, allowLoss, null, cancellationToken);

    /// <summary>Exports a fixed-page PDF and records its font decisions and text geometry.</summary>
    public Task<PdfArtifact> ExportWithEnvironmentAsync(Stream output, string title, FixedPageSettings? settings = null,
        long? revision = null, bool allowLoss = false, CancellationToken cancellationToken = default)
        => ExportCoreAsync(output, title, revision, allowLoss, settings ?? FixedPageSettings.Capture(), cancellationToken);

    /// <summary>Prepares a press PDF and its preflight report at the requested revision, without writing a file.</summary>
    public Task<PdfPressResult> PreparePressPdfAsync(string title, PdfPressOptions options, FixedPageSettings? settings = null,
        long? revision = null, bool allowLoss = false, CancellationToken cancellationToken = default)
        => Start(async token =>
        {
            var notices = Engine.IsPasswordProtected ? Compatibility.Add(DocumentStore.PasswordProtectionLoss) : Compatibility;
            if (!allowLoss && notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, notices));
            var snapshot = GetSnapshot(revision);
            settings ??= FixedPageSettings.Capture();
            if (settings.WorksheetSource is null && WorksheetSource(snapshot) is { } source)
                settings = settings with { WorksheetSource = source };
            return await DocumentOutput.RenderPressPdfAsync(snapshot, title, options, settings, token).ConfigureAwait(false);
        }, cancellationToken, "export");

    private Task<PdfArtifact> ExportCoreAsync(Stream output, string title, long? revision, bool allowLoss,
        FixedPageSettings? settings, CancellationToken cancellationToken)
        => Start(async token =>
        {
            ArgumentNullException.ThrowIfNull(output);
            if (!output.CanWrite)
                throw new ArgumentException("输出流需要可写。", nameof(output));
            var notices = Engine.IsPasswordProtected ? Compatibility.Add(DocumentStore.PasswordProtectionLoss) : Compatibility;
            if (!allowLoss && notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, notices));
            var snapshot = GetSnapshot(revision);
            var source = WorksheetSource(snapshot);
            if (settings is { WorksheetSource: null } && source is not null) settings = settings with { WorksheetSource = source };
            var artifact = settings is null
                ? await DocumentOutput.RenderPdfAsync(snapshot, title, null, _presentationPages, token, source).ConfigureAwait(false)
                : await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, title, settings, _presentationPages, token).ConfigureAwait(false);
            await output.WriteAsync(artifact.Bytes, token).ConfigureAwait(false);
            return artifact;
        }, cancellationToken, "export");

    private WorksheetPrintSource? WorksheetSource(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not WorkbookDocument workbook || !workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands is not null))
            return null;
        string? name = Engine.Path ?? Engine.DisplayName;
        return string.IsNullOrEmpty(name) ? null : new WorksheetPrintSource(WorksheetPrintSource.FromPath(name).FileName);
    }

    public ImmutableArray<WorksDiagnostic> Validate(long? revision = null)
    {
        var snapshot = GetSnapshot(revision);
        var result = ImmutableArray.CreateBuilder<WorksDiagnostic>();
        foreach (var notice in Compatibility)
            result.Add(WorksSdk.Diagnostic(notice.Code, notice.Location, notice.Message, "处理前检查兼容性报告。",
                severity: notice.Impact == CompatibilityImpact.Information ? WorksSeverity.Information : WorksSeverity.Warning));
        if (snapshot.Document is PresentationDocument presentation)
            foreach (var shape in presentation.Slides.SelectMany(slide => slide.Objects))
                if (shape.Kind == SlideObjectKind.Image && string.IsNullOrWhiteSpace(shape.AlternateText))
                    result.Add(WorksSdk.Diagnostic("ALT_TEXT_MISSING", shape.Id.ToString(), "图片缺少替代文字。",
                        "添加描述图片用途的替代文字。", severity: WorksSeverity.Warning));
        return result.ToImmutable();
    }

    public async IAsyncEnumerable<WorksChange> SubscribeChanges(long afterRevision,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var lease = Enter(cancellationToken, out _, track: false);
        var token = lease.Token;
        while (true)
        {
            WorksChange[] changes;
            Task pending;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_closing) throw new OperationCanceledException(token);
                var latest = Engine.Snapshot.Revision;
                var earliest = _snapshots.Keys.First();
                if (afterRevision < earliest || afterRevision > latest)
                    throw WorksSdk.Error("CHANGE_WINDOW_MISSED", "changes", "游标不在可续订窗口中。", "从最新快照重新开始订阅。");
                // Commits release the engine lock before notifying observers. Another editor can
                // therefore publish N+1 before N. Never advance the cursor past a missing event.
                var contiguous = new List<WorksChange>();
                for (long next = afterRevision + 1; _changes.TryGetValue(next, out var change); next++)
                    contiguous.Add(change);
                changes = contiguous.ToArray();
                pending = _changed.Task;
            }
            if (changes.Length == 0)
                await pending.WaitAsync(token).ConfigureAwait(false);
            else
                foreach (var change in changes)
                {
                    token.ThrowIfCancellationRequested();
                    afterRevision = change.Revision;
                    yield return change;
                }
        }
    }

    internal Task<T> Start<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token, string location) =>
        WorksSdk.Guard(() => RunEditorOperationAsync((_, linkedToken) => operation(linkedToken), token), location);

    internal async Task<T> RunEditorOperationAsync<T>(Func<DocumentSession, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        using var lease = Enter(token, out var engine);
        try
        {
            lease.Token.ThrowIfCancellationRequested();
            return await operation(engine, lease.Token).ConfigureAwait(false);
        }
        catch (DocumentSessionClosedException error)
        {
            throw new OperationCanceledException(error.Message, error, lease.Token);
        }
    }

    private Operation Enter(CancellationToken token, out DocumentSession engine, bool track = true)
    {
        lock (_gate)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            engine = Engine;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            if (track) _operations++;
            return new Operation(this, linked, track);
        }
    }

    private void Committed(object? sender, DocumentSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_closing)
                return;
            if (_functionSnapshot is { } previous && snapshot.Revision > previous.Revision) ResetFunctions();
            _snapshots[snapshot.Revision] = snapshot;
            if (snapshot.Document is PresentationDocument deck) _presentationPages?.InvalidateChanged(deck);
            var (origin, targets) = DocumentSession.GetNotification(snapshot) ?? ("Host", ImmutableArray<Guid>.Empty);
            _changes[snapshot.Revision] = new WorksChange(snapshot.Revision, targets, origin, DateTimeOffset.UtcNow);
            while (_snapshots.Count > HistoryWindow + 1)
            {
                _snapshots.Remove(_snapshots.Keys.First());
            }
            // A late event may arrive after the corresponding revision aged out of the window.
            long earliest = _snapshots.Keys.First();
            while (_changes.Count != 0 && _changes.Keys.First() <= earliest)
                _changes.Remove(_changes.Keys.First());
            var ready = _changed;
            _changed = NewSignal();
            ready.TrySetResult();
        }
    }

    private void EnsureOpen()
    {
        if (_closing)
            throw WorksSdk.Error("SESSION_CLOSED", "session", "文档会话已关闭。", "打开新的会话。");
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closing)
                return new ValueTask(_closed.Task);
            if (_ownsSession) Engine.EndSdkEditing();
            _closing = true;
            ResetFunctions();
            Engine.Changed -= Committed;
            _snapshots.Clear();
            _changes.Clear();
            _commands.Clear();
            _commandOrder.Clear();
        }
        AggregateException? cancellationFailure = null;
        try { _lifetime.Cancel(); }
        catch (AggregateException error) { cancellationFailure = error; }
        lock (_gate)
        {
            _closeFailure = cancellationFailure;
            _cancelIssued = true;
            if (_operations == 0) FinishClose();
        }
        return new ValueTask(_closed.Task);
    }

    private void FinishClose()
    {
        _session = null;
        _calculation = null;
        _lifetime.Dispose();
        if (_presentationPages is { } pages) _ = ReleasePagesAsync(pages, _closeFailure);
        else CompleteClose(_closeFailure);
    }

    private async Task ReleasePagesAsync(DocumentOutput.PresentationPageCache pages, AggregateException? cancellationFailure)
    {
        try
        {
            await pages.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            CompleteClose(cancellationFailure is null ? error : new AggregateException(cancellationFailure, error));
            return;
        }
        CompleteClose(cancellationFailure);
    }

    private void CompleteClose(Exception? failure)
    {
        if (failure is null) _closed.TrySetResult();
        else _closed.TrySetException(failure);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Operation(WorksSession owner, CancellationTokenSource cancellation, bool track) : IDisposable
    {
        public CancellationToken Token => cancellation.Token;
        public void Dispose()
        {
            cancellation.Dispose();
            if (!track) return;
            lock (owner._gate)
                if (--owner._operations == 0 && owner._cancelIssued)
                    owner.FinishClose();
        }
    }

    internal static string Digest(ApplyRequest request)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartArray();
        writer.WriteStringValue(request.DocumentId);
        writer.WriteNumberValue(request.BaseRevision);
        writer.WriteStringValue(request.ActorId);
        writer.WriteStringValue(request.Origin);
        int remaining = 4096;
        foreach (var edit in request.Edits)
        {
            if (edit is null)
                throw WorksSdk.Error("INVALID_ARGUMENT", "commands", "编辑批次包含空操作。", "提供非空编辑命令。");
            WriteEdit(writer, edit, 0, ref remaining);
        }
        writer.WriteEndArray();
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    private static void WriteEdit(Utf8JsonWriter writer, DocumentEdit edit, int depth, ref int remaining)
    {
        if (edit is null || depth > 16 || --remaining < 0)
            throw WorksSdk.Error("RESOURCE_LIMIT", "commands", "命令批次的嵌套或操作数量超出预算。", "拆分编辑批次。");
        writer.WriteStartArray();
        writer.WriteStringValue(edit.GetType().Name);
        if (edit is EditBatch batch)
            foreach (var child in batch.Edits) WriteEdit(writer, child, depth + 1, ref remaining);
        else
            Canonical(writer, JsonSerializer.SerializeToElement(edit, CommandDigestJson.Default.GetTypeInfo(edit.GetType())
                ?? throw WorksSdk.Error("INVALID_ARGUMENT", "commands", "无法识别编辑命令。", "使用此版本 SDK 提供的编辑命令。")));
        writer.WriteEndArray();
    }

    private static void Canonical(Utf8JsonWriter writer, JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in json.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(member.Name);
                    Canonical(writer, member.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in json.EnumerateArray()) Canonical(writer, item);
                writer.WriteEndArray();
                break;
            default: json.WriteTo(writer); break;
        }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DocumentEdit))]
internal sealed partial class CommandDigestJson : JsonSerializerContext;
