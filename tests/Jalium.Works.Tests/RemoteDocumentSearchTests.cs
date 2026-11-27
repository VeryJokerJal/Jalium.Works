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

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class SearchHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
