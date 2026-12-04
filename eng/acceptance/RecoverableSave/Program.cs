using System.Diagnostics;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

if (args is ["--child", var directory, var phase])
{
    await WriteUntilInterrupted(directory, phase);
    return;
}
if (args.Length is < 1 or > 2)
    throw new ArgumentException("Supply a fixture directory and optionally --require-native.");
if (args.Contains("--require-native") && RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Expected a Native AOT save consumer.");

string root = Path.GetFullPath(args[0]);
Directory.CreateDirectory(root);
string target = Path.Combine(root, "working.docx");
string incoming = Path.Combine(root, "incoming.docx");
string journal = Path.Combine(root, "pending.recovery.json");
string initial = "Original report. This revision must survive an interrupted write.";
string next = "Revised report. This is the complete replacement.";
await DocumentStore.SaveAsync(CreateDocument(initial), target);
await DocumentStore.SaveAsync(CreateDocument(next), incoming);
string baseline = DocumentStore.Digest(await File.ReadAllBytesAsync(target));

await Interrupt("partial");
await CheckOriginal();
await Interrupt("verified");
await CheckOriginal();

await Interrupt("first-save-blocked");
var first = await WorksSdk.RecoverSaveAsync(Path.Combine(root, "first-save.recovery.json"));
await using (var session = first.Session)
{
    Require(!first.DestinationCommitted && session.IsDirty && Body(session.GetSnapshot().Document) == next,
        "A failed first save could not recover the complete working document.");
}
Require(File.ReadAllText(Path.Combine(root, "first-save.docx", "sentinel.txt")) == "existing directory",
    "A failed first save overwrote an existing directory.");

await Interrupt("committed");
var saved = await WorksSdk.RecoverSaveAsync(journal);
await using (var session = saved.Session)
{
    Require(saved.DestinationCommitted && !session.IsDirty && Body(session.GetSnapshot().Document) == next,
        "The verified saved file was returned as an unsaved copy.");
}

await File.WriteAllBytesAsync(target, "Unrelated external revision"u8.ToArray());
var recovered = await WorksSdk.RecoverSaveAsync(journal);
await using (var session = recovered.Session)
{
    Require(!recovered.DestinationCommitted && session.IsDirty && Body(session.GetSnapshot().Document) == next,
        "A changed destination prevented recovery of the verified working snapshot.");
}
Console.WriteLine("Verified save recovery across termination during writing, after validation, after a blocked first save, and after commit.");

async Task CheckOriginal()
{
    Require(DocumentStore.Digest(await File.ReadAllBytesAsync(target)) == baseline, "An interrupted save changed the original bytes.");
    var existing = await DocumentStore.OpenAsync(target);
    Require(Body(existing.Snapshot.Document) == initial, "The untouched Office file could not be reopened.");
}

async Task Interrupt(string phase)
{
    var entry = Environment.ProcessPath ?? throw new InvalidOperationException("The test needs an executable app host.");
    Require(!string.Equals(Path.GetFileNameWithoutExtension(entry), "dotnet", StringComparison.OrdinalIgnoreCase),
        "Run the test executable directly.");
    string marker = Path.Combine(root, phase + ".ready");
    var previousStages = Directory.EnumerateFiles(root, ".jalium-*.tmp").ToHashSet();
    var start = new ProcessStartInfo(entry) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
    start.ArgumentList.Add("--child");
    start.ArgumentList.Add(root);
    start.ArgumentList.Add(phase);

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the save test process.");
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!File.Exists(marker))
        {
            if (process.HasExited) throw new InvalidOperationException($"The save process exited before the {phase} checkpoint.");
            await Task.Delay(35, deadline.Token);
        }
        Require(!process.HasExited, "The save process ended before termination could be injected.");
        if (phase is "partial" or "verified")
            Require(Directory.EnumerateFiles(root, ".jalium-*.tmp").Any(path => !previousStages.Contains(path)),
                "The interrupted writer never staged a file.");
    }
    finally
    {
        if (!process.HasExited) process.Kill();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(deadline.Token);
    }
}

static async Task WriteUntilInterrupted(string directory, string phase)
{
    string target = Path.Combine(directory, "working.docx");
    string incoming = Path.Combine(directory, "incoming.docx");
    string marker = Path.Combine(directory, phase + ".ready");
    byte[] full = await File.ReadAllBytesAsync(incoming);

    switch (phase)
    {
        case "partial":
            await AtomicFile.WriteAsync(target, overwrite: true, async (stage, token) =>
            {
                await stage.WriteAsync(full.AsMemory(0, full.Length / 2), token);
                await stage.FlushAsync(token);
                await WaitForTermination();
                return true;
            });
            break;
        case "verified":
            await AtomicFile.WriteVerifiedAsync(target, full, overwrite: true, _ => WaitForTermination(), default);
            break;
        case "first-save-blocked":
            string blocked = Path.Combine(directory, "first-save.docx");
            Directory.CreateDirectory(blocked);
            await File.WriteAllTextAsync(Path.Combine(blocked, "sentinel.txt"), "existing directory");
            var firstSave = CreateDocument(Body((await DocumentStore.OpenAsync(incoming)).Snapshot.Document));
            try
            {
                await DocumentStore.SaveFileAsync(firstSave, blocked,
                    new() { RecoveryPath = Path.Combine(directory, "first-save.recovery.json") });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Require(firstSave.IsDirty, "A blocked first save marked an unsaved document as committed.");
                await WaitForTermination();
            }
            break;
        case "committed":
            var original = await DocumentStore.OpenAsync(target);
            var previous = ((TextDocument)original.Snapshot.Document).Paragraphs[0];
            string desired = Body((await DocumentStore.OpenAsync(incoming)).Snapshot.Document);
            original.Execute(EditCommand.Create(original.Snapshot,
                new ReplaceTextRanges([new(previous.Id, 0, previous.Text, desired)], "Fixture", DateTimeOffset.UtcNow)));
            await DocumentStore.SaveFileAsync(original, target, new() { RecoveryPath = Path.Combine(directory, "pending.recovery.json") });
            await WaitForTermination();
            break;
        default:
            throw new ArgumentOutOfRangeException(nameof(phase));
    }

    async Task WaitForTermination()
    {
        await File.WriteAllTextAsync(marker, phase);
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }
}

static DocumentSession CreateDocument(string content) =>
    DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [TextParagraph.Create(content)], new()));
static string Body(OfficeDocument document) => ((TextDocument)document).Paragraphs.Single().Text;
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
