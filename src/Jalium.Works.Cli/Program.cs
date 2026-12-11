using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Jalium.Works.Cli;
using Jalium.Works.Engine;
using Jalium.Works.Output;

Console.OutputEncoding = new UTF8Encoding(false);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var token = cancellation.Token;
var json = CliJson.Default;

try
{
    if (args is ["convert" or "render-png" or "validate-document", ..])
        WorkerArtifactOutputLimit.ConfigureFromEnvironment();
    if (args.Length == 0 || args is ["--help"] or ["-h"])
    {
        Console.WriteLine(
            """
            Jalium Works 文档工具

            inspect  <file>
            convert  <input> <output> [--allow-loss] [--overwrite]
                     PDF 复现选项为 --at ISO-8601 --culture name --zone id
                     PDF 转 DOCX 时可用 --pages 1-5
            cell     <workbook> <sheet> <address>
            find-pdf <file.pdf> <query>
            archive-pdf  <input> <output.pdf> [--allow-loss] [--overwrite]
            export-tagged-pdf <input.docx> <output.pdf> --language <tag> [--allow-loss] [--overwrite]
            validate-pdf <file.pdf> <2b|ua1> [--report output.json]
                         本地验证须设置 JALIUM_WORKS_VERAPDF_JAR，可选 JALIUM_WORKS_JAVA。
            validate-document <input> <output.json>
            render-png <input> <output.png> [--page n] [--dpi n] [--crop x,y,width,height]
                       [--background document|white|transparent] [--at ISO-8601] [--culture name] [--overwrite] [--report-environment]
            """);
        return 0;
    }
    switch (args)
    {
        case ["inspect", var file]:
        {
            var session = await DocumentStore.OpenAsync(file, token);
            var snapshot = session.Snapshot;
            var document = snapshot.Document;
            InspectContent content = document switch
            {
                TextDocument text => new TextContent(text.Paragraphs.Length, text.Page),
                WorkbookDocument workbook => new WorkbookContent(workbook.Sheets.Select(sheet => new WorksheetSummary(sheet.Name, sheet.Cells.Count)).ToArray()),
                PresentationDocument deck => new PresentationContent(deck.Slides.Length, deck.Width, deck.Height),
                PdfDocument pdf => new PdfContent(pdf.Bytes.Length),
                _ => throw new NotSupportedException("无法检查此文档类型。")
            };
            Json(new InspectReport(DocumentStore.SchemaVersion, document.Id, document.Kind, snapshot.Revision,
                session.IsReadOnly, content, session.Notices), json.InspectReport);
            return 0;
        }
        case ["convert", var input, var output, .. var flags]:
        {
            var (allowLoss, overwrite, settings, recovery) = ParseConversionOptions(flags);
            var session = await DocumentStore.OpenAsync(input, token);
            var destination = Path.GetFullPath(output);
            if (string.Equals(Path.GetFullPath(input), destination,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("请输入独立的转换目标路径。");
            var target = DocumentStore.FormatForPath(destination);
            bool recoverPdf = target == DocumentFormat.Docx && session.Snapshot.Document.Kind == DocumentKind.Pdf;
            if (recovery is not null && !recoverPdf)
                throw new ArgumentException("--pages 适用于 PDF 转 DOCX。");
            if (recoverPdf)
            {
                if (settings is not null)
                    throw new ArgumentException("排版环境选项适用于生成的 PDF。");
                var recovered = await DocumentOutput.RecoverPdfTextAsync(session.Snapshot, recovery, cancellationToken: token);
                if (!allowLoss)
                    throw new CompatibilityException(new SavePreview(target, recovered.Notices));
                if (recovered.Document is not { } editable)
                    throw new InvalidDataException("没有可恢复的文字。请先检查源 PDF 的文字层。");
                await DocumentStore.SaveAsync(DocumentSession.FromDocument(editable), destination,
                    new SaveOptions(AllowLoss: false, Overwrite: overwrite), token);
                Json(new PdfRecoveryReport(destination, recovered.SourceRevision, "text-structure", recovered.SourcePageCount,
                    recovered.Pages, recovered.Notices), json.PdfRecoveryReport);
            }
            else if (target == DocumentFormat.Pdf && session.Snapshot.Document.Kind != DocumentKind.Pdf)
            {
                if (!allowLoss && session.Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                    throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, session.Notices));
                var artifact = await DocumentOutput.ExportPdfWithEnvironmentAsync(session.Snapshot,
                    Path.GetFileNameWithoutExtension(input), destination, overwrite, settings, token);
                Json(new PdfExportReport(destination, artifact.Revision, artifact.PageCount, session.Notices, artifact.Environment!), json.PdfExportReport);
            }
            else
            {
                if (settings is not null)
                    throw new ArgumentException("排版环境选项适用于生成的 PDF。");
                var sourceFormat = session.SourceFormat ?? throw new InvalidDataException("无法识别输入文档的格式。");
                Guid sourceId = session.Snapshot.Document.Id;
                var receipt = await DocumentStore.SaveFileAsync(session, destination, new SaveOptions(allowLoss, overwrite), token);
                Json(new ConversionReport(destination, receipt.Revision, receipt.Format, receipt.Preview.Notices, sourceFormat, sourceId, allowLoss),
                    json.ConversionReport);
            }
            return 0;
        }
        case ["cell", var input, var sheetName, var address]:
        {
            var session = await DocumentStore.OpenAsync(input, token);
            if (session.Snapshot.Document is not WorkbookDocument book)
                throw new ArgumentException("请选择工作簿。");
            var sheet = book.Sheets.FirstOrDefault(item => string.Equals(item.Name, sheetName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("工作表不存在。");
            if (!CellAddress.TryParse(address, out var key))
                throw new ArgumentException("单元格地址无效。");
            var cell = sheet.Cells.GetValueOrDefault(key);
            var calculation = new WorkbookCalculation(book);
            var value = calculation.Value(sheet.Id, key);
            var style = calculation.DisplayStyle(sheet.Id, key);
            Json(new CellReport(sheet.Name, key.ToString(), cell?.Input, value,
                value.Display(style, CultureInfo.InvariantCulture, book.DateSystem), style), json.CellReport);
            return value.Kind == FormulaValueKind.Error ? 3 : 0;
        }
        case ["find-pdf", var input, var query]:
        {
            var session = await DocumentStore.OpenAsync(input, token);
            if (session.Snapshot.Document is not PdfDocument pdf)
                throw new ArgumentException("请选择 PDF 文档。");
            Json(await DocumentOutput.FindPdfAsync(pdf.Bytes, query, token), json.PdfSearchHits);
            return 0;
        }
        case ["archive-pdf", var input, var output, .. var flags]:
        {
            var (allowLoss, overwrite, settings, recovery) = ParseConversionOptions(flags);
            if (recovery is not null)
                throw new ArgumentException("归档导出须包含整个文档。");
            var session = await DocumentStore.OpenAsync(input, token);
            if (!allowLoss && session.Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, session.Notices));
            var result = await DocumentOutput.ExportPdfArchiveAsync(session.Snapshot, Path.GetFileNameWithoutExtension(input),
                output, RequirePdfValidator(), overwrite, settings, token);
            Json(result, json.PdfArchiveExportResult);
            return result.Validation.IsCompliant ? 0 : 5;
        }
        case ["export-tagged-pdf", var input, var output, "--language", var language, .. var flags]:
        {
            var (allowLoss, overwrite, settings, recovery) = ParseConversionOptions(flags);
            if (recovery is not null)
                throw new ArgumentException("带标签导出须包含整个文档。");
            var session = await DocumentStore.OpenAsync(input, token);
            if (!allowLoss && session.Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
                throw new CompatibilityException(new SavePreview(DocumentFormat.Pdf, session.Notices));
            var result = await DocumentOutput.ExportTaggedPdfAsync(session.Snapshot, Path.GetFileNameWithoutExtension(input),
                output, language, RequirePdfValidator(), overwrite, settings, token);
            Json(result, json.PdfTaggedExportResult);
            return result.Validation.IsCompliant ? 0 : 5;
        }
        case ["validate-pdf", var input, var level, .. var flags]:
        {
            string? report = flags switch
            {
                [] => null,
                ["--report", var path] => path,
                _ => throw new ArgumentException("验证报告选项为 --report <output.json>。")
            };
            var profile = level switch
            {
                "2b" => PdfValidationProfile.PdfA2b,
                "ua1" => PdfValidationProfile.PdfUa1,
                _ => throw new ArgumentException("PDF 验证配置为 2b 或 ua1。")
            };
            var session = await DocumentStore.OpenAsync(input, token);
            if (session.Snapshot.Document is not PdfDocument pdf)
                throw new ArgumentException("请选择 PDF 文档。");
            var result = await DocumentOutput.ValidatePdfAsync(pdf.Bytes, profile, RequirePdfValidator(), token);
            if (report is not null)
                await result.SaveAsync(report, cancellationToken: token);
            Json(result, json.PdfValidationReport);
            return result.IsCompliant ? 0 : 5;
        }
        case ["validate-document", var input, var output]:
        {
            if (!string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请使用 .json 作为验证报告扩展名。");
            var report = await DocumentOutput.ValidateDocumentAsync(input, token);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(report, CliValidationJson.Default.WorksDocumentValidationReport);
            await AtomicFile.WriteAsync(output, bytes, overwrite: false, token);
            return 0;
        }
        case ["render-png", var input, var output, .. var flags]:
        {
            var (options, overwrite, reportEnvironment) = ParsePngOptions(flags);
            var destination = Path.GetFullPath(output);
            if (!string.Equals(Path.GetExtension(destination), ".png", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请使用 .png 作为图像输出扩展名。");
            var session = await DocumentStore.OpenAsync(input, token);
            PngExportReport report;
            if (reportEnvironment)
            {
                var rendered = await AtomicFile.WriteAsync(destination, overwrite,
                    (stream, cancellation) => DocumentOutput.RenderPagePngWithEnvironmentAsync(session.Snapshot, stream, options, cancellation), token);
                report = new(destination, rendered.Image, session.Notices, rendered.Environment);
            }
            else
            {
                var image = await DocumentOutput.ExportPagePngAsync(session.Snapshot, destination, options, overwrite, token);
                report = new(destination, image, session.Notices);
            }
            Json(report, json.PngExportReport);
            return 0;
        }
        default:
            Console.Error.WriteLine("参数无效。运行 --help 查看可用命令。");
            return 2;
    }
}
catch (CompatibilityException error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new CompatibilityFailure("compatibility-confirmation", error.Preview), json.CompatibilityFailure));
    return 4;
}
catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
catch (FixedPageFontsUnavailableException error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new CliFailure("FIXED_PAGE_FONTS_UNAVAILABLE", error.Message), json.CliFailure));
    return 7;
}
catch (WorkerOutputLimitException error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new CliFailure(WorkerArtifactOutputLimit.ErrorCode, error.Message), json.CliFailure));
    return WorkerArtifactOutputLimit.ExitCode;
}
catch (Exception error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new CliFailure(error.GetType().Name, error.Message), json.CliFailure));
    return 1;
}

static void Json<T>(T value, JsonTypeInfo<T> type) => Console.WriteLine(JsonSerializer.Serialize(value, type));

static PdfValidationOptions RequirePdfValidator() => PdfValidationOptions.FromEnvironment()
    ?? throw new ArgumentException("请将 JALIUM_WORKS_VERAPDF_JAR 设置为已安装的 veraPDF 命令行 JAR 绝对路径。");

static (bool AllowLoss, bool Overwrite, FixedPageSettings? Environment, PdfTextRecoveryOptions? Recovery) ParseConversionOptions(string[] flags)
{
    var seen = new HashSet<string>(StringComparer.Ordinal);
    string? culture = null, zone = null;
    DateTimeOffset? time = null;
    PdfTextRecoveryOptions? recovery = null;
    for (int index = 0; index < flags.Length; index++)
    {
        string flag = flags[index];
        if (!seen.Add(flag))
            throw new ArgumentException($"转换选项 {flag} 重复出现。");
        if (flag is "--allow-loss" or "--overwrite")
            continue;
        if (++index == flags.Length)
            throw new ArgumentException($"转换选项 {flag} 缺少值。");
        switch (flag)
        {
            case "--culture": culture = flags[index]; break;
            case "--zone": zone = flags[index]; break;
            case "--at" when DateTimeOffset.TryParseExact(flags[index], "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var instant): time = instant; break;
            case "--pages": recovery = ParseRecoveryPages(flags[index]); break;
            default: throw new ArgumentException($"转换选项 {flag} 或它的值无效。");
        }
    }
    FixedPageSettings? settings = (time, culture, zone) switch
    {
        (null, null, null) => null,
        ({ } instant, { } locale, { } timeZone) => new(instant, locale, timeZone),
        _ => throw new ArgumentException("请一同提供 --at、--culture 和 --zone。")
    };
    return (seen.Contains("--allow-loss"), seen.Contains("--overwrite"), settings, recovery);
}

static PdfTextRecoveryOptions ParseRecoveryPages(string value)
{
    var parts = value.Split('-', StringSplitOptions.TrimEntries);
    if (parts.Length is not (1 or 2) ||
        !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first) || first < 1)
        throw new ArgumentException("使用 --pages 2 或 --pages 2-5 指定页码。");
    if (parts.Length == 1) return new(first, first);
    if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) || last < first)
        throw new ArgumentException("结束页应大于或等于起始页。");
    return new(first, last);
}

static (PngPageOptions Options, bool Overwrite, bool ReportEnvironment) ParsePngOptions(string[] flags)
{
    var options = new PngPageOptions();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (int position = 0; position < flags.Length; position++)
    {
        string name = flags[position];
        if (!seen.Add(name))
            throw new ArgumentException($"PNG 选项 {name} 重复出现。");
        if (name is "--overwrite" or "--report-environment")
            continue;
        if (++position == flags.Length)
            throw new ArgumentException($"PNG 选项 {name} 缺少值。");

        string value = flags[position];
        options = name switch
        {
            "--page" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int page)
                => options with { PageNumber = page },
            "--dpi" => options with { Dpi = Number(value) },
            "--crop" when value.Split(',') is [var x, var y, var width, var height]
                => options with { Clip = new LogicalBounds(Number(x), Number(y), Number(width), Number(height)) },
            "--background" => options with
            {
                Background = value switch
                {
                    "document" => PngBackground.Document, "white" => PngBackground.White, "transparent" => PngBackground.Transparent,
                    _ => throw new ArgumentException("请选择 document、white 或 transparent 背景。")
                }
            },
            "--at" when DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                => options with { CalculationTime = instant },
            "--culture" => options with { CultureName = CultureInfo.GetCultureInfo(value).Name },
            _ => throw new ArgumentException($"PNG 选项 {name} 或它的值无效。")
        };
    }
    return (options, seen.Contains("--overwrite"), seen.Contains("--report-environment"));

    static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number : throw new ArgumentException($"无效的坐标或分辨率 {value}。");
}
