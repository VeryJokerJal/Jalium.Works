using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class RemoteDocumentClientTests
{
    [Fact]
    public async Task RemoteClientBorrowsUploadAndPreservesTypedCommandsOnTheWire()
    {
        var documentId = Guid.NewGuid();
        var sheetId = Guid.NewGuid();
        var documentVersion = new RemoteDocumentVersion(0, "report.xlsx", Guid.NewGuid(), DateTimeOffset.UtcNow,
            Guid.NewGuid(), new string('0', 64), 3, EngineFormat.Xlsx);
        var key = Guid.NewGuid();
        var cells = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new CellAddress(1, 0), new Cell("42"));
        var handler = new TestHandler(async (message, token) =>
        {
            if (message.RequestUri?.AbsolutePath == "/v1/documents")
            {
                Assert.Equal(new byte[] { 1, 2, 3 }, await message.Content!.ReadAsByteArrayAsync(token));
                Assert.Equal(key.ToString("D"), Assert.Single(message.Headers.GetValues("Idempotency-Key")));
                Assert.Equal("report.xlsx", Assert.Single(message.Headers.GetValues("X-Works-Filename")));
                return Reply(HttpStatusCode.Created, new RemoteDocument(documentId, "report.xlsx", DocumentKind.Workbook,
                    RemoteDocumentRole.Owner, documentVersion, []));
            }
            Assert.Equal($"/v1/documents/{documentId:D}/commands", message.RequestUri?.AbsolutePath);
            var change = await message.Content!.ReadFromJsonAsync<RemoteApplyRequest>(cancellationToken: token);
            Assert.NotNull(change);
            var typed = Assert.IsType<SetCells>(Assert.Single(change.Edits));
            Assert.Equal(sheetId, typed.SheetId);
            Assert.Equal("42", typed.Values[new CellAddress(1, 0)]?.Input);
            return Reply(HttpStatusCode.OK, documentVersion with { Revision = change.BaseRevision + 1 });
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5184/") };
        var client = new WorksDocumentClient(http);
        using var upload = new MemoryStream([1, 2, 3]);
        var imported = await client.ImportAsync(upload, "report.xlsx", key);
        Assert.True(upload.CanRead);
        Assert.Equal(documentId, imported.Id);
        var edited = await client.ApplyCommandsAsync(documentId, new RemoteApplyRequest(imported.CurrentVersion.Revision,
            Guid.NewGuid(), [new SetCells(sheetId, cells)]));
        Assert.Equal(1, edited.Revision);
    }

    private static HttpResponseMessage Reply<T>(HttpStatusCode status, T value)
        => new(status) { Content = JsonContent.Create(value) };

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
