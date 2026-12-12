using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

internal static class RemoteExample
{
    internal static async Task<int> RunAsync(string address, string? profile, CancellationToken token)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint))
        {
            Console.Error.WriteLine("Provide a valid Works service URL.");
            return 2;
        }
        using var http = new HttpClient { BaseAddress = endpoint };
        WorksServiceCredentials? credentials = null;
        if (profile is null)
        {
            if (Environment.GetEnvironmentVariable("JALIUM_WORKS_SAMPLE_TOKEN") is not { Length: > 0 } credential)
            {
                Console.Error.WriteLine("Set JALIUM_WORKS_SAMPLE_TOKEN for transient access, or select a stored --credential-profile on Windows.");
                return 2;
            }
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        }
        else
        {
            credentials = WorksServiceCredentials.OpenWindows(endpoint, profile);
        }
        var client = credentials is null ? new WorksDocumentClient(http) : new WorksDocumentClient(http, credentials);
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("Jalium Works SDK version example"));
        var document = await client.ImportAsync(source, "sdk-note.txt", Guid.NewGuid(), token);
        var result = await client.ApplyCommandsAsync(document.Id, new RemoteApplyRequest(document.CurrentVersion.Revision,
            Guid.NewGuid(), [new SetPageSetup(new PageSetup(612, 792))]), token);

        using var artifact = new MemoryStream();
        await client.DownloadAsync(document.Id, artifact, result.Revision, token);
        artifact.Position = 0;
        await using var opened = await WorksSdk.OpenAsync(artifact, new WorksOpenOptions(result.Name, ReadOnly: true), token);
        if (opened.GetSnapshot().Document is not TextDocument { Page.Width: 612 })
            throw new InvalidDataException("The committed version did not contain the expected page size.");

        var restored = await client.RestoreAsync(document.Id, new RemoteRestoreRequest(result.Revision,
            document.CurrentVersion.Revision, Guid.NewGuid()), token);
        var history = await client.ListVersionsAsync(document.Id, token: token);
        if (history.Versions.Length != 3 || restored.RestoredFrom != 0 || restored.Sha256 != document.CurrentVersion.Sha256)
            throw new InvalidDataException("The restored version did not preserve the original document.");

        var matched = await client.SearchAsync(new("SDK version", DocumentKind.Text, RemoteSearchField.Content, document.Id), token);
        var hit = matched.Hits.Single();
        var navigation = await client.ResolveSearchHitAsync(hit, token);
        if (hit.DocumentId != document.Id || hit.Revision != restored.Revision || navigation.Revision != restored.Revision ||
            navigation.Location != hit.Location || navigation.Location.Kind != RemoteSearchLocationKind.Paragraph ||
            navigation.ToEditorLocation() is not RemoteTextPresence range || range.EndOffset - range.StartOffset != "SDK version".Length ||
            client.SearchCircuit.Snapshot.State != WorksCircuitState.Ready)
            throw new InvalidDataException("The active search result did not resolve at the restored revision.");
        await VerifyServiceAuditAsync(client, document, restored, token);

        var jobs = credentials is null ? new WorksJobClient(http) : new WorksJobClient(http, credentials);
        source.Position = 0;
        using var conversion = CancellationTokenSource.CreateLinkedTokenSource(token);
        conversion.CancelAfter(TimeSpan.FromSeconds(20));
        var job = await jobs.SubmitAsync(source, "sdk-note.txt", DocumentFormat.Pdf, Guid.NewGuid(),
            new WorksJobOptions(WorksJobPriority.High, MaximumAttempts: 2), cancellationToken: conversion.Token);
        job = await WaitForConversionAsync(jobs, job, conversion.Token);
        if (job.State != WorksJobState.Succeeded || job.PageCount != 1 || job.Priority != WorksJobPriority.High || job.MaximumAttempts != 2 ||
            job.RenderEnvironment is not { FontManifestComplete: true } environment || environment.Fonts.IsDefaultOrEmpty)
            throw new InvalidDataException("The conversion did not produce the expected PDF.");
        using var pdf = new MemoryStream();
        await jobs.DownloadAsync(job.Id, pdf, token);
        pdf.Position = 0;
        await using var openedPdf = await WorksSdk.OpenAsync(pdf, new WorksOpenOptions("sdk-note.pdf"), token);
        if (openedPdf.Kind != DocumentKind.Pdf)
            throw new InvalidDataException("The downloaded artifact was not a PDF.");

        var replayKey = Guid.NewGuid();
        var replay = await jobs.ReplayAsync(job.Id, replayKey, conversion.Token);
        if ((await jobs.ReplayAsync(job.Id, replayKey, conversion.Token)).Id != replay.Id)
            throw new InvalidDataException("Repeating a replay request did not return the same job.");
        replay = await WaitForConversionAsync(jobs, replay, conversion.Token);
        if (replay.State != WorksJobState.Succeeded || replay.ReplayedFromJobId != job.Id ||
            replay.RenderEnvironment is not { } repeated || !environment.Matches(repeated))
            throw new InvalidDataException("The replayed export did not match the original font and page geometry.");

        Console.WriteLine($"Committed revision {result.Revision} and restored revision {restored.Revision}.");
        Console.WriteLine("Resolved a permission-filtered search anchor on the restored revision.");
        Console.WriteLine($"Downloaded conversion job {job.Id:D} with {job.PageCount} page(s).");
        Console.WriteLine("Replayed a fixed-page export with the same font manifest and text geometry.");
        Console.WriteLine("WORKS_SDK_QUEUE_OPTIONS_OK");
        source.Position = 0;
        await VerifyQueuedPngAsync(jobs, source, conversion.Token);
        var recoverySource = PdfTextRecoveryExample.CreateSource();
        await VerifyQueuedValidationAsync(jobs, recoverySource, conversion.Token);
        using var sourcePdf = new MemoryStream(recoverySource.Bytes.ToArray());
        var recovered = await jobs.SubmitAsync(sourcePdf, "handover.pdf", DocumentFormat.Docx, Guid.NewGuid(),
            allowLoss: true, cancellationToken: conversion.Token);
        recovered = await WaitForConversionAsync(jobs, recovered, conversion.Token);
        if (recovered.State != WorksJobState.SucceededWithWarnings || recovered.PdfTextRecovery is not { SourcePageCount: 2 } report
            || report.Pages is not [_, { ParagraphCount: 0 }] || !report.Notices.Any(notice => notice.Code == "PDF_RECOVERY_NO_TEXT"))
            throw new InvalidDataException("The conversion did not return a text-recovery report.");
        using var wordFile = new MemoryStream();
        await jobs.DownloadAsync(recovered.Id, wordFile, token);
        wordFile.Position = 0;
        await using var word = await WorksSdk.OpenAsync(wordFile, new WorksOpenOptions("Handover.docx"), token);
        if (word.GetSnapshot().Document is not TextDocument { Paragraphs: [{ Text: "Project handover" }, ..] })
            throw new InvalidDataException("The downloaded Word file did not contain the recovered heading.");
        Console.WriteLine("Downloaded a recovered DOCX and its page-level PDF conversion report.");
        await SlideTableExample.RunRemoteAsync(client, token);
        await TextPictureExample.RunRemoteAsync(client, token);
        await StructuredEditingExample.RunRemoteAsync(client, token);
        await SpreadsheetProtectionExample.VerifyRemoteAsync(client, token);
        await VerifyPivotCommandsAsync(client, token);
        await VerifyProtectedEditingAsync(client, token);
        await VerifyFixedArrayCommandsAsync(client, token);
        var shared = new WorksSharedDocumentClient(http, credentials);
        await DocumentObjectsExample.RunRemoteAsync(client, shared, endpoint, token);
        await VerifySharedReviewAsync(client, shared, endpoint, token);
        if (Guid.TryParse(Environment.GetEnvironmentVariable("JALIUM_WORKS_SAMPLE_INBOX_RECIPIENT"), out var recipient) &&
            Environment.GetEnvironmentVariable("JALIUM_WORKS_SAMPLE_INBOX_TOKEN") is { Length: > 0 } receiverToken)
        {
            if (Guid.TryParse(Environment.GetEnvironmentVariable("JALIUM_WORKS_TEST_ADMIN_TENANT"), out var tenant))
                await AdministrationExample.VerifyAsync(client, jobs, endpoint, tenant, recipient, receiverToken, token);
            await VerifyInboxAsync(client, shared, new WorksApprovalClient(http, credentials), endpoint, recipient, receiverToken, token);
            if (Environment.GetEnvironmentVariable("JALIUM_WORKS_SAMPLE_SHARED_CAPACITY") == "1")
                await VerifySharedCapacityAsync(client, shared, endpoint, receiverToken, token);
        }
        return 0;
    }

    private static async Task VerifySharedCapacityAsync(WorksDocumentClient owner, WorksSharedDocumentClient ownerLinks,
        Uri endpoint, string memberToken, CancellationToken token)
    {
        var sheet = Worksheet.Create("Planning");
        await using var workbook = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var source = new MemoryStream();
        await workbook.SaveCopyAsync(source, DocumentFormat.Works, cancellationToken: token);
        source.Position = 0;
        var imported = await owner.ImportAsync(source, "Capacity fixture.jwork", Guid.NewGuid(), token);
        var link = await owner.CreateLinkAsync(imported.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddMinutes(15)), token);
        try
        {
            using var memberHttp = new HttpClient { BaseAddress = endpoint };
            memberHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken);
            var readerLinks = new WorksSharedDocumentClient(memberHttp);
            var address = WorksSharedDocumentClient.GetLinkAddress(endpoint, link);
            var editor = await ownerLinks.OpenAsync(address, token: token);
            var viewer = await readerLinks.OpenAsync(address, token: token);
            if (editor.Document is not { Access: RemoteLinkAccess.Edit, Capacity.RequestedAccess: RemoteLinkAccess.Edit } ||
                viewer.Document is not { Access: RemoteLinkAccess.View, Capacity.RequestedAccess: RemoteLinkAccess.Edit })
                throw new InvalidDataException("Shared workbook admission did not downgrade a second editor to read-only.");
            await RequireDiagnosticAsync("SHARE_CAPACITY_FULL",
                () => new WorksSharedDocumentClient(memberHttp).OpenAsync(address, token: token));
            await RequireDiagnosticAsync("SHARE_PERMISSION_DENIED",
                () => viewer.DownloadEditingSnapshotAsync(imported.CurrentVersion.Revision, Stream.Null, token));

            var first = await editor.ApplyCommandsAsync(Change(imported.CurrentVersion.Revision, "12"), token);
            var second = await editor.ApplyCommandsAsync(Change(first.Revision, "15"), token);
            var excess = Change(second.Revision, "18");
            await RequireDiagnosticAsync("SHARE_OPERATION_RATE", () => editor.ApplyCommandsAsync(excess, token));
            if ((await viewer.GetAsync(token)).Version.Sha256 != second.Sha256 ||
                (await ownerLinks.OpenAsync(address, token: token)).Document.Access != RemoteLinkAccess.Edit)
                throw new InvalidDataException("Excess requests interrupted a workbook session that was already admitted.");

            await editor.ReleaseCapacityAsync(token);
            await RequireDiagnosticAsync("SHARE_SESSION_EXPIRED", () => editor.GetAsync(token));
            var reopened = await ownerLinks.OpenAsync(address, token: token);
            await RequireDiagnosticAsync("SHARE_OPERATION_RATE", () => reopened.ApplyCommandsAsync(excess, token));
            await reopened.ReleaseCapacityAsync(token);
            await viewer.ReleaseCapacityAsync(token);
            var next = await readerLinks.OpenAsync(address, token: token);
            if (next.Document.Access != RemoteLinkAccess.Edit || (await next.ApplyCommandsAsync(excess, token)).Revision != second.Revision + 1)
                throw new InvalidDataException("A new workbook editor could not use the returned seat and write budget.");
            await next.ReleaseCapacityAsync(token);
            Console.WriteLine("WORKS_SHARED_CAPACITY_SDK_OK");
        }
        finally { await owner.RevokeLinkAsync(imported.Id, link.Link.Id, token); }

        RemoteApplyRequest Change(long revision, string input) =>
            new(revision, Guid.NewGuid(), [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new(input)))]);

        static async Task RequireDiagnosticAsync(string code, Func<Task> action)
        {
            try { await action(); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == code) { return; }
            throw new InvalidOperationException("Expected shared capacity diagnostic " + code + ".");
        }
    }

    private static async Task VerifySharedReviewAsync(WorksDocumentClient owner, WorksSharedDocumentClient shared, Uri endpoint,
        CancellationToken token)
    {
        const string replacement = "Updated plan";
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("Initial plan\n" + replacement));
        var imported = await owner.ImportAsync(content, "Review workflow.txt", Guid.NewGuid(), token);
        var link = await owner.CreateLinkAsync(imported.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddMinutes(15)), token);
        try
        {
            var review = await shared.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(endpoint, link), token: token);
            var first = await review.ReadReviewAsync(token: token);
            var second = await review.ReadReviewAsync(position: 2, token: token);
            await review.PostReviewAsync(new(first.Revision, Guid.NewGuid(), first.Target!.Id, "Confirm the initial plan."), token);
            var threadPage = await review.ReadReviewAsync(token: token);
            var thread = threadPage.Messages.Single();
            var resolved = await review.SetReviewThreadResolvedAsync(
                new(threadPage.Revision, Guid.NewGuid(), threadPage.Target!.Id, thread.ThreadId, true), token);
            if (!(await review.ReadReviewAsync(token: token)).Messages.Single().IsResolved)
                throw new InvalidDataException("The shared comment did not retain its resolved state.");

            var removed = await owner.ApplyCommandsAsync(imported.Id, new(resolved.Revision, Guid.NewGuid(),
                [new ReplaceParagraphs([new TextParagraph(second.Target!.Id, [new TextRun(replacement)])])]), token);
            var detached = await review.ReadDetachedReviewAsync(token: token);
            if (detached.Revision != removed.Revision || detached.Target?.Excerpt != "Initial plan" ||
                detached.Messages.Single().ThreadId != thread.ThreadId)
                throw new InvalidDataException("The shared comment lost its original quote or identity.");
            var repaired = await review.RepairReviewAnchorAsync(
                new(detached.Revision, Guid.NewGuid(), second.Target.Id, thread.ThreadId, replacement), token);
            var reopened = await review.SetReviewThreadResolvedAsync(
                new(repaired.Revision, Guid.NewGuid(), second.Target.Id, thread.ThreadId, false), token);
            var after = await review.ReadReviewAsync(token: token);
            if (after.Revision != reopened.Revision || after.DetachedThreadCount != 0 || after.Messages.Single() != thread)
                throw new InvalidDataException("The repaired and reopened comment changed its original message.");
        }
        finally { await owner.RevokeLinkAsync(imported.Id, link.Link.Id, token); }
        Console.WriteLine("SHARED_REVIEW_WORKFLOW_OK");
    }

    private static async Task VerifyInboxAsync(WorksDocumentClient owner, WorksSharedDocumentClient shared,
        WorksApprovalClient submitter, Uri endpoint, Guid recipient, string receiverToken, CancellationToken token)
    {
        using var http = new HttpClient { BaseAddress = endpoint };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", receiverToken);
        var inbox = new WorksInboxClient(http);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("Review the inventory total."));
        var document = await owner.ImportAsync(content, "Sample mention.txt", Guid.NewGuid(), token);
        var share = new RemoteShareRequest(recipient, RemoteDocumentRole.Reader);
        await owner.ShareAsync(document.Id, share, token);
        await owner.ShareAsync(document.Id, share, token);
        var link = await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, DateTimeOffset.UtcNow.AddMinutes(15)), token);
        try
        {
            var session = await shared.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(endpoint, link), token: token);
            var page = await session.ReadReviewAsync(token: token);
            if (!page.CanMention || (await session.ListReviewRecipientsAsync(token)).Recipients.Single().SubjectId != recipient)
                throw new InvalidDataException("The remote SDK could not select the registered reviewer.");
            var post = new RemoteReviewPost(page.Revision, Guid.NewGuid(), page.Target!.Id, "Please confirm the inventory total.")
            { MentionedSubjects = [recipient] };
            var receipt = await session.PostReviewAsync(post, token);
            var replay = await session.PostReviewAsync(post, token);
            var notifications = (await inbox.GetAsync(token)).Items.Where(item => item.DocumentId == document.Id).ToArray();
            if (replay.Revision != receipt.Revision || notifications is not [
                    { Kind: RemoteInboxEventKind.ReviewMention, Revision: var revision, IsRead: false },
                    { Kind: RemoteInboxEventKind.DocumentShared, IsRead: false }] || revision != receipt.Revision)
                throw new InvalidDataException("The remote SDK did not receive one share and one mention at the committed revision.");
            var acknowledged = await inbox.MarkReadAsync(new(Ids: [.. notifications.Select(item => item.Id)]), token);
            if (acknowledged.Items.Count(item => item.DocumentId == document.Id && item.IsRead) != 2)
                throw new InvalidDataException("The remote SDK could not mark the notifications as read.");
            Console.WriteLine("WORKS_INBOX_SDK_OK");

            var thread = await session.ReadReviewAsync(token: token);
            if (!thread.CanAssignTasks || thread.Messages.Length != 1)
                throw new InvalidDataException("The remote SDK could not locate the review task source.");
            var request = new RemoteReviewTaskAssignment(thread.Revision, Guid.NewGuid(),
                new(thread.Position, thread.Target!.Id, thread.Messages[0].ThreadId), recipient, "Confirm inventory",
                DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7)));
            var task = await session.AssignReviewTaskAsync(request, token);
            var retried = await session.AssignReviewTaskAsync(request, token);
            var tasks = new WorksReviewTaskClient(http);
            var assigned = await tasks.GetAsync(RemoteReviewTaskScope.AssignedToMe, completed: false, reveal: task.Id, cancellationToken: token);
            if (task.Id != retried.Id || assigned.Tasks.Single(item => item.Id == task.Id).Source.Revision != receipt.Revision ||
                (await inbox.GetAsync(token)).Items.Count(item => item.ReviewTaskId == task.Id && item.Revision == receipt.Revision) != 1)
                throw new InvalidDataException("The remote SDK did not receive one assignment tied to the comment revision.");
            var completed = await tasks.SetStateAsync(document.Id, task.Id, new(task.Version, true), token);
            if (!completed.IsCompleted || completed.Version != task.Version + 1 || completed.Source != task.Source)
                throw new InvalidDataException("The remote SDK could not complete the task while preserving its review context.");
            Console.WriteLine("WORKS_REVIEW_TASKS_SDK_OK");
            await VerifyApprovalsAsync(owner, submitter, new WorksApprovalClient(http), inbox, document.Id, receipt, recipient, token);
            await VerifySyncConflictsAsync(owner, http, inbox, endpoint, recipient, token);
        }
        finally { await owner.RevokeLinkAsync(document.Id, link.Link.Id, token); }
    }

    private static async Task VerifyApprovalsAsync(WorksDocumentClient documents, WorksApprovalClient submitter,
        WorksApprovalClient reviewer, WorksInboxClient inbox, Guid documentId, RemoteDocumentVersion source, Guid recipient,
        CancellationToken token)
    {
        var board = await submitter.GetAsync(documentId, token);
        if (!board.CanSubmit || board.Current.Revision != source.Revision ||
            board.EligibleReviewers.All(person => person.SubjectId != recipient))
            throw new InvalidDataException("The remote SDK did not find the eligible reviewer or current revision.");
        var submission = new RemoteApprovalSubmission(source.Revision, Guid.NewGuid(), [recipient], "Approve the inventory total");
        var pending = await submitter.SubmitAsync(documentId, submission, token);
        var repeated = await submitter.SubmitAsync(documentId, submission, token);
        var first = (await reviewer.GetAsync(documentId, token)).Approvals.Single(item => item.Id == pending.Id);
        if (pending.Id != repeated.Id || !first.CanDecide || first.Status != RemoteApprovalStatus.Pending ||
            (await inbox.GetAsync(token)).Items.Count(item => item.ApprovalId == pending.Id && item.Revision == source.Revision &&
                item.Kind == RemoteInboxEventKind.ApprovalRequested) != 1)
            throw new InvalidDataException("The remote SDK did not receive one request tied to its approval and revision.");

        var decision = new RemoteApprovalDecision(first.Version, Guid.NewGuid(), RemoteApprovalAction.Approve, "Inventory checked.");
        var approved = await reviewer.DecideAsync(documentId, first.Id, decision, token);
        var replay = await reviewer.DecideAsync(documentId, first.Id, decision, token);
        if (approved is not { Status: RemoteApprovalStatus.Approved, IsCurrent: true,
                Stages: [{ Decision: RemoteApprovalAction.Approve, Note: "Inventory checked." }] } ||
            approved.Revision != source.Revision || approved.Sha256 != source.Sha256 || replay.Version != approved.Version)
            throw new InvalidDataException("The SDK did not retain the exact approved content and decision after replay.");

        var edited = await documents.ApplyCommandsAsync(documentId,
            new(source.Revision, Guid.NewGuid(), [new SetPageSetup(new PageSetup(500, 700))]), token);
        board = await submitter.GetAsync(documentId, token);
        var historical = board.Approvals.Single(item => item.Id == first.Id);
        if (board.Current.Revision != edited.Revision || historical.IsCurrent || historical.Sha256 != source.Sha256 ||
            historical.Status != RemoteApprovalStatus.Approved || historical.Revision != source.Revision)
            throw new InvalidDataException("The SDK displayed the approval as current after changing document content.");
        Console.WriteLine("WORKS_APPROVALS_SDK_OK");
    }

    private static async Task VerifySyncConflictsAsync(WorksDocumentClient owner, HttpClient editorHttp, WorksInboxClient inbox,
        Uri endpoint, Guid editorId, CancellationToken token)
    {
        var original = TextParagraph.Create("Proposed inventory balance");
        var source = new TextDocument(Guid.NewGuid(), [original], new PageSetup());
        await using var initial = WorksSdk.FromDocument(source);
        using var package = new MemoryStream();
        await initial.SaveCopyAsync(package, DocumentFormat.Works, cancellationToken: token);
        package.Position = 0;
        var file = await owner.ImportAsync(package, "Sample sync conflict.jwork", Guid.NewGuid(), token);
        var baseline = file.CurrentVersion;
        await owner.ShareAsync(file.Id, new(editorId, RemoteDocumentRole.Editor), token);

        var competing = await owner.ApplyCommandsAsync(file.Id, new(baseline.Revision, Guid.NewGuid(), [
            new ReplaceTextRanges([new(original.Id, 0, original.Text, "Recorded balance")], "Service editor", DateTimeOffset.UtcNow)
        ]), token);
        var local = original with { Runs = [new TextRun("Offline inventory proposal")] };
        await using var draft = WorksSdk.FromDocument(source with { Paragraphs = [local] });
        using var localPackage = new MemoryStream();
        await draft.SaveCopyAsync(localPackage, DocumentFormat.Works, cancellationToken: token);
        byte[] bytes = localPackage.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        var editor = new WorksDocumentClient(editorHttp);
        var request = new RemoteBeginDocumentUpload(Guid.NewGuid(), new("Offline inventory.jwork", bytes.LongLength, digest))
        {
            RevisionTarget = new(file.Id, baseline.Revision, baseline.Sha256)
        };
        var upload = await editor.BeginUploadAsync(request, token);
        await editor.UploadChunkAsync(upload.Id, 0, bytes, token);
        var copy = await editor.CompleteRevisionUploadAsync(upload.Id, request, token);
        var replay = await editor.BeginUploadAsync(request, token);
        if (!copy.IsConflictCopy || replay.PublishedRevision?.DocumentId != copy.DocumentId || copy.Version.Sha256 != digest ||
            (await inbox.GetAsync(token)).Items.Single(item => item.DocumentId == copy.DocumentId && item.Kind == RemoteInboxEventKind.SyncConflict)
                is not { Revision: 0, Conflict: { Kind: RemoteSyncConflictKind.OfflineCopy } conflict } ||
            conflict.BaseRevision != baseline.Revision || conflict.ComparedRevision != competing.Revision)
            throw new InvalidDataException("The remote SDK did not receive an exact, deduplicated offline conflict copy notice.");

        var grant = await owner.CreateLinkAsync(file.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, DateTimeOffset.UtcNow.AddMinutes(15)), token);
        try
        {
            var editorShared = new WorksSharedDocumentClient(editorHttp);
            var edit = await editorShared.OpenAsync(WorksSharedDocumentClient.GetLinkAddress(endpoint, grant), token: token);
            Guid operation = Guid.NewGuid();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var input = new MemoryStream(bytes, writable: false);
                try
                {
                    await edit.MergeWordEditingSnapshotAsync(input, baseline.Revision, operation, token);
                    throw new InvalidDataException("The shared merge overwrote overlapping text.");
                }
                catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT") { }
            }
            var shared = (await inbox.GetAsync(token)).Items.Single(item => item.DocumentId == file.Id && item.Kind == RemoteInboxEventKind.SyncConflict);
            if (shared.Revision != competing.Revision ||
                shared.Conflict != new RemoteSyncConflict(RemoteSyncConflictKind.SharedMerge, baseline.Revision, competing.Revision) ||
                (await owner.GetAsync(file.Id, token)).CurrentVersion.Sha256 != competing.Sha256)
                throw new InvalidDataException("The shared conflict notice did not retain the unchanged competing document revision.");
        }
        finally { await owner.RevokeLinkAsync(file.Id, grant.Link.Id, token); }
        Console.WriteLine("WORKS_SYNC_CONFLICT_INBOX_SDK_OK");
    }

    private static async Task VerifyServiceAuditAsync(WorksDocumentClient client, RemoteDocument document,
        RemoteDocumentVersion restored, CancellationToken token)
    {
        Guid trace;
        try
        {
            await client.RestoreAsync(document.Id, new(document.CurrentVersion.Revision, 0, Guid.NewGuid()), token);
            throw new InvalidDataException("The service accepted a stale restore.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT")
        {
            trace = Guid.Parse(error.Diagnostic.TraceId);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var page = await client.ListAuditAsync(document.Id, token: deadline.Token);
        while (!page.Events.Any(entry => entry.TraceId == trace && entry.Stage == RemoteAuditStage.Responded))
        {
            await Task.Delay(100, deadline.Token);
            page = await client.ListAuditAsync(document.Id, token: deadline.Token);
        }
        if (page.Integrity != "HMAC-SHA256" || page.Events.Any(entry => entry.DocumentId != document.Id) ||
            !page.Events.Any(entry => entry is { Operation: RemoteServiceOperation.RestoreDocument, HttpStatus: 200 } &&
                entry.Revision == restored.Revision) ||
            !page.Events.Any(entry => entry is { Operation: RemoteServiceOperation.RestoreDocument, HttpStatus: 409,
                DiagnosticCode: "REVISION_CONFLICT" } && entry.TraceId == trace))
            throw new InvalidDataException("The owner audit did not retain the restore and conflict at their expected revisions.");

        var preview = await client.GetServiceDiagnosticsAsync(token);
        if (preview.SchemaVersion != 1 || preview.Integrity != page.Integrity ||
            !preview.Events.Any(entry => entry.TraceId == trace && entry.DiagnosticCode == "REVISION_CONFLICT"))
            throw new InvalidDataException("The diagnostic preview did not include the audit trace.");
        using var exported = new MemoryStream();
        await client.DownloadServiceDiagnosticsAsync(exported, token);
        exported.Position = 0;
        using var bundle = await JsonDocument.ParseAsync(exported, cancellationToken: token);
        var projection = bundle.RootElement;
        var raw = projection.GetRawText();
        if (!projection.GetProperty("events").EnumerateArray().Any(entry =>
                entry.GetProperty("traceId").GetGuid() == trace && entry.GetProperty("diagnosticCode").GetString() == "REVISION_CONFLICT") ||
            raw.Contains(document.Id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            raw.Contains(document.Name, StringComparison.Ordinal) ||
            raw.Contains("Jalium Works SDK version example", StringComparison.Ordinal))
            throw new InvalidDataException("The diagnostic export omitted the trace or included document data.");
        Console.WriteLine("Verified owner audit and redacted diagnostics through the typed remote SDK.");
    }

    private static async Task VerifyProtectedEditingAsync(WorksDocumentClient client, CancellationToken token)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Protected inventory form"));
        var imported = await client.ImportAsync(input, "Protection.txt", Guid.NewGuid(), token);
        var protectedRevision = await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(imported.CurrentVersion.Revision,
            Guid.NewGuid(), [new SetTextEditingProtection(new(TextEditingMode.Comments))]), token);
        try
        {
            await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(protectedRevision.Revision,
                Guid.NewGuid(), [new SetPageSetup(new PageSetup(612, 792))]), token);
            throw new InvalidDataException("The service accepted an edit outside comment-only protection.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "PERMISSION_DENIED") { }
        using var copy = new MemoryStream();
        await client.DownloadAsync(imported.Id, copy, protectedRevision.Revision, token);
        copy.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(copy, new WorksOpenOptions(protectedRevision.Name), token);
        if (reopened.GetSnapshot().Document is not TextDocument { EditingProtection.Mode: TextEditingMode.Comments })
            throw new InvalidDataException("The service did not retain Word's serialized protection mode.");
        Console.WriteLine("Rejected a Word edit outside the committed comment-only protection mode.");
    }

    private static async Task VerifyFixedArrayCommandsAsync(WorksDocumentClient client, CancellationToken token)
    {
        var sheet = Worksheet.Create("Fixed results");
        await using var book = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var input = new MemoryStream();
        await book.SaveCopyAsync(input, DocumentFormat.Works, cancellationToken: token);
        input.Position = 0;
        var imported = await client.ImportAsync(input, "Fixed.jwork", Guid.NewGuid(), token);
        var arrayId = Guid.NewGuid();
        var range = new CellRange(new(0, 0), new(1, 1));
        var committed = await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(imported.CurrentVersion.Revision,
            Guid.NewGuid(), [new SetWorksheetArrayFormula(sheet.Id, arrayId, range, "={2,4;6,8}")]), token);
        try
        {
            await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(committed.Revision, Guid.NewGuid(),
                [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new("99")))]), token);
            throw new InvalidDataException("The service accepted a partial edit to a fixed array.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "FIXED_ARRAY_EDIT_CONFLICT") { }
        using var copy = new MemoryStream();
        await client.DownloadAsync(imported.Id, copy, committed.Revision, token);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions(committed.Name), token);
        if (ExcelSdk.GetArrayFormulas(reopened, sheet.Id).Single().Id != arrayId ||
            new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).Value(sheet.Id, new(1, 1)).Number != 8)
            throw new InvalidDataException("The service did not retain the typed fixed array and result cells.");
        Console.WriteLine("Committed a fixed Excel array and rejected a partial write through the revision API.");
    }

    private static async Task VerifyPivotCommandsAsync(WorksDocumentClient client, CancellationToken token)
    {
        var source = Worksheet.Create("Orders") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("Route")).Add(new(0, 1), new("Quantity"))
                .Add(new(1, 0), new("North")).Add(new(1, 1), new("4"))
                .Add(new(2, 0), new("North")).Add(new(2, 1), new("6"))
        };
        var report = Worksheet.Create("Summary");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "RouteSummary",
            new(source.Id, new(new(0, 0), new(2, 1))), new(0, 0), [0], [], [new(1, WorkbookPivotAggregate.Sum)]);
        await using var book = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, report]));
        using var input = new MemoryStream();
        await book.SaveCopyAsync(input, DocumentFormat.Works, cancellationToken: token);
        input.Position = 0;
        var imported = await client.ImportAsync(input, "Route.jwork", Guid.NewGuid(), token);
        var committed = await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(
            imported.CurrentVersion.Revision, Guid.NewGuid(), [new SetWorksheetPivot(report.Id, definition)]), token);
        using var copy = new MemoryStream();
        await client.DownloadAsync(imported.Id, copy, committed.Revision, token);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions(committed.Name), token);
        var restored = ExcelSdk.GetPivotTables(reopened, report.Id).Single();
        if (restored.Definition.Id != definition.Id ||
            ExcelSdk.PreviewPivot(reopened, report.Id, restored.Definition).ValueAt(new(1, 1)).Number != 10)
            throw new InvalidDataException("The service did not retain the authored pivot table and cache.");
        Console.WriteLine("Committed an Excel PivotTable and its cache through the revision API.");
    }

    private static async Task VerifyQueuedPngAsync(WorksJobClient client, Stream source, CancellationToken token)
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var options = new PngPageOptions(Dpi: 72, Clip: new(72, 72, 160, 64), Background: PngBackground.Transparent,
            CalculationTime: time) { CultureName = "en-US" };
        var pending = await client.SubmitPngAsync(source, "sdk-note.txt", options, Guid.NewGuid(),
            new WorksJobOptions(WorksJobPriority.High, MaximumAttempts: 2), token);
        var result = await WaitForConversionAsync(client, pending, token);
        if (result.State != WorksJobState.Succeeded || result.Format != "Png" || result.PngOptions != options ||
            result.Priority != WorksJobPriority.High || result.MaximumAttempts != 2 ||
            result.PngPage is not { PageNumber: 1, PixelWidth: 160, PixelHeight: 64, ColorSpace: "sRGB", Background: PngBackground.Transparent } ||
            result.PngEnvironment is not { FontManifestComplete: true, PixelSha256.Length: 64 } measured || measured.Fonts.IsDefaultOrEmpty ||
            measured.Settings.CultureName != "en-US" || measured.Settings.TimeZoneId != "UTC" || !measured.Settings.CalculationTime.EqualsExact(time))
            throw new InvalidDataException("The service did not return the requested PNG page and its image receipt.");
        using var image = new MemoryStream();
        await client.DownloadAsync(result.Id, image, token);
        byte[] bytes = image.ToArray();
        if (!bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            Convert.ToHexString(SHA256.HashData(bytes)) != result.Sha256)
            throw new InvalidDataException("The downloaded PNG bytes did not match the published hash.");

        var key = Guid.NewGuid();
        var replay = await client.ReplayAsync(result.Id, key, token);
        if ((await client.ReplayAsync(result.Id, key, token)).Id != replay.Id)
            throw new InvalidDataException("The queued PNG replay was not idempotent.");
        replay = await WaitForConversionAsync(client, replay, token);
        if (replay.State != WorksJobState.Succeeded || replay.ReplayedFromJobId != result.Id || replay.PngOptions != options ||
            replay.Sha256 != result.Sha256 || replay.PngEnvironment is not { } repeated || !measured.Matches(repeated))
            throw new InvalidDataException("The queued PNG replay did not reproduce the original image.");
        using var replayedImage = new MemoryStream();
        await client.DownloadAsync(replay.Id, replayedImage, token);
        if (!replayedImage.ToArray().AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("The replayed PNG bytes changed.");

        Console.WriteLine("WORKS_SDK_QUEUE_PNG_REPLAY_OK");
        Console.WriteLine("WORKS_SDK_QUEUE_PNG_OK");
    }

    private static async Task VerifyQueuedValidationAsync(WorksJobClient client, PdfDocument source, CancellationToken token)
    {
        using var input = new MemoryStream(source.Bytes.ToArray(), writable: false);
        var pending = await client.SubmitValidationAsync(input, "handover.pdf", Guid.NewGuid(),
            new WorksJobOptions(WorksJobPriority.Low, MaximumAttempts: 2), token);
        var result = await WaitForConversionAsync(client, pending, token);
        if (result.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings) ||
            result.Format != "Validation" || result.Priority != WorksJobPriority.Low || result.MaximumAttempts != 2 ||
            result.Validation is not
                { Status: WorksDocumentValidationStatus.Valid, Format: DocumentFormat.Pdf, Kind: DocumentKind.Pdf, PageCount: 2 })
            throw new InvalidDataException("The service did not validate the two-page PDF.");

        using var body = new MemoryStream();
        await client.DownloadAsync(result.Id, body, token);
        byte[] bytes = body.ToArray();
        using var report = JsonDocument.Parse(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != result.Sha256 ||
            report.RootElement.GetProperty("status").GetString() != nameof(WorksDocumentValidationStatus.Valid) ||
            report.RootElement.GetProperty("pageCount").GetInt32() != result.Validation.PageCount)
            throw new InvalidDataException("The validation report artifact did not match the job status.");

        await using var plaintext = PdfSdk.FromDocument(source);
        var protectedPdf = await PdfSdk.ProtectCopyAsync(plaintext, "sample-view".AsMemory(), "sample-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128), cancellationToken: token);
        using var protectedInput = new MemoryStream(protectedPdf.Bytes.ToArray(), writable: false);
        var protectedJob = await client.SubmitValidationAsync(protectedInput, "protected-handover.pdf", Guid.NewGuid(),
            cancellationToken: token);
        var protectedResult = await WaitForConversionAsync(client, protectedJob, token);
        if (protectedResult.State != WorksJobState.SucceededWithWarnings || protectedResult.Error is not null ||
            protectedResult.Validation is not
                { Status: WorksDocumentValidationStatus.PasswordRequired, Format: DocumentFormat.Pdf, Kind: DocumentKind.Pdf, PageCount: null } restriction ||
            !restriction.Findings.Any(finding => finding.Code == "PDF_PASSWORD_REQUIRED"))
            throw new InvalidDataException("The encrypted PDF did not return a password-required validation report.");

        Console.WriteLine("WORKS_SDK_QUEUE_VALIDATION_OK");
    }

    private static async Task<WorksJob> WaitForConversionAsync(WorksJobClient client, WorksJob job, CancellationToken token)
    {
        while (job.State is WorksJobState.Queued or WorksJobState.Running)
        {
            await Task.Delay(200, token);
            job = await client.GetAsync(job.Id, token);
        }
        return job;
    }
}
