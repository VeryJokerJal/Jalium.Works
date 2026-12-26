using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class DocumentExcerptTests
{
    private static RemoteDocumentSearchHit Hit() => new(Guid.NewGuid(), 13, "预算.xlsx", DocumentKind.Workbook,
        RemoteSearchField.Content, new(RemoteSearchLocationKind.WorksheetCell, Guid.NewGuid(), Row: 0, Column: 1,
            Start: 2, Length: 2), "Cached document message");

    [Fact]
    public async Task RequestCarriesReferencesOnlyAndResponseKeepsTheSelectionOrder()
    {
        var a = Hit();
        var b = Hit();
        using var http = Client(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/documents/search/excerpts", request.RequestUri!.AbsolutePath);
            var json = await request.Content!.ReadAsStringAsync(token);
            Assert.DoesNotContain("Cached document message", json);
            Assert.DoesNotContain(".xlsx", json);
            using var body = JsonDocument.Parse(json);
            Assert.Equal("预算", body.RootElement.GetProperty("text").GetString());
            var sources = body.RootElement.GetProperty("sources");
            Assert.Equal(b.DocumentId, sources[0].GetProperty("documentId").GetGuid());
            Assert.Equal(a.DocumentId, sources[1].GetProperty("documentId").GetGuid());
            return new RemoteDocumentExcerpts([new(b with { Snippet = "度预算" }, 1, true),
                new(a with { Snippet = "年度预算" }, 0, false)]);
        });
        var result = await new WorksDocumentClient(http).ReadExcerptsAsync(" 预算 ", [b, a]);
        Assert.Equal(1, result.Items[0].MatchStart);
        Assert.True(result.Items[0].Continues);
        Assert.Equal("年度预算", result.Items[1].Text);
        Assert.Equal(a.Location, result.Items[1].Source.Location);
    }

    [Fact]
    public async Task NoRequestForAnEmptyDuplicateOrOverBudgetSelection()
    {
        var hit = Hit();
        using var http = Client((_, _) => throw new InvalidOperationException("Unexpected network request."));
        var sdk = new WorksDocumentClient(http);
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.ReadExcerptsAsync("预算", []));
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.ReadExcerptsAsync("预算", [hit, hit]));
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.ReadExcerptsAsync("预算", [hit with { Field = RemoteSearchField.Metadata }]));
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.ReadExcerptsAsync("预算", Enumerable.Range(0, 9).Select(_ => Hit())));
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.ReadExcerptsAsync("预\u202e", [hit]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sdk.ReadExcerptsAsync("预算", [hit], new(true)));
    }

    [Fact]
    public async Task MismatchedOrAdditionalTextIsRejectedBeforeTheCallerReceivesAnySources()
    {
        var selected = Hit();
        var source = selected with { Snippet = "年度预算" };
        var valid = new RemoteDocumentExcerpt(source, 0, false);
        foreach (var invalid in new RemoteDocumentExcerpts[]
        {
            new([]), new([valid, valid]), new([valid with { SourceStart = 1 }]),
            new([valid with { Source = source with { Name = "其他.xlsx" } }]),
            new([valid with { Source = source with { DocumentId = Guid.NewGuid() } }]),
            new([valid with { Source = source with { Revision = 14 } }]),
            new([valid with { Source = source with { Location = selected.Location with { Row = 22 } } }]),
            new([valid with { Source = source with { Snippet = "年度预算\u202e" } }]),
            new([valid with { Source = source with { Snippet = source.Snippet + new string('a', 509) } }])
        })
        {
            using var http = Client((_, _) => Task.FromResult(invalid));
            await Assert.ThrowsAsync<InvalidDataException>(() => new WorksDocumentClient(http).ReadExcerptsAsync("预算", [selected]));
        }
    }

    [Fact]
    public void ExcerptsPreserveSourceOffsetsAroundCjkEmojiAndDisplayControls()
    {
        const string group = "👩‍💻e\u0301";
        var side = string.Concat(Enumerable.Repeat(group, 110));
        string input = side + "\r\n\u202e预算\u2066" + side;
        int hit = input.IndexOf("预算", StringComparison.Ordinal);
        var (start, text, more) = RemoteSearchText.Excerpt(input, hit, 2);
        Assert.True(more);
        Assert.InRange(text.Length, 2, RemoteDocumentExcerpts.MaximumCharactersPerSource);
        Assert.True(RemoteSearchText.ContainsRange(input, start, text.Length));
        Assert.Equal("预算", text.Substring(hit - start, 2));
        Assert.False(text.Any(RemoteSearchText.IsDisplayControl));
        Assert.Throws<ArgumentOutOfRangeException>(() => RemoteSearchText.Excerpt(input, 0, 2));
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<RemoteDocumentExcerpts>> read) =>
        new(new Handler(read)) { BaseAddress = new Uri("http://127.0.0.1:5184/") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<RemoteDocumentExcerpts>> read) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(await read(request, token)) };
    }
}
