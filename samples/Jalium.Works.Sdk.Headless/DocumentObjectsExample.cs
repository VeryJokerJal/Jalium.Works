using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class DocumentObjectsExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        await using var word = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [TextParagraph.Create("编号 Ａ１２，批次 ｂ０３")], new PageSetup()));
        using var extension = WorksTextWidthExtension.Register(word);
        var proposal = await extension.PreviewAsync(Guid.NewGuid(), "example", token);
        if (proposal.Batch is not { Changes.Length: 2 } batch || word.GetSnapshot().Revision != 0)
            throw new InvalidDataException("Expected two uncommitted replacements.");
        var first = word.ApplyObjects(batch);
        if (first.Revision != 1 || word.ApplyObjects(batch) != first ||
            word.GetObjects().Read().Items[0].Text != "编号 A12，批次 b03" || !word.Undo() || word.Undo())
            throw new InvalidDataException("The Word object batch was not atomic and replayable.");

        await using var excel = WorksSdk.Create(DocumentKind.Workbook);
        var view = excel.GetObjects();
        var sheet = view.Read(WorksObjectKind.Worksheet).Items.Single();
        var cells = view.ReadCells(sheet.Key.Id, new(new(0, 0), new(0, 2)));
        var plan = excel.PrepareObjects(view, [WorksObjectEdit.SetText(cells[0], "=literal"),
            WorksObjectEdit.SetNumber(cells[1], 21), WorksObjectEdit.SetFormula(cells[2], "=B1*2")],
            Guid.NewGuid(), "example", token);
        excel.ApplyObjects(plan);
        using var output = new MemoryStream();
        await excel.SaveCopyAsync(output, Format.Xlsx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WorksSdk.OpenAsync(output, new WorksOpenOptions("Objects.xlsx"), token);
        var book = (WorkbookDocument)copy.GetSnapshot().Document;
        var calc = new WorkbookCalculation(book);
        if (calc.Value(book.Sheets[0].Id, default) != FormulaValue.String("=literal") ||
            calc.Value(book.Sheets[0].Id, new(0, 2)) != FormulaValue.Numeric(42))
            throw new InvalidDataException("Typed cell edits did not survive XLSX.");

        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(10, 10, 250, 60), "Budget");
        var slide = DocumentFactory.CreateSlide() with { Objects = [shape] };
        await using var deck = WorksSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var slides = deck.GetObjects();
        var title = slides.Read(WorksObjectKind.SlideElement, slide.Id).Items.Single();
        var notes = slides.Read(WorksObjectKind.SlideNotes, slide.Id).Items.Single();
        deck.ApplyObjects(deck.PrepareObjects(slides, [WorksObjectEdit.SetText(title, "Budget 2026"),
            WorksObjectEdit.SetText(notes, "Review required")], Guid.NewGuid(), "example", token));
        if (deck.GetObjects().Read(WorksObjectKind.SlideNotes).Items[0].Text != "Review required" ||
            !deck.Undo() || deck.GetObjects().Read(WorksObjectKind.SlideElement).Items[0].Text != "Budget")
            throw new InvalidDataException("The PowerPoint object edits were not grouped.");
        Console.WriteLine("WORKS_DOCUMENT_OBJECTS_OK");
    }

    internal static async Task RunRemoteAsync(WorksDocumentClient owner, WorksSharedDocumentClient shared, Uri endpoint,
        CancellationToken token)
    {
        await using var source = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [TextParagraph.Create("Budget 2025"), TextParagraph.Create("Draft")], new PageSetup()));
        using var file = new MemoryStream();
        await source.SaveCopyAsync(file, Format.Works, cancellationToken: token);
        file.Position = 0;
        var document = await owner.ImportAsync(file, "Object API.jwork", Guid.NewGuid(), token);
        var link = await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddMinutes(15)), token);
        string folder = Directory.CreateTempSubdirectory("works-object-sync-").FullName;
        string authorPath = Path.Combine(folder, "author.draft"), peerPath = Path.Combine(folder, "peer.draft");
        try
        {
            var address = WorksSharedDocumentClient.GetLinkAddress(endpoint, link);
            var connection = await shared.OpenAsync(address, token: token);
            var peer = await shared.OpenAsync(address, token: token);
            await using var author = await connection.OpenEditingSessionAsync(token);
            await using var reader = await peer.OpenEditingSessionAsync(token);
            using var authorDraft = WorksSharedDraft.Create(authorPath, connection);
            using var peerDraft = WorksSharedDraft.Create(peerPath, peer);
            var objects = author.GetObjects();
            var paragraphs = objects.Read(WorksObjectKind.Paragraph).Items;
            var batch = author.PrepareObjects(objects, [WorksObjectEdit.ReplaceRange(paragraphs[0], 7, 4, "2026"),
                WorksObjectEdit.SetText(paragraphs[1], "Approved")], Guid.NewGuid(), "owner", token);
            author.ApplyObjects(batch);
            var sent = await authorDraft.SynchronizeAsync(connection, author, token);
            var pulled = await peerDraft.SynchronizeAsync(peer, reader, token);
            if (sent is not { Submitted: true } || pulled is not { Submitted: false } || sent.Version.Revision != pulled.Version.Revision ||
                reader.GetObjects().Read(WorksObjectKind.Paragraph).Items is not [{ Text: "Budget 2026" }, { Text: "Approved" }])
                throw new InvalidDataException("A second SDK session did not receive the approved batch.");

            using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
            bound.CancelAfter(TimeSpan.FromSeconds(3));
            await using var changes = reader.SubscribeChanges(0, bound.Token).GetAsyncEnumerator();
            if (!await changes.MoveNextAsync() || changes.Current.Origin != "SharedSync" || !author.Undo())
                throw new InvalidDataException("The shared revision did not use the SDK change stream or lost local undo.");
            var undone = await authorDraft.SynchronizeAsync(connection, author, token);
            var restored = await peerDraft.SynchronizeAsync(peer, reader, token);
            if (undone is not { Submitted: true } || restored?.Version.Revision != undone.Version.Revision ||
                reader.GetObjects().Read(WorksObjectKind.Paragraph).Items is not [{ Text: "Budget 2025" }, { Text: "Draft" }])
                throw new InvalidDataException("A peer did not receive the inverse of the batch.");
            Console.WriteLine("WORKS_SHARED_OBJECTS_OK");
        }
        finally
        {
            try
            {
                File.Delete(authorPath);
                File.Delete(peerPath);
                Directory.Delete(folder);
            }
            finally { await owner.RevokeLinkAsync(document.Id, link.Link.Id, CancellationToken.None); }
        }
    }
}
