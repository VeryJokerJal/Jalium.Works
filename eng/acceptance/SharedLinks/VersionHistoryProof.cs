using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class VersionHistoryProof
{
    private const string Manifest = "history-fixture.txt";
    private const string BaselineName = "Approved baseline";
    private const string PreviousHeadName = "Before restoration";
    private const string BranchValue = "Private conflict content";

    internal static async Task VerifyAsync(HttpClient ownerHttp, HttpClient memberHttp, HttpClient foreignHttp, string folder)
    {
        CompareModels();
        var owner = new WorksDocumentClient(ownerHttp);
        var reader = new WorksDocumentClient(memberHttp);
        var foreign = new WorksDocumentClient(foreignHttp);
        var account = await new WorksFileSpaceClient(ownerHttp).GetAsync();
        Guid member = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_MEMBER_ID")!);
        var address = new CellAddress(1, 1);
        var sheet = Worksheet.Create("Forecast");
        sheet = sheet with { Cells = sheet.Cells.Add(address, new Cell("11")) };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        string path = Path.Combine(folder, "Versioned forecast.jwork");
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(workbook), path);
        var document = await owner.ImportFileAsync(path, Guid.NewGuid());
        var initial = document.CurrentVersion;
        Guid id = document.Id;
        await owner.ShareAsync(id, new(member, RemoteDocumentRole.Reader));
        var first = await reader.ListRecentVersionsAsync(id, limit: 1);
        Require(first.Role == RemoteDocumentRole.Reader && first.HeadRevision == 0 && first.NextBeforeRevision is null &&
            first.Versions is [{ Revision: 0, Label: null }], "A pre-naming version produced an invalid history page.");
        await Denied("PERMISSION_DENIED", () => reader.SetVersionLabelAsync(id, 0, new("Unauthorized", null)));
        await Denied("PERMISSION_DENIED", () => reader.RestoreAsync(id, new(0, 0, Guid.NewGuid())));
        await Denied("DOCUMENT_NOT_FOUND", () => foreign.ListRecentVersionsAsync(id));
        await Denied("INVALID_ARGUMENT", () => owner.SetVersionLabelAsync(id, 0, new("Line one\nLine two", null)));
        await Denied("INVALID_ARGUMENT", () => owner.SetVersionLabelAsync(id, 0, new(new('x', 81), null)));

        var named = await owner.SetVersionLabelAsync(id, 0, new("  " + BaselineName + "  ", null));
        Require(named.Label == BaselineName && named.Revision == initial.Revision && named.Sha256 == initial.Sha256,
            "Naming created a content revision or changed the archived file.");
        Require((await owner.SetVersionLabelAsync(id, 0, new(BaselineName, null))).Label == BaselineName,
            "Repeating a successful name request should be idempotent.");
        await Denied("VERSION_LABEL_CONFLICT", () => owner.SetVersionLabelAsync(id, 0, new("Concurrent rename", null)));

        const string formula = "=20+22";
        var one = await Apply(0, formula);
        var latestPage = await reader.ListRecentVersionsAsync(id, limit: 1);
        var two = await Apply(1, "77");
        var olderPage = await reader.ListRecentVersionsAsync(id, latestPage.NextBeforeRevision, 1);
        Require(latestPage.Versions is [{ Revision: 1 }] && latestPage.NextBeforeRevision == 1 &&
            olderPage.Versions is [{ Revision: 0, Label: BaselineName }] && olderPage.HeadRevision == 2 && olderPage.NextBeforeRevision is null,
            "A concurrent append made the history cursor skip or repeat a revision.");
        await Denied("INVALID_ARGUMENT", () => owner.ListRecentVersionsAsync(id, before: 4));
        await owner.SetVersionLabelAsync(id, 1, new("Review", null));
        var cleared = await owner.SetVersionLabelAsync(id, 1, new("  ", "Review"));
        Require(cleared.Label is null && cleared.Sha256 == one.Sha256, "Clearing a name changed the content version.");
        await owner.SetVersionLabelAsync(id, 2, new(PreviousHeadName, null));

        var comparison = await reader.CompareVersionsAsync(new(new(id, 0), new(id, 1)));
        Require(!comparison.SameArtifact && comparison.Comparison is { TotalChanges: 1, Changes: [
            { Kind: DocumentChangeKind.Modified, Target: DocumentChangeTarget.Cell, Address: { Row: 1, Column: 1 }, Before: "11", After: formula }
        ] }, "The service did not report the changed workbook formula and address.");
        Require(comparison.Before.Version.Label == BaselineName && comparison.After.Version.Revision == 1,
            "The versions in the comparison receipt did not match the requested revisions.");

        string branchPath = Path.Combine(folder, "Conflict candidate.jwork");
        var branch = workbook with { Sheets = [sheet with { Cells = sheet.Cells.SetItem(address, new Cell(BranchValue)) }] };
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(branch), branchPath);
        var branchSource = await WorksDocumentClient.InspectUploadFileAsync(branchPath);
        var upload = new RemoteBeginDocumentUpload(Guid.NewGuid(), branchSource, new(account.TenantId, account.SubjectId))
        {
            RevisionTarget = new(id, 0, initial.Sha256)
        };
        var receipt = (await owner.UploadRevisionFileAsync(branchPath, upload)).Receipt;
        var branchHistory = await owner.ListRecentVersionsAsync(receipt.DocumentId);
        Require(receipt.IsConflictCopy && branchHistory.ConflictSource == new RemoteRevisionReference(id, 0),
            "The conflict history did not retain its original document and baseline.");
        var cross = new RemoteDocumentComparisonRequest(new(id, 2), new(receipt.DocumentId, 0));
        var branchComparison = await owner.CompareVersionsAsync(cross);
        Require(branchComparison.Comparison.Changes.Any(change => change.ContainerId == sheet.Id && change.Address == address &&
            change.Before == "77" && change.After == BranchValue), "The cross-document comparison did not locate the conflicting cell.");
        await Denied("DOCUMENT_NOT_FOUND", () => reader.CompareVersionsAsync(cross));
        await owner.ShareAsync(receipt.DocumentId, new(member, RemoteDocumentRole.Reader));
        await owner.RevokeAsync(id, member);
        await Denied("DOCUMENT_NOT_FOUND", () => reader.CompareVersionsAsync(cross with { Before = cross.After, After = cross.Before }));

        var restore = new RemoteRestoreRequest(2, 0, Guid.NewGuid());
        var restored = await owner.RestoreAsync(id, restore);
        Require(restored is { Revision: 3, Label: null, RestoredFrom: 0, RestoredOverRevision: 2 } && restored.Sha256 == initial.Sha256,
            "Restoring the baseline did not create a new revision with the pre-restore snapshot attached.");
        Require((await owner.RestoreAsync(id, restore)).Revision == 3, "A retried restore created another revision.");
        await Denied("REVISION_CONFLICT", () => owner.RestoreAsync(id, new(2, 1, Guid.NewGuid())));
        await RequireArtifact(owner, id, 2, two.Sha256);
        var identical = await owner.CompareVersionsAsync(new(new(id, 0), new(id, 3)));
        Require(identical.SameArtifact && identical.Comparison.TotalChanges == 0, "An identical restored artifact was reported as modified.");
        var forward = await owner.RestoreAsync(id, new(3, 2, Guid.NewGuid()));
        Require(forward is { Revision: 4, RestoredFrom: 2, RestoredOverRevision: 3, Label: null } && forward.Sha256 == two.Sha256,
            "The version preceding the restore could not be restored again.");
        await File.WriteAllLinesAsync(Path.Combine(folder, Manifest), [id.ToString("D"), initial.Sha256, two.Sha256]);
        await CheckAuditAsync(ownerHttp, owner, id);
        Console.WriteLine("Verified named and concurrent histories, revision comparison and conflict locations, roles, anchored pages and restore snapshots.");
        return;

        Task<RemoteDocumentVersion> Apply(long baseline, string input) =>
            owner.ApplyCommandsAsync(id, new(baseline, Guid.NewGuid(),
                [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, new Cell(input)))]));
    }

    internal static async Task VerifyRestartAsync(HttpClient ownerHttp, string folder)
    {
        string[] proof = await File.ReadAllLinesAsync(Path.Combine(folder, Manifest));
        var documents = new WorksDocumentClient(ownerHttp);
        Guid id = Guid.Parse(proof[0]);
        var page = await documents.ListRecentVersionsAsync(id);
        Require(page.HeadRevision == 4 && page.Versions is [
            { Revision: 4, RestoredFrom: 2, RestoredOverRevision: 3 }, { Revision: 3, RestoredFrom: 0, RestoredOverRevision: 2 },
            { Revision: 2, Label: PreviousHeadName }, { Revision: 1, Label: null }, { Revision: 0, Label: BaselineName }
        ], "Restart lost labels, history order or the pre-restore snapshot links.");
        await RequireArtifact(documents, id, 0, proof[1]);
        await RequireArtifact(documents, id, 2, proof[2]);
        var restored = await documents.RestoreAsync(id, new(4, 2, Guid.NewGuid()));
        Require(restored.Revision == 5 && restored.RestoredOverRevision == 4 && restored.Sha256 == proof[2],
            "The original head was no longer recoverable after restart.");
        Console.WriteLine("Verified durable labels, comparison history and recoverable pre-restore versions after restart.");
    }

    private static async Task CheckAuditAsync(HttpClient http, WorksDocumentClient documents, Guid id)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            var history = await documents.ListAuditAsync(id, limit: 100);
            if (history.Events.Any(entry => entry is { Operation: RemoteServiceOperation.NameDocumentVersion, HttpStatus: 200 }) &&
                history.Events.Any(entry => entry is { Operation: RemoteServiceOperation.CompareDocumentVersions, HttpStatus: 200 }))
            {
                string raw = await http.GetStringAsync($"v1/documents/{id:D}/audit?limit=100");
                Require(!raw.Contains(BaselineName, StringComparison.Ordinal) && !raw.Contains(BranchValue, StringComparison.Ordinal),
                    "Names or document content leaked into access audit.");
                return;
            }
            await Task.Delay(40);
        }
        throw new InvalidOperationException("Version operations were missing from the document access audit.");
    }

    private static async Task RequireArtifact(WorksDocumentClient documents, Guid id, long revision, string sha256)
    {
        using var data = new MemoryStream();
        await documents.DownloadAsync(id, data, revision);
        string actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        Require(actual.Equals(sha256, StringComparison.OrdinalIgnoreCase), "A retained version no longer serves its exact original bytes.");
    }

    private static void CompareModels()
    {
        string prefix = new('a', 190);
        var first = TextParagraph.Create(prefix + "旧计划");
        var second = TextParagraph.Create("签批");
        var before = new TextDocument(Guid.NewGuid(), [first, second], new());
        var revised = before with
        {
            Paragraphs = [
                TextParagraph.Create("插入段落"),
                first with { Runs = [new TextRun(prefix + "新计划")] },
                second with { Runs = [new TextRun("签批", new TextFormat(Bold: true))] }
            ]
        };
        var word = WorksDocumentComparison.Compare(before, revised);
        Require(word.Added == 1 && word.Modified == 2 && word.Moved == 0 &&
            word.Changes.Any(change => change.ItemId == first.Id && change.After!.Contains("新计划", StringComparison.Ordinal)) &&
            word.Changes.Any(change => change.ItemId == second.Id && change.Detail == "段落格式或属性有变化"),
            "Text comparison did not show late text changes and formatting without counting false moves.");

        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(10, 20, 150, 40), "Sales");
        var slide = new Slide(Guid.NewGuid(), null, [shape]);
        var other = new Slide(Guid.NewGuid(), null, []);
        var presentation = new PresentationDocument(Guid.NewGuid(), [slide, other]);
        var changed = presentation with { Slides = [other, slide with { Objects = [shape with { Bounds = shape.Bounds with { X = 40 } }] }] };
        var slides = WorksDocumentComparison.Compare(presentation, changed);
        Require(slides.Moved == 2 && slides.Changes.Any(change => change.ItemId == shape.Id && change.ContainerId == slide.Id &&
            change.Kind == DocumentChangeKind.Modified && change.After!.Contains("位置 40", StringComparison.Ordinal)),
            "Presentation comparison did not locate a changed slide object or the changed slide order.");

        int count = WorksDocumentComparison.MaximumDetails + 8;
        var sheet = Worksheet.Create("Many changes");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var filled = workbook with { Sheets = [sheet with { Cells = Enumerable.Range(0, count)
            .ToImmutableDictionary(row => new CellAddress(row, 0), row => new Cell("Changed")) }] };
        var bounded = WorksDocumentComparison.Compare(workbook, filled);
        Require(bounded.Added == count && bounded.DetailsTruncated && bounded.Changes.Length == WorksDocumentComparison.MaximumDetails,
            "The comparator did not bound row detail independently of the complete change counts.");
    }
}
