#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    internal void BindFileSourceVerification(HttpClient client, RemoteFileSpaceSnapshot snapshot) => _view.BindFileSourceVerification(client, snapshot);

    private sealed partial class View
    {
        internal void BindFileSourceVerification(HttpClient client, RemoteFileSpaceSnapshot snapshot)
        {
            _http = client;
            _documents = new(client);
            _files = new(client);
            ApplySnapshot(snapshot);
        }
    }
}

public partial class WorksWindow
{
    private async Task VerifyFileSourcesAsync(string profile)
    {
        using var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = tokenSource.Token;
        var source = DocumentSession.Create(DocumentKind.Workbook);
        using var content = new MemoryStream();
        await DocumentStore.WriteCopyAsync(source, content, DocumentFormat.Xlsx, cancellationToken: token);
        var bytes = content.ToArray();
        _model.Inform("");
        string path = Path.Combine(profile, "季度明细.eml");
        string movedPath = Path.Combine(profile, "季度明细移走.xlsx");
        await File.WriteAllBytesAsync(path, bytes, token);
        new FileInfo(path).IsReadOnly = true;
        try
        {
            await _model.OpenPathAsync(path);
            await WaitAsync(() => _model.ActiveTab?.DocumentStatus.Contains("XLSX · 只读", StringComparison.Ordinal) == true, "local type");
            var local = _model.ActiveTab ?? throw new InvalidOperationException("Missing local document.");
            if (local.Kind != DocumentKind.Workbook || local.Session.SourceInfo is not
                { Format: DocumentFormat.Xlsx, IsReadOnly: true, ExtensionMismatch: true })
                throw new InvalidOperationException("Filename overrode the local file signature.");

            Find<WorkButton>(local.Frame, b => b.AccessibleName == "文件信息")?.PerformClick();
            await WaitAsync(() => Find<ContentDialog>(this, d => d.Content is FileSourcePane) is not null, "file information");
            var details = Find<ContentDialog>(this, d => d.Content is FileSourcePane)!;
            var info = (FileSourcePane)details.Content!;
            if (LifetimePart<TextBlock>(info, "PART_SourceFormat")?.Text != "XLSX" ||
                LifetimePart<TextBlock>(info, "PART_SourceAccess")?.Text != "只读" ||
                info.DataContext is not FileSourceModel { Note.Length: > 0, Origin: "此设备" })
                throw new InvalidOperationException("Rendered file information lost the type, access state or suffix warning.");
            Console.WriteLine("WORKS_FILE_SOURCE_DETAILS_OK");
            details.Hide();

            _model.OpenCommand.Execute(null);
            await WaitAsync(() => _model.CurrentContent is OpenFileCenter, "open center");
            var center = (OpenFileCenter)_model.CurrentContent;
            await WaitAsync(() => LifetimePart<WorkItemsControl>(center, "PART_RecentFiles")?.IsVisible == true &&
                _model.Files.Any(row => row.FileName == "季度明细.eml" && row.FormatLabel == "XLSX" &&
                    row.ReadOnlyVisibility == Visibility.Visible), "actual format in recent files");
            _model.SearchText = "XLSX";
            if (_model.Files.Count != 1 || _model.Files[0].FileName != "季度明细.eml")
                throw new InvalidOperationException("The recent list did not search by verified format.");
            Console.WriteLine("WORKS_OPEN_SOURCE_CENTER_OK");

            await _model.CloseTabAsync(local);
            File.Move(path, movedPath);
            _model.OpenCommand.Execute(null);
            await WaitAsync(() => LifetimePart<WorkItemsControl>(center, "PART_RecentFiles")?.IsVisible == true &&
                _model.Files.Any(row => row.FileName == "季度明细.eml"), "saved recent record");
            _model.Files.Single(row => row.FileName == "季度明细.eml").OpenCommand.Execute(null);
            await WaitAsync(() => Find<ContentDialog>(this, d => d.Title is "找不到文件") is not null, "missing recent file");
            var missing = Find<ContentDialog>(this, d => d.Title is "找不到文件")!;
            if (missing.PrimaryButtonText != "重新定位" || missing.SecondaryButtonText != "移除记录")
                throw new InvalidOperationException("A missing recent file had no recovery options.");
            LifetimePart<Button>(missing, "PART_SecondaryButton")!.PerformClick();
            await WaitAsync(() => _model.Files.All(row => row.FileName != "季度明细.eml"), "remove stale record");
            if (!(await File.ReadAllBytesAsync(movedPath, token)).AsSpan().SequenceEqual(bytes))
                throw new InvalidOperationException("Removing a recent record changed the file.");
            Console.WriteLine("WORKS_FILE_SOURCE_RECENT_OK");

            LifetimePart<WorkButton>(center, "PART_OrganizationFiles")!.PerformClick();
            await WaitAsync(() => _model.CurrentContent is RemoteFilesWorkspace, "organization source");
            var picker = (RemoteFilesWorkspace)_model.CurrentContent;
            var person = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var revision = new RemoteDocumentVersion(3, "经营数据.docx", source.Snapshot.Document.Id, now, person,
                Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DocumentFormat.Xlsx);
            var file = new RemoteDocument(Guid.NewGuid(), revision.Name, DocumentKind.Workbook, RemoteDocumentRole.Reader, revision, []);
            var listing = new RemoteFileSpaceSnapshot(1, person, [], [],
                [new(file.Id, file.Name, file.Kind, file.Role, revision.Revision, revision.Bytes, now, null, null, false, null, null)]);
            using var server = new FileSourceService(file, listing, bytes);
            using var client = new HttpClient(server) { BaseAddress = new("https://files.example.test/") };
            picker.BindFileSourceVerification(client, listing);
            await WaitAsync(() => Find<WorkButton>(picker, b => b.AccessibleName == "与我共享") is not null, "shared list");
            Find<WorkButton>(picker, b => b.AccessibleName == "与我共享")!.PerformClick();
            await WaitAsync(() => Find<WorkButton>(picker, b => b.AccessibleName == $"选择文件 {file.Name}") is not null, "organization file");
            Find<WorkButton>(picker, b => b.AccessibleName == $"选择文件 {file.Name}")!.PerformClick();
            await WaitAsync(() => Find<WorkButton>(picker, b => b.Content is "只读打开" && b.IsEnabled) is not null, "organization read-only action");
            server.SendCorruptVersion = true;
            Find<WorkButton>(picker, b => b.Content is "只读打开" && b.IsEnabled)!.PerformClick();
            await WaitAsync(() => server.Downloads == 1 && Find<WorkButton>(picker, b => b.Content is "只读打开" && b.IsEnabled) is not null,
                "reject corrupt organization download");
            if (_model.ActiveTab is not null || server.Opens != 0)
                throw new InvalidOperationException("A corrupt organization version reached the workspace.");
            server.SendCorruptVersion = false;
            Find<WorkButton>(picker, b => b.Content is "只读打开" && b.IsEnabled)!.PerformClick();
            await WaitAsync(() => _model.ActiveTab?.Document.Origin?.Kind == FileOriginKind.Organization, "verified organization snapshot");
            if (_model.ActiveTab is not { Document.Origin: { Host: "files.example.test", Revision: 3 } } organized ||
                organized.Session.SourceInfo is not { IsReadOnly: true, LocalPath: null, Format: DocumentFormat.Xlsx } ||
                Directory.Exists(Path.Combine(profile, "ServiceCopies")) || server.Opens != 1 || server.Downloads != 2)
                throw new InvalidOperationException("Organization preview wrote a local file or lost the exact version and origin.");
            Console.WriteLine("WORKS_FILE_SOURCE_ORGANIZATION_OK");

            _model.OpenCommand.Execute(null);
            await WaitAsync(() => _model.CurrentContent is OpenFileCenter ready &&
                LifetimePart<WorkButton>(ready, "PART_OpenShareLink") is { IsVisible: true }, "return to open center");
            await VerifyExpiredLinkAsync((OpenFileCenter)_model.CurrentContent, token);
            Console.WriteLine("WORKS_FILE_SOURCE_DESKTOP_OK");
        }
        finally
        {
            foreach (string file in new[] { path, movedPath })
                if (File.Exists(file)) new FileInfo(file).IsReadOnly = false;
        }
    }

    private async Task VerifyExpiredLinkAsync(OpenFileCenter open, CancellationToken token)
    {
        using var endpoint = new TcpListener(IPAddress.Loopback, 0);
        endpoint.Start();
        var serving = RespondAsync();
        int port = ((IPEndPoint)endpoint.LocalEndpoint).Port;
        LifetimePart<WorkButton>(open, "PART_OpenShareLink")!.PerformClick();
        await WaitAsync(() => Find<ContentDialog>(this, d => d.Content is OpenAccessLinkPrompt) is not null, "share link dialog");
        var original = Find<ContentDialog>(this, d => d.Content is OpenAccessLinkPrompt)!;
        var prompt = (OpenAccessLinkPrompt)original.Content!;
        var address = LifetimePart<TextBox>(prompt, "PART_LinkAddress") ?? throw new InvalidOperationException("Missing link input.");
        address.Text = $"http://localhost:{port}/share/#{new string('F', 107)}";
        LifetimePart<Button>(original, "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => Find<ContentDialog>(this, d => d.Content is OpenAccessLinkPrompt p && p.Error.Contains("索取新链接", StringComparison.Ordinal))
            is not null, "actionable replacement link");
        var retry = Find<ContentDialog>(this, d => d.Content is OpenAccessLinkPrompt p && p.Error.Contains("索取新链接", StringComparison.Ordinal))!;
        var replacement = (OpenAccessLinkPrompt)retry.Content!;
        if (ReferenceEquals(original, retry) || LifetimePart<TextBox>(replacement, "PART_LinkAddress")?.Text != "")
            throw new InvalidOperationException("Expired link recovery kept the rejected credential.");
        Console.WriteLine("WORKS_FILE_SOURCE_LINK_RETRY_OK");
        retry.Hide();
        await serving;

        async Task RespondAsync()
        {
            using var peer = await endpoint.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(token) is not { } line || !line.StartsWith("POST /v1/shared/open ", StringComparison.Ordinal))
                throw new InvalidOperationException("The client called the wrong link endpoint.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            var failure = new WorksDiagnostic("SHARE_UNAVAILABLE", WorksSeverity.Error, "shared-document", false,
                "test", "Link unavailable", "Request a new link");
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(failure, WorksProtocolJson.Default.WorksDiagnostic);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(body, token);
        }
    }

    private async Task WaitAsync(Func<bool> condition, string step)
    {
        for (int i = 0; i < 110; i++)
        {
            await LifetimeIdleAsync();
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"File source verification at {step}. {_model.Notification}");
    }

    private static T? Find<T>(DependencyObject node, Predicate<T> match) where T : FrameworkElement
    {
        if (node is T { IsVisible: true } candidate && match(candidate)) return candidate;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (VisualTreeHelper.GetChild(node, i) is { } child && Find(child, match) is { } found) return found;
        return null;
    }

    private sealed class FileSourceService(RemoteDocument file, RemoteFileSpaceSnapshot listing, byte[] content) : HttpMessageHandler
    {
        internal int Opens, Downloads;
        internal bool SendCorruptVersion;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == $"/v1/documents/{file.Id:D}")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(file, WorksProtocolJson.Default.RemoteDocument) };
            if (path == $"/v1/documents/{file.Id:D}/versions/3/artifact")
            {
                Interlocked.Increment(ref Downloads);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(SendCorruptVersion ? new byte[content.Length] : content) };
            }
            if (path == "/v1/files/changes")
            {
                var change = await request.Content!.ReadFromJsonAsync(FileSpaceProtocolJson.Default.RemoteFileSpaceRequest, token);
                if (change is not { Change: MarkRemoteFileOpened opened } || opened.DocumentId != file.Id)
                    throw new InvalidOperationException("The preview changed organization file contents.");
                Interlocked.Increment(ref Opens);
                return new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new RemoteFileSpaceResult(2, file.Id), FileSpaceProtocolJson.Default.RemoteFileSpaceResult) };
            }
            if (path == "/v1/files")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(listing with { Revision = 2 }, FileSpaceProtocolJson.Default.RemoteFileSpaceSnapshot) };
            throw new InvalidOperationException($"Unexpected file source request {request.Method} {path}.");
        }
    }
}
#endif
