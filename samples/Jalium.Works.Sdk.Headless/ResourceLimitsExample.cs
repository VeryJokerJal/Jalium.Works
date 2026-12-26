using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ResourceLimitsExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        await StreamLimitAsync(token);
        await ImageLimitAsync(token);
        await FontLimitAsync();
        await SourceApprovalAsync(token);
        await ExtensionLimitAsync(token);
        Console.WriteLine("WORKS_RESOURCE_LIMITS_SDK_OK");
    }

    private static async Task StreamLimitAsync(CancellationToken token)
    {
        using var stream = new MemoryStream("Annual plan"u8.ToArray());
        await Reject("RESOURCE_LIMIT", () => WorksSdk.OpenAsync(stream, new WorksOpenOptions("sample.txt", MaximumBytes: 4), token));
        if (stream.Position != 5) throw new InvalidDataException("The reader exceeded the single-byte lookahead.");
        stream.Position = 0;
        await using var session = await WorksSdk.OpenAsync(stream,
            new WorksOpenOptions("sample.txt", MaximumBytes: (int)stream.Length), token);
        if (WordSdk.GetDocument(session).Paragraphs[0].Text != "Annual plan")
            throw new InvalidDataException("An exact-fit text stream must be readable after a declined request.");
    }

    private static async Task ImageLimitAsync(CancellationToken token)
    {
        var deck = new PresentationDocument(Guid.NewGuid(), [DocumentFactory.CreateSlide()], 14_000, 14_000);
        await using var session = PowerPointSdk.FromDocument(deck);
        using var output = new MemoryStream();
        await Reject("RESOURCE_LIMIT", () => session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 600), cancellationToken: token));
        if (output.Length != 0) throw new InvalidDataException("The oversized PNG produced partial output.");
        var page = await session.RenderPagePngAsync(output,
            new PngPageOptions(Dpi: 72, Clip: new(0, 0, 48, 24)), cancellationToken: token);
        if (page.PixelWidth != 48 || page.PixelHeight != 24 || output.Length == 0)
            throw new InvalidDataException("A bounded crop failed after the oversized page was declined.");
    }

    private static async Task FontLimitAsync()
    {
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("字体清单")], new())
        {
            FontTable = new([.. Enumerable.Range(1, 256).Select(i => new TextDocumentFont($"Sample {i}", "Sample fallback"))])
        };
        await using var session = WordSdk.FromDocument(document);
        await Reject("RESOURCE_LIMIT", () => Task.FromResult(WordSdk.SetFontSubstitution(session, "Sample 257", "Fallback")));
        if (session.GetSnapshot().Revision != 0 || session.Undo() ||
            !WordSdk.SetFontSubstitution(session, "Sample 1", "Fallback").Changed || !session.Undo())
            throw new InvalidDataException("Font quota enforcement affected another substitution or its undo history.");
    }

    private static async Task SourceApprovalAsync(CancellationToken token)
    {
        var link = new WorkbookExternalLink(Guid.NewGuid(), "inventory.xlsx",
            [new("Data", ImmutableDictionary<CellAddress, FormulaValue>.Empty)]);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [Worksheet.Create("Report")]) { ExternalLinks = [link] });
        session.SourceAccess.AuthorizeAsync = (_, _) => ValueTask.FromResult(false);
        int reads = 0;
        await Reject("SOURCE_ACCESS_DENIED", () => ExcelSdk.RefreshExternalLinkAsync(session, link.Id, (_, _) =>
        {
            reads++;
            return Task.FromResult<WorkbookExternalLinkSnapshot?>(null);
        }, cancellationToken: token));
        if (reads != 0 || session.GetSnapshot().Revision != 0 ||
            session.SourceAccess.GetHistory() is not [{ Status: WorksSourceStatus.Denied }])
            throw new InvalidDataException("A denied link reached the resolver or was missing from the source history.");
    }

    private static async Task ExtensionLimitAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("Input") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(default, new("start")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var access = WorksObjectPermissions.Read | WorksObjectPermissions.WriteValues;
        var manifest = new WorksExtensionManifest("sample.quota", "预算核对", new(1, 0), WorksObjectSnapshot.ApiVersion,
            DocumentKind.Workbook, [Format.Works, Format.Xlsx], true, [WorksObjectKind.Cell], access);
        using var limited = session.RegisterExtension(manifest, Update, access, new(TimeSpan.FromSeconds(5), MaxCharacters: 1));
        await Reject("EXTENSION_INVALID_RESULT", () => limited.PreviewAsync(Guid.NewGuid(), "example", token));
        using var current = session.RegisterExtension(manifest, Update, access);
        var preview = await current.PreviewAsync(Guid.NewGuid(), "example", token);
        if (preview.Batch is not { } batch) throw new InvalidDataException("The normal extension returned no preview.");
        current.Dispose();
        await Reject("PERMISSION_DENIED", () => Task.FromResult(session.ApplyObjects(batch)));
        if (session.GetSnapshot().Revision != 0 || session.Undo())
            throw new InvalidDataException("An over-budget or revoked extension modified the document.");

        static Task<WorksExtensionProposal> Update(WorksObjectSnapshot view, CancellationToken _) =>
            Task.FromResult(new WorksExtensionProposal("Update the input", [WorksObjectEdit.SetText(view.Read().Items.Single(), "approved")]));
    }

    private static async Task Reject(string code, Func<Task> operation)
    {
        try { await operation(); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == code && !string.IsNullOrEmpty(error.Diagnostic.TraceId))
        {
            return;
        }
        throw new InvalidDataException($"Expected a diagnostic with code {code} and a trace ID.");
    }
}
