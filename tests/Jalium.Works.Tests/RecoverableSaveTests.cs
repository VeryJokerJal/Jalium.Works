using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class RecoverableSaveTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-save-recovery-");

    [Fact]
    public async Task AFailedStageOrMismatchedDigestLeavesTheOriginalUntouched()
    {
        string path = InFolder("original.bin");
        byte[] original = "verified original"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync<int>(path, true, async (output, token) =>
        {
            await output.WriteAsync("incomplete"u8.ToArray(), token);
            throw new IOException("Injected write failure");
        }));
        byte[] expected = "verified new bytes"u8.ToArray();
        await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteCheckedAsync(path, true, async (output, token) =>
        {
            await output.WriteAsync("incorrect stage!!!"u8.ToArray(), token);
            return expected.Length;
        }, (staged, length, token) => AtomicFile.VerifyContentAsync(staged, length, DocumentStore.Digest(expected), token), default));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));
    }

    [Fact]
    public async Task CancellationAfterVerificationDoesNotPublishTheStage()
    {
        string path = InFolder("cancel.bin");
        byte[] original = "existing revision"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFile.WriteVerifiedAsync(path, "new revision"u8.ToArray(),
            overwrite: true, token =>
            {
                cancel.Cancel();
                return Task.CompletedTask;
            }, cancel.Token));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));
    }

    [Fact]
    public async Task ConcurrentPublishersCommitOnlyTheWinningBytesWithoutLeavingStages()
    {
        string path = InFolder("并发发布.bin");
        byte[][] contents = ["first complete version"u8.ToArray(), "second complete version"u8.ToArray()];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int count = 0;

        async Task<bool> PublishAsync(byte[] content)
        {
            try
            {
                await AtomicFile.WriteVerifiedAsync(path, content, overwrite: false, token =>
                {
                    if (Interlocked.Increment(ref count) == contents.Length) ready.SetResult();
                    return ready.Task.WaitAsync(token);
                }, deadline.Token);
                return true;
            }
            catch (IOException) { return false; }
        }

        bool[] committed = await Task.WhenAll(contents.Select(PublishAsync));
        Assert.Single(committed, value => value);
        Assert.Equal(contents[Array.IndexOf(committed, true)], await File.ReadAllBytesAsync(path));
        Assert.Equal(path, Assert.Single(_folder.EnumerateFiles()).FullName);
    }

    [Fact]
    public async Task WindowsRenameRetriesAndChecksTheDestinationAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = InFolder("locked.bin");
        await File.WriteAllTextAsync(path, "old bytes");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var saving = AtomicFile.WriteVerifiedAsync(path, "committed bytes"u8.ToArray(), overwrite: true, _ =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                locked.Dispose();
                retry.TrySetResult();
            }
            return Task.CompletedTask;
        }, deadline.Token);
        await saving;
        Assert.True(retry.Task.IsCompletedSuccessfully);
        Assert.Equal("committed bytes", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task SuccessfulSaveRecoversAsAFileAndAnExternalChangePreservesTheWorkingCopy()
    {
        string path = InFolder("report.docx");
        string recovery = InFolder("recovery.json");
        var document = TextDocumentWith("Retained working revision");
        var session = DocumentSession.FromDocument(document);
        var receipt = await DocumentStore.SaveFileAsync(session, path, new() { RecoveryPath = recovery });
        Assert.Equal(receipt.Sha256, DocumentStore.Digest(await File.ReadAllBytesAsync(path)));
        var reopened = await WorksSdk.RecoverSaveAsync(recovery);
        await using (var saved = reopened.Session)
        {
            Assert.True(reopened.DestinationCommitted);
            Assert.False(saved.IsDirty);
            Assert.Equal("Retained working revision", Text(saved.GetSnapshot().Document));
        }

        var different = DocumentSession.FromDocument(TextDocumentWith("External replacement"));
        await DocumentStore.SaveAsync(different, path, new(Overwrite: true));
        var fallback = await WorksSdk.RecoverSaveAsync(recovery);
        await using (var working = fallback.Session)
        {
            Assert.False(fallback.DestinationCommitted);
            Assert.True(working.IsDirty);
            Assert.Equal("Retained working revision", Text(working.GetSnapshot().Document));
        }
        Assert.Equal("External replacement", Text((await DocumentStore.OpenAsync(path)).Snapshot.Document));
    }

    [Fact]
    public async Task AnUnavailableRecoveryPathDoesNotOverwriteTheDestination()
    {
        string path = InFolder("original.jwork");
        var original = DocumentSession.FromDocument(TextDocumentWith("Original text"));
        await DocumentStore.SaveAsync(original, path);
        byte[] before = await File.ReadAllBytesAsync(path);
        await using var editing = WorksSdk.FromDocument(TextDocumentWith("Another working file"));
        string unavailable = Path.Combine(InFolder("nonexistent"), "journal.json");
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => editing.SaveAsync(path,
            new(Overwrite: true) { RecoveryPath = unavailable }));
        Assert.Equal("SAVE_RECOVERY_UNAVAILABLE", error.Diagnostic.Code);
        Assert.True(editing.IsDirty);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task PasswordProtectedSaveNeverWritesAPlaintextRecoveryFile()
    {
        string path = InFolder("protected.docx");
        string recovery = InFolder("protected.recovery.json");
        var editing = DocumentSession.FromDocument(TextDocumentWith("Private working revision"));
        await DocumentStore.SaveProtectedFileAsync(editing, path, "Recoverable-save-acceptance",
            new() { RecoveryPath = recovery });
        Assert.False(File.Exists(recovery));
        var opened = await DocumentStore.OpenProtectedAsync(path, "Recoverable-save-acceptance");
        Assert.Equal("Private working revision", Text(opened.Snapshot.Document));
    }

    private string InFolder(string file) => Path.Combine(_folder.FullName, file);
    private static TextDocument TextDocumentWith(string value) => new(Guid.NewGuid(), [TextParagraph.Create(value)], new());
    private static string Text(OfficeDocument model) => ((TextDocument)model).Paragraphs.Single().Text;

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles()) file.Delete();
        _folder.Delete();
    }
}
