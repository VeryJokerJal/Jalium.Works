using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class ResumableUploadProof
{
    private const string Name = "Resumable project.docx";
    private const string CheckpointFile = "restart-upload.txt";
    private const int MiB = 1024 * 1024;

    internal static async Task PauseAsync(HttpClient ownerHttp, string folder)
    {
        string source = Path.Combine(folder, Name);
        await CreateSourceAsync(source);
        var account = await AccountAsync(ownerHttp);
        var plan = new RemoteBeginDocumentUpload(Guid.NewGuid(), await WorksDocumentClient.InspectUploadFileAsync(source), account);
        var owner = new WorksDocumentClient(ownerHttp);
        var initial = await owner.BeginUploadAsync(plan);
        Require(initial.ConfirmedBytes == 0 && plan.Source.Bytes > initial.ChunkBytes * 2L, "The fixture must span multiple upload chunks.");

        using var wire = new UploadWire(ownerHttp, loseCompletion: false);
        await Interrupted(() => new WorksDocumentClient(wire.Client).UploadFileAsync(source, plan));
        var pending = await owner.BeginUploadAsync(plan);
        Require(pending.Id == initial.Id && pending.ConfirmedBytes == initial.ChunkBytes &&
            wire.Chunks.SequenceEqual([(0L, initial.ChunkBytes)]), "The service did not retain exactly the acknowledged first chunk.");
        Require(!(await new WorksFileSpaceClient(ownerHttp).GetAsync()).Files.Any(file => file.DocumentId == pending.Id),
            "The incomplete upload appeared in file space.");

        var expiring = await owner.BeginUploadAsync(plan with { Key = Guid.NewGuid() });
        await owner.UploadChunkAsync(expiring.Id, 0, new byte[1024]);
        await File.WriteAllLinesAsync(Path.Combine(folder, CheckpointFile),
            [plan.Key.ToString("D"), pending.Id.ToString("N"), pending.ConfirmedBytes.ToString(CultureInfo.InvariantCulture), expiring.Id.ToString("N")]);
        Console.WriteLine($"Interrupted a {plan.Source.Bytes:N0}-byte DOCX after the service confirmed {pending.ConfirmedBytes:N0} bytes.");
    }

    internal static async Task AddCrashTailAsync(string folder)
    {
        var checkpoint = await ReadCheckpoint(folder);
        string staging = Path.Combine(folder, "data", "document-uploads");
        await using (var part = new FileStream(Path.Combine(staging, checkpoint.Id.ToString("N") + ".part"), FileMode.Append))
        {
            Require(part.Length == checkpoint.Confirmed, "The staged file length disagrees with its acknowledgment.");
            await part.WriteAsync(new byte[23_351]);
        }

        string expiring = Path.Combine(staging, checkpoint.Expiring.ToString("N") + ".json");
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(expiring))!.AsObject();
        entry["expiresAt"] = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(expiring, entry.ToJsonString());
    }

    internal static async Task ResumeAsync(HttpClient ownerHttp, HttpClient memberHttp, HttpClient foreignHttp, HttpClient anonymousHttp, string folder)
    {
        var checkpoint = await ReadCheckpoint(folder);
        string source = Path.Combine(folder, Name);
        var account = await AccountAsync(ownerHttp);
        var plan = new RemoteBeginDocumentUpload(checkpoint.Key, await WorksDocumentClient.InspectUploadFileAsync(source), account);
        var owner = new WorksDocumentClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        var foreign = new WorksDocumentClient(foreignHttp);

        var pending = await owner.BeginUploadAsync(plan);
        Require(pending.Id == checkpoint.Id && pending.ConfirmedBytes == checkpoint.Confirmed, "The server lost the acknowledged offset on restart.");
        await Denied("AUTH_REQUIRED", () => new WorksDocumentClient(anonymousHttp).BeginUploadAsync(plan));
        await Denied("UPLOAD_ACCOUNT_CHANGED", () => member.BeginUploadAsync(plan));
        await Denied("UPLOAD_ACCOUNT_CHANGED", () => member.CancelUploadAsync(new RemoteCancelDocumentUpload(plan.Key, plan.Account)));
        await Denied("UPLOAD_NOT_FOUND", () => member.UploadChunkAsync(pending.Id, pending.ConfirmedBytes, new byte[1024]));
        await Denied("UPLOAD_NOT_FOUND", () => foreign.CompleteUploadAsync(pending.Id));
        await Denied("UPLOAD_INCOMPLETE", () => owner.CompleteUploadAsync(pending.Id));
        await Denied("IDEMPOTENCY_CONFLICT", () => owner.BeginUploadAsync(plan with { Source = plan.Source with { Name = "Different.docx" } }));
        string changedSource = Path.Combine(folder, "changed-upload.docx");
        await File.WriteAllTextAsync(changedSource, "The original bytes have changed.");
        await Denied("UPLOAD_SOURCE_CHANGED", () => owner.UploadFileAsync(changedSource, plan));
        Require((await owner.BeginUploadAsync(plan)).ConfirmedBytes == checkpoint.Confirmed, "A changed source moved the confirmed offset.");

        byte[] first = new byte[pending.ChunkBytes];
        await using (var file = File.OpenRead(source)) await file.ReadExactlyAsync(first);
        var replay = await owner.UploadChunkAsync(pending.Id, 0, first);
        Require(replay.ConfirmedBytes == pending.ConfirmedBytes, "Replaying the acknowledged chunk changed its offset.");
        first[0] ^= 1;
        await Denied("UPLOAD_CHUNK_CONFLICT", () => owner.UploadChunkAsync(pending.Id, 0, first));
        await Denied("UPLOAD_OFFSET_MISMATCH", () => owner.UploadChunkAsync(pending.Id, pending.ConfirmedBytes + 1, new byte[1024]));
        using (var badDigest = new HttpRequestMessage(HttpMethod.Put, FormattableString.Invariant($"v1/documents/uploads/{pending.Id:D}/chunks/{pending.ConfirmedBytes}"))
        {
            Content = new ByteArrayContent(new byte[1024])
        })
        {
            badDigest.Headers.Add("X-Works-Chunk-Sha256", new string('0', 64));
            using var rejected = await ownerHttp.SendAsync(badDigest);
            Require(rejected.StatusCode == HttpStatusCode.UnprocessableEntity &&
                (await rejected.Content.ReadAsStringAsync()).Contains("UPLOAD_CHUNK_INTEGRITY", StringComparison.Ordinal),
                "A damaged chunk was acknowledged.");
        }

        using var wire = new UploadWire(ownerHttp, loseCompletion: true);
        await Interrupted(() => new WorksDocumentClient(wire.Client).UploadFileAsync(source, plan));
        Require(wire.Chunks.Count > 1 && wire.Chunks[0].Offset == checkpoint.Confirmed &&
            wire.Chunks.Sum(chunk => (long)chunk.Length) == plan.Source.Bytes - checkpoint.Confirmed &&
            wire.Chunks.All(chunk => chunk.Offset >= checkpoint.Confirmed), "Resuming retransmitted an acknowledged range or omitted a missing range.");

        string movedSource = source + ".moved";
        File.Move(source, movedSource);
        WorksFileUploadResult result;
        try { result = await owner.UploadFileAsync(source, plan); }
        finally { File.Move(movedSource, source); }
        Require(result.ReusedBytes == plan.Source.Bytes && result.Document.Id == checkpoint.Id &&
            result.Document.CurrentVersion is { Revision: 0 } version && version.Sha256 == plan.Source.Sha256 &&
            version.SourceFile == plan.Source.SourceFile, "Replaying a lost completion response changed the document or lost metadata.");
        Require((await owner.CompleteUploadAsync(checkpoint.Id)).Id == result.Document.Id, "Finalization could not be replayed.");
        Require((await new WorksFileSpaceClient(ownerHttp).GetAsync()).Files.Count(file => file.DocumentId == checkpoint.Id) == 1,
            "Replaying an upload registered more than one document.");
        var audit = await owner.ListAuditAsync(checkpoint.Id);
        Require(audit.Events.Any(entry => entry.Operation == RemoteServiceOperation.AppendDocumentUpload &&
            entry.HttpStatus == 422 && entry.DiagnosticCode == "UPLOAD_CHUNK_INTEGRITY"), "The upload audit did not retain the detected failure.");
        string downloaded = Path.Combine(folder, "verified-upload.docx");
        await owner.DownloadFileAsync(checkpoint.Id, downloaded);
        await using (var read = File.OpenRead(downloaded))
            Require(Convert.ToHexString(await SHA256.HashDataAsync(read)) == plan.Source.Sha256, "The resumed file was not preserved byte for byte.");
        Require(File.GetLastWriteTimeUtc(downloaded) == File.GetLastWriteTimeUtc(source) && new FileInfo(downloaded).IsReadOnly == new FileInfo(source).IsReadOnly,
            "The resumed artifact lost original file time or attributes.");

        await VerifyIntegrityAndQuotaAsync(owner, account, folder);
        Require(!File.Exists(Path.Combine(folder, "data", "document-uploads", checkpoint.Expiring.ToString("N") + ".part")),
            "The expired upload still consumes storage.");
        Console.WriteLine($"Resumed only the missing {plan.Source.Bytes - checkpoint.Confirmed:N0} bytes after restart. Verified digest, time, attributes, lost completion, expiry, access and staging quota.");
    }

    private static async Task VerifyIntegrityAndQuotaAsync(WorksDocumentClient owner, RemoteUploadAccount account, string folder)
    {
        byte[] data = "Synthetic document for checksum verification."u8.ToArray();
        var bad = new RemoteBeginDocumentUpload(Guid.NewGuid(), new("Invalid digest.txt", data.Length, new string('0', 64)), account);
        var corrupt = await owner.BeginUploadAsync(bad);
        await owner.UploadChunkAsync(corrupt.Id, 0, data);
        await Denied("UPLOAD_INTEGRITY", () => owner.CompleteUploadAsync(corrupt.Id));
        await owner.CancelUploadAsync(new RemoteCancelDocumentUpload(bad.Key, account));

        var complete = new RemoteBeginDocumentUpload(Guid.NewGuid(), new("Complete from staging.txt", data.Length,
            Convert.ToHexString(SHA256.HashData(data))), account);
        var staged = await owner.BeginUploadAsync(complete);
        await owner.UploadChunkAsync(staged.Id, 0, data);
        var adopted = await owner.UploadFileAsync(Path.Combine(folder, "missing-source.txt"), complete);
        Require(adopted.Document.Id == staged.Id && adopted.ReusedBytes == data.Length, "Finalization unnecessarily required the original file.");

        var large = new RemoteDocumentUploadSource("Reservation.docx", 96 * MiB, new string('1', 64));
        var one = new RemoteBeginDocumentUpload(Guid.NewGuid(), large, account);
        var two = one with { Key = Guid.NewGuid() };
        var three = one with { Key = Guid.NewGuid() };
        await owner.BeginUploadAsync(one);
        await owner.BeginUploadAsync(two);
        await Denied("UPLOAD_QUOTA", () => owner.BeginUploadAsync(three));
        await owner.CancelUploadAsync(new RemoteCancelDocumentUpload(one.Key, account));
        await owner.BeginUploadAsync(three);
        await owner.CancelUploadAsync(new RemoteCancelDocumentUpload(one.Key, account));
        await owner.CancelUploadAsync(new RemoteCancelDocumentUpload(two.Key, account));
        await owner.CancelUploadAsync(new RemoteCancelDocumentUpload(three.Key, account));
    }

    private static async Task<RemoteUploadAccount> AccountAsync(HttpClient ownerHttp)
    {
        var account = await new WorksFileSpaceClient(ownerHttp).GetAsync();
        return new(account.TenantId, account.SubjectId);
    }

    private static async Task<(Guid Key, Guid Id, long Confirmed, Guid Expiring)> ReadCheckpoint(string folder)
    {
        var lines = await File.ReadAllLinesAsync(Path.Combine(folder, CheckpointFile));
        return (Guid.Parse(lines[0]), Guid.Parse(lines[1]), long.Parse(lines[2], CultureInfo.InvariantCulture), Guid.Parse(lines[3]));
    }

    private static async Task CreateSourceAsync(string path)
    {
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            await AddXml("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Default Extension="bin" ContentType="application/octet-stream"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);
            await AddXml("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);
            await AddXml("word/document.xml", """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>Resumable project fixture.</w:t></w:r></w:p><w:sectPr/></w:body>
                </w:document>
                """);
            await using var payload = archive.CreateEntry("customData/fixture.bin", CompressionLevel.NoCompression).Open();
            byte[] block = new byte[MiB];
            for (int i = 0; i < 9; i++)
            {
                RandomNumberGenerator.Fill(block);
                await payload.WriteAsync(block);
            }

            async Task AddXml(string name, string text)
            {
                await using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.Fastest).Open());
                await writer.WriteAsync(text);
            }
        }
        File.SetLastWriteTimeUtc(path, new DateTime(2021, 7, 6, 15, 14, 0, DateTimeKind.Utc));
        new FileInfo(path).IsReadOnly = true;
    }

    private static async Task Interrupted(Func<Task> operation)
    {
        try { await operation(); }
        catch (HttpRequestException error) when (error.Message == UploadWire.LostReply) { return; }
        throw new InvalidOperationException("The simulated connection loss did not interrupt the upload.");
    }

    private sealed class UploadWire : DelegatingHandler
    {
        internal const string LostReply = "Synthetic loss of an acknowledged upload response.";
        private readonly bool _loseCompletion;
        private bool _lost;
        internal HttpClient Client { get; }
        internal List<(long Offset, int Length)> Chunks { get; } = [];

        internal UploadWire(HttpClient template, bool loseCompletion)
            : base(new HttpClientHandler { AllowAutoRedirect = false })
        {
            _loseCompletion = loseCompletion;
            Client = new(this, disposeHandler: false) { BaseAddress = template.BaseAddress };
            Client.DefaultRequestHeaders.Authorization = template.DefaultRequestHeaders.Authorization;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool chunk = request.Method == HttpMethod.Put;
            if (chunk)
                Chunks.Add((long.Parse(request.RequestUri!.Segments[^1], CultureInfo.InvariantCulture), checked((int)request.Content!.Headers.ContentLength!.Value)));
            var result = await base.SendAsync(request, token);
            bool completion = request.RequestUri!.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal);
            if (!_lost && result.IsSuccessStatusCode && (_loseCompletion ? completion : chunk))
            {
                _lost = true;
                result.Dispose();
                throw new HttpRequestException(LostReply);
            }
            return result;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Client.Dispose();
            base.Dispose(disposing);
        }
    }
}
