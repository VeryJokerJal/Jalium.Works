using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SavePreflightTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-save-preflight-");

    [Fact]
    public async Task ReadOnlyOriginalCanBeCopiedExactlyButCannotBeWrittenInPlace()
    {
        string path = InFolder("source.txt");
        byte[] original = "\uFEFF现有文字\r\n保留换行\r\n"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        var file = new FileInfo(path) { IsReadOnly = true };
        try
        {
            await using var opened = await WordSdk.OpenAsync(path);
            var locked = opened.PreflightSave(path);
            Assert.Equal(SavePreflightState.ReadOnly, locked.State);
            Assert.Equal(path, locked.Destination);
            Assert.True(locked.IsOriginal);
            Assert.NotNull(locked.Code);
            await Assert.ThrowsAsync<WorksSdkException>(() => opened.SaveAsync(path,
                new SaveOptions(Overwrite: true) { Preflight = locked }));

            var copy = opened.PreflightSave(Format.Text);
            Assert.Equal(SavePreflightState.PreservesSource, copy.State);
            Assert.Equal(Format.Text, copy.Format);
            Assert.True(copy.IsExactCopy);
            Assert.False(copy.IsOriginal);
            Assert.Null(copy.Destination);

            using var output = new MemoryStream();
            var written = await opened.SaveCopyWithPreflightAsync(output, copy);
            Assert.False(written.SourceCommitted);
            Assert.Equal(original, output.ToArray());
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally { file.IsReadOnly = false; }
    }

    [Fact]
    public async Task ReportsMismatchedFormatAndUnsupportedPasswordBeforeWriting()
    {
        await using var workbook = WorksSdk.Create(DocumentKind.Workbook);
        var mismatched = workbook.PreflightSave(Format.Docx);
        Assert.Equal(SavePreflightState.Unsupported, mismatched.State);
        Assert.Equal(Format.Docx, mismatched.Format);
        Assert.NotNull(mismatched.Code);

        await using var word = WordSdk.FromDocument(Text("Working copy"));
        var protectedText = word.PreflightSave(Format.Text, protectWithPassword: true);
        Assert.Equal(SavePreflightState.Unsupported, protectedText.State);
        Assert.True(protectedText.PasswordRequested);
        Assert.NotNull(protectedText.Code);
        var unrecognized = word.PreflightSave(InFolder("target.not_office"));
        Assert.Equal(SavePreflightState.Unsupported, unrecognized.State);
        Assert.Null(unrecognized.Format);
        Assert.Empty(_folder.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task RejectsWrongPathAndEditedRevisionBeforeChangingEitherDestinationOrRecovery()
    {
        string target = InFolder("chosen.docx"), other = InFolder("other.docx"), recovery = InFolder("recovery.json");
        byte[] retained = "existing target bytes"u8.ToArray();
        byte[] retainedOther = "another file"u8.ToArray();
        await File.WriteAllBytesAsync(target, retained);
        await File.WriteAllBytesAsync(other, retainedOther);

        await using var session = WordSdk.FromDocument(Text("Before"));
        await DocumentStore.WriteRecoveryAsync(recovery, session.GetEditorSession(), "Before");
        byte[] retainedRecovery = await File.ReadAllBytesAsync(recovery);
        var approved = session.PreflightSave(target);
        Assert.Equal((session.DocumentId, session.GetSnapshot().Revision, target), (approved.DocumentId, approved.Revision, approved.Destination));
        Assert.Equal(SavePreflightState.Ready, approved.State);
        var options = new SaveOptions(Overwrite: true) { Preflight = approved, RecoveryPath = recovery };
        await AssertRevisionConflict(() => session.SaveAsync(other, options));
        Assert.Equal(retainedOther, await File.ReadAllBytesAsync(other));

        Edit(session, "After");
        await AssertRevisionConflict(() => session.SaveAsync(target, options));
        Assert.Equal(retained, await File.ReadAllBytesAsync(target));
        Assert.Equal(retainedRecovery, await File.ReadAllBytesAsync(recovery));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));

        var fresh = session.PreflightSave(target);
        var saved = await session.SaveAsync(target, options with { Preflight = fresh });
        Assert.Equal(fresh.Revision, saved.Revision);
        Assert.True(saved.SourceCommitted);
        var recovered = await WorksSdk.RecoverSaveAsync(recovery);
        await using var recoveredSession = recovered.Session;
        Assert.True(recovered.DestinationCommitted);
        Assert.Equal("After", WordSdk.GetDocument(recoveredSession).Paragraphs.Single().Text);
    }

    [Fact]
    public async Task StreamApprovalDetectsAnotherDocumentAndAChangedPlanAtTheSameRevision()
    {
        await using var session = WordSdk.FromDocument(Text("Source"));
        await using var different = WordSdk.FromDocument(Text("Another document"));
        var approval = session.PreflightSave(Format.Docx);
        Assert.Equal(SavePreflightState.Ready, approval.State);

        byte[] retained = "caller-owned stream"u8.ToArray();
        using var output = new MemoryStream();
        output.Write(retained);
        output.Position = 3;
        await AssertRevisionConflict(() => different.SaveCopyWithPreflightAsync(output, approval, allowLoss: true));
        Assert.Equal(3, output.Position);
        Assert.Equal(retained, output.ToArray());

        string path = InFolder("stored.docx");
        await session.SaveAsync(path);
        var fresh = session.PreflightSave(Format.Docx);
        Assert.Equal(approval.Revision, fresh.Revision);
        Assert.Equal(SavePreflightState.PreservesSource, fresh.State);
        Assert.True(fresh.IsExactCopy);
        await AssertRevisionConflict(() => session.SaveCopyWithPreflightAsync(output, approval, allowLoss: true));
        Assert.Equal(3, output.Position);
        Assert.Equal(retained, output.ToArray());

        using var exact = new MemoryStream();
        await session.SaveCopyWithPreflightAsync(exact, fresh);
        Assert.Equal(await File.ReadAllBytesAsync(path), exact.ToArray());
    }

    [Fact]
    public async Task ApprovalCannotBeUsedByAnIndependentSessionWithTheSameDocumentIdAndRevision()
    {
        var document = Text("First session");
        var other = document with { Paragraphs = [TextParagraph.Create("Different snapshot")] };
        await using var first = WordSdk.FromDocument(document);
        await using var second = WordSdk.FromDocument(other);
        var plan = first.PreflightSave(Format.Docx);
        Assert.Equal(first.DocumentId, second.DocumentId);
        Assert.Equal(plan.Revision, second.GetSnapshot().Revision);
        Assert.Equal(plan.State, second.PreflightSave(Format.Docx).State);

        using var output = new MemoryStream();
        await AssertRevisionConflict(() => second.SaveCopyWithPreflightAsync(output, plan));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task PasswordIntentIsBoundToApprovalAndRetainedForFreshCopy()
    {
        const string password = "Preflight-proof-2026!";
        await using var session = WordSdk.FromDocument(Text("Private text"));
        var plain = session.PreflightSave(Format.Docx);
        var encrypted = session.PreflightSave(Format.Docx, protectWithPassword: true);
        Assert.False(plain.PasswordRequested);
        Assert.True(encrypted.PasswordRequested);
        Assert.Equal(SavePreflightState.Ready, encrypted.State);

        using var output = new MemoryStream();
        await AssertRevisionConflict(() => session.SaveProtectedCopyWithPreflightAsync(output, plain, password));
        await AssertRevisionConflict(() => session.SaveCopyWithPreflightAsync(output, encrypted));
        Assert.Equal(0, output.Length);

        await session.SaveProtectedCopyWithPreflightAsync(output, encrypted, password);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenProtectedAsync(output, new("private.docx"), password);
        Assert.True(reopened.IsPasswordProtected);
        Assert.Equal("Private text", WordSdk.GetDocument(reopened).Paragraphs.Single().Text);
        var removePassword = reopened.PreflightSave(Format.Works);
        Assert.Equal(SavePreflightState.RequiresConfirmation, removePassword.State);
        Assert.Contains(removePassword.Notices, notice => notice.Code == "OFFICE-ENCRYPTION-REMOVED");
        using var clear = new MemoryStream();
        var blocked = await Assert.ThrowsAsync<WorksSdkException>(() => reopened.SaveCopyWithPreflightAsync(clear, removePassword));
        Assert.Equal("EXPORT_LOSS_BLOCKED", blocked.Diagnostic.Code);
        Assert.Equal(0, clear.Length);

        await reopened.SaveCopyWithPreflightAsync(clear, removePassword, allowLoss: true);
        clear.Position = 0;
        await using var converted = await WordSdk.OpenAsync(clear, new("copy.jwork"));
        Assert.False(converted.IsPasswordProtected);
        Assert.Equal("Private text", WordSdk.GetDocument(converted).Paragraphs.Single().Text);
        Assert.True(reopened.IsPasswordProtected);
    }

    [Fact]
    public async Task StaleProtectedSaveLeavesPlaintextRecoveryUntilAConfirmedCommit()
    {
        const string password = "Protected-commit-2026!";
        string target = InFolder("private.docx"), recovery = InFolder("plain-journal.json");
        byte[] journal = "prior plaintext recovery"u8.ToArray();
        await using var session = WordSdk.FromDocument(Text("Before protection"));
        await session.SaveAsync(target);
        byte[] original = await File.ReadAllBytesAsync(target);
        await File.WriteAllBytesAsync(recovery, journal);

        var options = new SaveOptions { Preflight = session.PreflightSave(target, protectWithPassword: true),
            PlaintextRecoveryPath = recovery };
        Edit(session, "After protection");
        await AssertRevisionConflict(() => session.SaveProtectedAsync(target, password, options));
        Assert.Equal(original, await File.ReadAllBytesAsync(target));
        Assert.Equal(journal, await File.ReadAllBytesAsync(recovery));

        var fresh = session.PreflightSave(target, protectWithPassword: true);
        await session.SaveProtectedAsync(target, password, options with { Preflight = fresh });
        Assert.False(File.Exists(recovery));
        await using var reopened = await WordSdk.OpenProtectedAsync(target, password);
        Assert.True(reopened.IsPasswordProtected);
        Assert.Equal("After protection", WordSdk.GetDocument(reopened).Paragraphs.Single().Text);
    }

    [Fact]
    public async Task ReplacingTheSourcePasswordInvalidatesEarlierApprovalAtTheSameRevision()
    {
        const string previousPassword = "Previous test password";
        const string currentPassword = "Current test password";
        string target = InFolder("source.docx");
        await using var session = WordSdk.FromDocument(Text("Protected source"));
        await session.SaveProtectedAsync(target, previousPassword);
        var earlier = session.PreflightSave(Format.Docx);
        Assert.True(earlier.IsExactCopy);

        await session.SaveProtectedAsync(target, currentPassword);
        var current = session.PreflightSave(Format.Docx);
        Assert.Equal(earlier.Revision, current.Revision);
        Assert.Equal(earlier.State, current.State);
        Assert.True(current.IsExactCopy);

        using var output = new MemoryStream();
        await AssertRevisionConflict(() => session.SaveCopyWithPreflightAsync(output, earlier));
        Assert.Equal(0, output.Length);

        await session.SaveCopyWithPreflightAsync(output, current);
        Assert.Equal(await File.ReadAllBytesAsync(target), output.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedProtectedStagingLeavesTheExistingPlaintextRecovery(bool targetIsDirectory)
    {
        string target = InFolder(targetIsDirectory ? "existing-folder.docx" : "missing-directory/private.docx");
        string recovery = InFolder("plain-journal.json");
        var directory = targetIsDirectory ? Directory.CreateDirectory(target) : null;
        try
        {
            byte[] journal = "retained recovery"u8.ToArray();
            await File.WriteAllBytesAsync(recovery, journal);
            await using var session = WordSdk.FromDocument(Text("Unsaved protected content"));
            var plan = session.PreflightSave(target, protectWithPassword: true);
            Assert.Equal(SavePreflightState.Ready, plan.State);

            await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveProtectedAsync(target, "Preflight-staging-proof!",
                new SaveOptions { Preflight = plan, PlaintextRecoveryPath = recovery }));

            Assert.Equal(journal, await File.ReadAllBytesAsync(recovery));
            Assert.False(File.Exists(target));
            Assert.Equal(targetIsDirectory, Directory.Exists(target));
            Assert.False(session.IsPasswordProtected);
        }
        finally { directory?.Delete(); }
    }

    private static async Task AssertRevisionConflict(Func<Task> attempt)
    {
        var error = await Assert.ThrowsAsync<WorksSdkException>(attempt);
        Assert.Equal("REVISION_CONFLICT", error.Diagnostic.Code);
    }

    private static void Edit(WorksSession session, string value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "preflight-test",
            [new ReplaceParagraphs([TextParagraph.Create(value)])]));

    private static TextDocument Text(string value) => new(Guid.NewGuid(), [TextParagraph.Create(value)], new PageSetup());
    private string InFolder(string file) => Path.Combine(_folder.FullName, file);

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles()) file.Delete();
        _folder.Delete();
    }
}
