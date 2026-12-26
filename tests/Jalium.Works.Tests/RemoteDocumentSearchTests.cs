using System.Net;
using System.Net.Http.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class RemoteDocumentSearchTests
{
    [Fact]
    public async Task SearchAndNavigationUseVersionedTypedLocationsWithoutReplayingSnippets()
    {
        Guid id = Guid.NewGuid(), model = Guid.NewGuid(), sheet = Guid.NewGuid();
        var location = new RemoteSearchLocation(RemoteSearchLocationKind.WorksheetCell, sheet, Row: 7, Column: 2, Start: 5, Length: 7);
        var hit = new RemoteDocumentSearchHit(id, 3, "Budget.xlsx", DocumentKind.Workbook, RemoteSearchField.Content, location,
            "Internal seven-digit balance");
        int requests = 0;
        var handler = new SearchHandler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (++requests == 1)
            {
                Assert.Equal("/v1/documents/search", request.RequestUri?.AbsolutePath);
                var query = await request.Content!.ReadFromJsonAsync<RemoteDocumentSearchQuery>(cancellationToken: token);
                Assert.Equal(new("balance", DocumentKind.Workbook, RemoteSearchField.Content, id, 5), query);
                return Reply(new RemoteDocumentSearchResult([hit], false, false));
            }
            Assert.Equal($"/v1/documents/{id:D}/search/resolve", request.RequestUri?.AbsolutePath);
            Assert.DoesNotContain(hit.Snippet, await request.Content!.ReadAsStringAsync(token));
            var navigation = await request.Content.ReadFromJsonAsync<RemoteSearchNavigationRequest>(cancellationToken: token);
            Assert.Equal(new(3, location), navigation);
            return Reply(new RemoteSearchNavigation(id, 3, model, location));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5184/") };
        var client = new WorksDocumentClient(http);
        var search = await client.SearchAsync(new("balance", DocumentKind.Workbook, RemoteSearchField.Content, id, 5));
        var target = await client.ResolveSearchHitAsync(Assert.Single(search.Hits));
        Assert.Equal(new(id, 3, model, location), target);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("e\u0301")]
    [InlineData("👩🏽‍💻")]
    [InlineData("🇨🇳")]
    [InlineData("𠮷")]
    [InlineData("\r\n")]
    [InlineData("1️⃣")]
    public void IndexMatchResolveAndSnippetKeepWholeTextElements(string cluster)
    {
        string source = "前" + cluster + "后";
        for (int i = 1; i < cluster.Length; i++)
        {
            Assert.Equal(1, RemoteSearchText.PrefixLength(source, i + 1));
            Assert.False(RemoteSearchText.ContainsRange(source, 1, i));
            Assert.False(RemoteSearchText.ContainsRange(source, i + 1, cluster.Length - i));
            Assert.Equal(-1, RemoteSearchText.Find(source, cluster[..i]));
        }
        Assert.Equal(cluster.Length + 1, RemoteSearchText.PrefixLength(source, cluster.Length + 1));
        Assert.True(RemoteSearchText.ContainsRange(source, 1, cluster.Length));
        Assert.Equal(1, RemoteSearchText.Find(source, cluster));
        string context = new('a', 47);
        Assert.Equal($"…{context}预{context}…", RemoteSearchText.Snippet(cluster + context + "预" + context + cluster, cluster.Length + 47, 1));
    }

    [Fact]
    public void QuerySkipsPartialClusterAndRejectsFabricatedOffsets()
    {
        Assert.Equal(3, RemoteSearchText.Find("e\u0301 E", "e"));
        Assert.Equal(6, RemoteSearchText.Find("👩‍💻 👩", "👩"));
        Assert.False(RemoteSearchText.ContainsRange("预算", -1, 2));
        Assert.False(RemoteSearchText.ContainsRange("预算", 1, 0));
        Assert.False(RemoteSearchText.ContainsRange("预算", int.MaxValue, 1));
        Assert.False(RemoteSearchText.ContainsRange("预算", 1, int.MaxValue));
        Assert.Equal("预算 表", RemoteSearchText.Snippet("预\u202E算\n表", 0, 1));
        string oversized = "x" + new string('\u0301', 40_000);
        Assert.Equal(0, RemoteSearchText.PrefixLength(oversized, 32768));
    }

    [Fact]
    public async Task WorksheetRepliesAreOptInAndStayBoundToTheMessageSheetAndCell()
    {
        var author = new WorksheetCommentPerson(Guid.NewGuid(), "余晴");
        var first = new WorksheetCommentMessage(Guid.NewGuid(), author.Id, "预算", Resolved: true);
        var last = new WorksheetCommentMessage(Guid.NewGuid(), author.Id, "👩‍💻预算", ParentId: first.Id);
        var sheet = Worksheet.Create("销售");
        var cell = new CellAddress(17, 4);
        sheet = sheet with { CommentThreads = sheet.CommentThreads.Add(cell, new(first) { Replies = [last] }) };
        var book = new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("预算"), sheet]);
        book = book with { CommentPeople = book.CommentPeople.Add(author.Id, author) };
        var location = new RemoteSearchLocation(RemoteSearchLocationKind.WorksheetComment, last.Id, sheet.Id, 17, 4, 5, 2);
        var hit = new RemoteDocumentSearchHit(Guid.NewGuid(), 12, "合并预算.jwork", DocumentKind.Workbook,
            RemoteSearchField.Comment, location, "not used to resolve a message");
        var navigation = new RemoteSearchNavigation(hit.DocumentId, hit.Revision, book.Id, location);
        var query = new RemoteDocumentSearchQuery("预算", Field: RemoteSearchField.Comment) { IncludeWorksheetComments = true };
        int calls = 0;
        using var http = new HttpClient(new SearchHandler(async (request, token) =>
        {
            if (++calls == 1)
            {
                Assert.Equal(query, await request.Content!.ReadFromJsonAsync<RemoteDocumentSearchQuery>(cancellationToken: token));
                return Reply(new RemoteDocumentSearchResult([hit], false, false));
            }
            Assert.Equal(new RemoteSearchNavigationRequest(12, location),
                await request.Content!.ReadFromJsonAsync<RemoteSearchNavigationRequest>(cancellationToken: token));
            return Reply(navigation);
        })) { BaseAddress = new Uri("http://127.0.0.1:5184/") };
        var client = new WorksDocumentClient(http);
        var resolved = await client.ResolveSearchHitAsync(Assert.Single((await client.SearchAsync(query)).Hits));
        Assert.Equal(navigation, resolved);
        Assert.Equal(new RemoteSearchComment(first.Id, last.Id, first.Id, "余晴", true, "预算"), resolved.ResolveComment(book));
        Assert.Equal(new RemoteCellPresence(sheet.Id, 17, 4, 17, 4, 17, 4), resolved.ToEditorLocation());
        Assert.Null(resolved.ResolveComment(book with { Id = Guid.NewGuid() }));
        foreach (var invalid in new[] { location with { TargetId = Guid.NewGuid() }, location with { Row = 16 },
            location with { ContainerId = book.Sheets[0].Id }, location with { Start = 0, Length = 2 },
            location with { Column = CellAddress.ColumnCount }, location with { Kind = RemoteSearchLocationKind.WorksheetNote } })
            Assert.Null((resolved with { Location = invalid }).ResolveComment(book));
    }

    [Theory]
    [InlineData(DocumentKind.Text)]
    [InlineData(DocumentKind.Presentation)]
    public void SameWordInMultipleRepliesSelectsOnlyTheResolvedThreadAndMessage(DocumentKind kind)
    {
        var session = DocumentSession.Create(kind);
        Guid thread = Guid.NewGuid(), first = Guid.NewGuid(), reply = Guid.NewGuid();
        RemoteSearchLocationKind story;
        if (session.Snapshot.Document is TextDocument text)
        {
            story = RemoteSearchLocationKind.TextComment;
            session.Execute(new AddTextComment(thread, text.Paragraphs[0].Id, 0, 0, new(first, "许岚", "预算")));
            session.Execute(new ReplyToTextComment(thread, new(reply, "余晴", "复核预算")));
        }
        else
        {
            story = RemoteSearchLocationKind.SlideComment;
            var deck = Assert.IsType<PresentationDocument>(session.Snapshot.Document);
            session.Execute(new AddSlideComment(thread, deck.Slides[0].Id, null, new(first, "许岚", "预算")));
            session.Execute(new ReplyToSlideComment(thread, new(reply, "余晴", "复核预算")));
        }
        var doc = session.Snapshot.Document;
        var location = new RemoteSearchLocation(story, reply, thread, Start: 2, Length: 2);
        var nav = new RemoteSearchNavigation(Guid.NewGuid(), 42, doc.Id, location);
        Assert.Equal(new RemoteSearchComment(thread, reply, first, "余晴", false, "预算"), nav.ResolveComment(doc));
        Assert.Null((nav with { Location = location with { ContainerId = Guid.NewGuid() } }).ResolveComment(doc));
        Assert.Null((nav with { Location = location with { Row = 0 } }).ResolveComment(doc));
        Assert.Null((nav with { Location = location with { Length = 3 } }).ResolveComment(doc));
    }

    [Fact]
    public async Task PdfPageTextRequiresTheSelectedModelAndOneBasedPage()
    {
        var model = Guid.NewGuid();
        var location = new RemoteSearchLocation(RemoteSearchLocationKind.PdfPageText, model, Start: 9, Length: 2) { PageNumber = 4 };
        var result = new RemoteSearchNavigation(Guid.NewGuid(), 8, model, location);
        var query = new RemoteDocumentSearchQuery("预算", DocumentKind.Pdf) { IncludePdfText = true };
        using var http = new HttpClient(new SearchHandler(async (request, token) =>
        {
            Assert.Equal(query, await request.Content!.ReadFromJsonAsync<RemoteDocumentSearchQuery>(cancellationToken: token));
            return Reply(new RemoteDocumentSearchResult([new(result.DocumentId, 8, "预算.pdf", DocumentKind.Pdf,
                RemoteSearchField.Content, location, "年度预算")], false, false));
        })) { BaseAddress = new Uri("http://127.0.0.1:5184/") };
        Assert.Equal(location, Assert.Single((await new WorksDocumentClient(http).SearchAsync(query)).Hits).Location);
        Assert.Equal(new RemotePagePresence(4), result.ToEditorLocation());
        Assert.Null((result with { ModelId = Guid.NewGuid() }).ToEditorLocation());
        foreach (var invalid in new[] { location with { PageNumber = null }, location with { PageNumber = 0 },
            location with { Row = 4 }, location with { ContainerId = Guid.NewGuid() }, location with { Length = 129 },
            location with { Kind = RemoteSearchLocationKind.Paragraph }, location with { Start = int.MaxValue } })
            Assert.Null((result with { Location = invalid }).ToEditorLocation());
    }

    [Fact]
    public async Task PdfAnnotationsAreIndependentOfThePageTextProjection()
    {
        var location = new RemoteSearchLocation(RemoteSearchLocationKind.PdfAnnotation, Guid.NewGuid(), Guid.NewGuid(),
            Start: 0, Length: 2) { PageNumber = 5 };
        var result = new RemoteSearchNavigation(Guid.NewGuid(), 9, Guid.NewGuid(), location);
        var query = new RemoteDocumentSearchQuery("预算", DocumentKind.Pdf, RemoteSearchField.Comment) { IncludePdfAnnotations = true };
        using var http = new HttpClient(new SearchHandler(async (request, token) =>
        {
            Assert.Equal(query, await request.Content!.ReadFromJsonAsync<RemoteDocumentSearchQuery>(cancellationToken: token));
            return Reply(new RemoteDocumentSearchResult([new(result.DocumentId, 9, "核对.pdf", DocumentKind.Pdf,
                RemoteSearchField.Comment, location, "预算已确认")], false, false));
        })) { BaseAddress = new Uri("http://127.0.0.1:5184/") };
        Assert.Equal(location, Assert.Single((await new WorksDocumentClient(http).SearchAsync(query)).Hits).Location);
        Assert.Equal(new RemotePagePresence(5), result.ToEditorLocation());
        foreach (var invalid in new[] { location with { PageNumber = 0 }, location with { ContainerId = null },
            location with { ContainerId = Guid.Empty }, location with { Row = 1 }, location with { Column = 1 },
            location with { Length = 129 }, location with { Start = int.MaxValue } })
            Assert.Null((result with { Location = invalid }).ToEditorLocation());
    }

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class SearchHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
