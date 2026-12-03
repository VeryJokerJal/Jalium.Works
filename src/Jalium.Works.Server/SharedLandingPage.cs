namespace Jalium.Works.Server;

internal static partial class SharedRoutes
{
    private static void MapLandingPage(WebApplication app)
    {
        string page = ReadAsset("Share.html");
        string script = ReadAsset("Share.js");
        string review = ReadAsset("ShareReview.js");
        string presence = ReadAsset("SharePresence.js");
        app.MapGet("/share/", (HttpContext context) => Asset(context, page, "text/html; charset=utf-8"));
        app.MapGet("/share/client.js", (HttpContext context) => Asset(context, script, "text/javascript; charset=utf-8"));
        app.MapGet("/share/review.js", (HttpContext context) => Asset(context, review, "text/javascript; charset=utf-8"));
        app.MapGet("/share/presence.js", (HttpContext context) => Asset(context, presence, "text/javascript; charset=utf-8"));
    }

    private static string ReadAsset(string name)
    {
        using var stream = typeof(SharedRoutes).Assembly.GetManifestResourceStream("Jalium.Works.Server.Resources." + name)
            ?? throw new InvalidOperationException("缺少共享页面资源。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static IResult Asset(HttpContext context, string content, string contentType)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; frame-src blob:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        return TypedResults.Content(content, contentType);
    }
}
