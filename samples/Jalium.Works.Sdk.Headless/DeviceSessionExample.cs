using System.Net;
using System.Text;
using Jalium.Works.Sdk;

// Called by eng/Verify-ServiceSessions.ps1 against a temporary Works service and a local identity fixture.
internal static class DeviceSessionExample
{
    internal static async Task<int> VerifyAsync(Uri service, CancellationToken token)
    {
        if (service.Host != "127.0.0.1" || service.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("The session fixture requires a local service.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = service };
        var key = new WorksServiceCredentials(service, new FixtureKey());
        await using var desktop = await WorksDeviceSession.SignInAsync(key, "Design desk", token);
        await using var laptop = await WorksDeviceSession.SignInAsync(key, "Studio", token);
        var accounts = new WorksDocumentClient(http, desktop.Credentials);
        var second = new WorksDocumentClient(http, laptop.Credentials);
        await laptop.RefreshAsync(token);
        var list = await accounts.GetDevicesAsync(token);
        if (list.Devices.Length != 2 || list.CurrentId != desktop.DeviceId || list.Devices[0].Id != list.CurrentId ||
            list.Devices[1].Id != laptop.DeviceId || list.TenantId != desktop.TenantId || list.SubjectId != desktop.SubjectId)
            throw new InvalidDataException("Device isolation or ordering changed.");

        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Planning"));
        var doc = await accounts.ImportAsync(input, "Planning.txt", Guid.NewGuid(), token);
        var options = new RemoteLinkOptions(RemoteLinkAudience.Organization, RemoteLinkAccess.View, DateTimeOffset.UtcNow.AddMinutes(20));
        var created = await accounts.CreateLinkAsync(doc.Id, options, token);
        var link = await new WorksSharedDocumentClient(http, laptop.Credentials).OpenAsync(
            WorksSharedDocumentClient.GetLinkAddress(service, created), token: token);
        var files = new WorksFileSpaceClient(http, desktop.Credentials);
        var folder = await files.ApplyAsync(new((await files.GetAsync(token)).Revision, new CreateRemoteFileFolder(null, null, "Planning")), token);
        await files.ApplyAsync(new((await files.GetAsync(token)).Revision, new MoveRemoteFile(doc.Id, null, folder.AffectedId)), token);
        var shared = await files.CreateFolderLinkAsync(folder.AffectedId, options, token);
        var directory = await new WorksSharedFolderClient(http, laptop.Credentials).OpenAsync(
            WorksSharedFolderClient.GetLinkAddress(service, shared), token: token);
        var child = await directory.OpenFileAsync(doc.Id, token);
        _ = await link.GetAsync(token);
        _ = await child.GetAsync(token);
        await accounts.RevokeDeviceAsync(laptop.DeviceId, token);
        await RequireError(() => second.GetDevicesAsync(token), "AUTH_REQUIRED");
        await RequireError(() => link.GetAsync(token), "SESSION_EXPIRED");
        await RequireError(() => directory.GetAsync(token), "SESSION_EXPIRED");
        await RequireError(() => child.GetAsync(token), "SESSION_EXPIRED");
        await RequireError(() => laptop.RefreshAsync(token), "SESSION_EXPIRED");
        await using var spare = await WorksDeviceSession.SignInAsync(key, "Second studio", token);
        await accounts.RevokeOtherDevicesAsync(token);
        await RequireError(() => spare.RefreshAsync(token), "SESSION_EXPIRED");
        if ((await accounts.GetDevicesAsync(token)).Devices.Length != 1) throw new InvalidDataException("The current device was lost.");
        Console.WriteLine("WORKS_DEVICE_GRANTS_OK");

        // This callback simulates the browser only for the local identity fixture. A real app opens the authorization URL.
        Task browser = Task.CompletedTask;
        Task Open(Uri address, CancellationToken ct)
        {
            if (address.Host != "127.0.0.1" || address.AbsolutePath != "/authorize")
                throw new InvalidDataException("Unexpected test provider.");
            var args = address.Query[1..].Split('&').Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => WebUtility.UrlDecode(pair[1]));
            if (args["code_challenge_method"] != "S256" || args["response_type"] != "code" || args["client_id"] != "works")
                throw new InvalidDataException("The authorization request did not use PKCE.");
            var callback = new Uri(args["redirect_uri"]);
            if (callback.Host != "127.0.0.1" || callback.AbsolutePath != "/works/callback") throw new InvalidDataException("Unexpected callback.");
            browser = ReturnCodeAsync(new Uri(callback, "?code=" + args["code_challenge"] + "&state=" + args["state"]), ct);
            return Task.CompletedTask;
        }
        async Task ReturnCodeAsync(Uri address, CancellationToken ct)
        {
            using var response = await http.GetAsync(address, ct);
            response.EnsureSuccessStatusCode();
        }

        foreach (string diagnostic in Enumerable.Repeat("SSO_DENIED", 8).Prepend("MFA_REQUIRED"))
        {
            await RequireError(() => WorksDeviceSession.SignInWithOrganizationAsync(service, "Denied", Open, token), diagnostic);
            await browser;
        }
        await using var employee = await WorksDeviceSession.SignInWithOrganizationAsync(service, "Organization", Open, token);
        await browser;
        var organization = new WorksDocumentClient(http, employee.Credentials);
        if (employee.Device is not { Organization: true, MultiFactor: true } || employee.SubjectId == desktop.SubjectId ||
            employee.TenantId != desktop.TenantId || (await organization.GetDevicesAsync(token)).Devices.Length != 1)
            throw new InvalidDataException("Federated identity was not confined to its account.");
        await RequireError(() => organization.RevokeDeviceAsync(desktop.DeviceId, token), "DEVICE_NOT_FOUND");
        await employee.RefreshAsync(token);
        await desktop.SignOutAsync(token);
        if ((await new WorksDocumentClient(http, key).GetDevicesAsync(token)).Devices.Length != 0)
            throw new InvalidDataException("Sign-out did not remove the active device.");
        Console.WriteLine("WORKS_ORGANIZATION_LOGIN_OK");
        return 0;
    }

    private static async Task RequireError(Func<Task> action, string diagnostic)
    {
        try { await action(); }
        catch (WorksSdkException ex) when (ex.Diagnostic.Code == diagnostic) { return; }
        throw new InvalidDataException($"Expected {diagnostic}.");
    }

    private sealed class FixtureKey : IWorksServiceCredentialStore
    {
        public ValueTask<string?> ReadAsync(string target, CancellationToken token) =>
            ValueTask.FromResult(Environment.GetEnvironmentVariable("WORKS_TEST_SESSION_KEY"));
        public ValueTask WriteAsync(string target, string value, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DeleteAsync(string target, CancellationToken token) => throw new NotSupportedException();
    }
}
