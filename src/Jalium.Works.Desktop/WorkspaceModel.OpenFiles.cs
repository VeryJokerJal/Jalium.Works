using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private void ShowOpenCenter()
    {
        if (_window.IsClosingWorkspace || _group.IsChangingWindows ||
            ActiveTab is { } tab && !tab.Document.TryCommitInput()) return;
        Navigate(WorkspacePage.Open);
    }

    private async Task OpenShareLinkAsync()
    {
        if (_window.IsClosingWorkspace || _group.IsChangingWindows ||
            ActiveTab is { } tab && !tab.Document.TryCommitInput()) return;
        Navigate(WorkspacePage.RemoteFiles);
        await RemoteFilesPane.OpenLinkFromWorkspaceAsync(_window);
    }

    private const string DiagramPatterns = "*.jdiagram;*.vsdx;*.vsdm;*.vsd";
    private const string MailPatterns = "*.eml;*.msg;*.pst;*.mbox;*.mbx";

    private static OpenFileDialog LocalFilePicker(bool pdfOnly, bool multiselect = true) => new()
    {
        Title = pdfOnly ? "打开 PDF" : "浏览本机文件",
        Filter = pdfOnly ? "PDF 文档 (*.pdf)|*.pdf|所有文件 (*.*)|*.*" :
            $"支持的文件|{WordFilePatterns};{WorkbookPackageFormat.OpenWorkbookPatterns};{PresentationPatterns};*.pdf;*.jwork;*.csv;*.tsv;*.jnotes;*.jplan;*.jpub;*.pub;{DiagramPatterns};{MailPatterns};*.ics;*.vcf|文字文档和模板|{WordFilePatterns}|工作簿与分隔文本|{WorkbookPackageFormat.OpenWorkbookPatterns};*.csv;*.tsv|演示文稿|{PresentationPatterns}|项目计划 (*.jplan)|*.jplan|出版草稿与旧版出版物|*.jpub;*.pub|图示与 Visio 导入|{DiagramPatterns}|笔记 (*.jnotes)|*.jnotes|邮件与归档|{MailPatterns}|日历 (*.ics)|*.ics|联系人 (*.vcf)|*.vcf|所有文件 (*.*)|*.*",
        Multiselect = multiselect
    };

    private async Task PickOpenAsync(bool pdfOnly)
    {
        var picker = LocalFilePicker(pdfOnly);
        if (picker.ShowDialog(_window) != true) return;
        foreach (var file in picker.FileNames.Take(12))
            await Run(() => OpenPathAsync(file));
    }

    internal async Task OpenPathAsync(string path, bool activate = true, bool remember = true, bool autoShow = false,
        WorkspaceFileOrigin? origin = null)
    {
        if (_group.Quitting || _group.Restoring && remember || _window.IsClosingWorkspace) return;
        path = Path.GetFullPath(path);
        if (FindOpenTab(path) is { } open)
        {
            if (activate)
            {
                open.Workspace.SelectTab(open);
                open.Workspace.Window.Activate();
            }
            if (remember)
            {
                Remember(open.Session, open.Document.Origin);
                await PersistAsync();
            }
            return;
        }
        if (!_group.PendingPaths.Add(path)) return;
        try
        {
            var personalPage = PersonalPage(path);
            if (personalPage == WorkspacePage.Publisher && Path.GetExtension(path).Equals(".pub", StringComparison.OrdinalIgnoreCase))
            {
                await (_group.Primary ?? this).OpenPersonalFileAsync(path, WorkspacePage.Publisher, activate);
                return;
            }
            if (personalPage == WorkspacePage.Mail && IsMailArchive(path) && PreferMailPreview(path))
            {
                await (_group.Primary ?? this).OpenPersonalFileAsync(path, WorkspacePage.Mail, activate);
                return;
            }
            DocumentSession? session;
            try { session = await OpenOfficeSessionAsync(path, allowPrompt: activate, autoShow: autoShow); }
            catch (Exception error) when (personalPage is { } page &&
                (error is UnrecognizedDocumentFormatException ||
                 (IsVisioSource(path) || IsMailArchive(path)) && error is InvalidDataException or NotSupportedException))
            {
                await (_group.Primary ?? this).OpenPersonalFileAsync(path, page, activate);
                return;
            }
            if (session is null || _group.Quitting || _window.IsClosingWorkspace) return;
            var document = new WorkspaceDocument(session, Path.GetFileNameWithoutExtension(path), Storage.RecoveryPath(Guid.NewGuid()))
            { Origin = origin ?? RecentOrigin(path) };
            AddSession(document, activate);
            if (remember)
            {
                Remember(session, document.Origin);
                await PersistAsync();
            }
        }
        finally { _group.PendingPaths.Remove(path); }
    }

    private static bool IsMailArchive(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".msg" or ".mbox" or ".mbx" or ".pst";

    private static bool PreferMailPreview(string path)
    {
        // Skip the document-sized read for large mailboxes. Keep content-based detection for renamed Office files.
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > DocumentStore.MaximumFileBytes) return true;
        Span<byte> prefix = stackalloc byte[5];
        int length = input.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
        return prefix[..length].StartsWith("!BDN"u8) || prefix[..length].StartsWith("From "u8);
    }

    private static bool IsVisioSource(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".vsdx" or ".vsdm" or ".vsd";

    private static WorkspacePage? PersonalPage(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".eml" => WorkspacePage.Mail,
        _ when IsMailArchive(path) => WorkspacePage.Mail,
        ".jplan" => WorkspacePage.Project,
        ".jdiagram" => WorkspacePage.Visio,
        ".jpub" or ".pub" => WorkspacePage.Publisher,
        _ when IsVisioSource(path) => WorkspacePage.Visio,
        ".jnotes" => WorkspacePage.Notes,
        ".ics" => WorkspacePage.Calendar,
        ".vcf" => WorkspacePage.Contacts,
        _ => null
    };

    private async Task OpenPersonalFileAsync(string path, WorkspacePage page, bool activate)
    {
        if (_window.IsClosingWorkspace || _group.Quitting) return;
        if (activate) { Navigate(page); _window.Activate(); }
        switch (page)
        {
            case WorkspacePage.Mail: await MailPane.ImportFileAsync(path, _lifetime.Token); break;
            case WorkspacePage.Project: await ProjectPane.OpenAsync(path, _lifetime.Token); break;
            case WorkspacePage.Publisher:
                if (Path.GetExtension(path).Equals(".pub", StringComparison.OrdinalIgnoreCase))
                    PublisherPane.ShowMigration(await Jalium.Works.Publisher.PublisherSdk.PreviewMigrationAsync(path, _lifetime.Token));
                else PublisherPane.ShowDraft(await Jalium.Works.Publisher.PublisherSdk.OpenDraftAsync(path, _lifetime.Token));
                break;
            case WorkspacePage.Visio:
                if (IsVisioSource(path)) await VisioPane.PreviewMigrationAsync(path, _lifetime.Token);
                else await VisioPane.OpenAsync(path, _lifetime.Token);
                break;
            case WorkspacePage.Notes: NotesPane.StoragePath = path; break;
            case WorkspacePage.Calendar: await CalendarPane.ImportFileAsync(path, _lifetime.Token); break;
            case WorkspacePage.Contacts: await ContactsPane.ImportFileAsync(path, _lifetime.Token); break;
        }
    }

    private Task OpenOrganizationCopyAsync(string path, WorkspaceFileOrigin origin) => OpenPathAsync(path, origin: origin);

    private async Task OpenRecentAsync(RecentFile recent)
    {
        try { await OpenPathAsync(recent.Path); }
        catch (IOException error) when ((error is FileNotFoundException or DirectoryNotFoundException) && !File.Exists(recent.Path))
        {
            var choice = await Prompt("找不到文件", $"「{Path.GetFileName(recent.Path)}」可能已移动。", "重新定位", "移除记录", "取消",
                recent.Path, ContentDialogButton.Close);
            if (_window.IsClosingWorkspace || _group.IsChangingWindows || choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
                return;
            var relocated = choice == ContentDialogResult.Primary ? ChooseReplacement(recent.Path) : null;
            if (choice == ContentDialogResult.Primary)
            {
                if (relocated is null || SamePath(recent.Path, relocated)) return;
                await OpenPathAsync(relocated);
                if (FindOpenTab(relocated) is null) return;
            }
            var updated = new List<RecentFile>(Preferences.Recents ?? []);
            int index = updated.FindIndex(item => SamePath(item.Path, recent.Path));
            if (index < 0) return;
            bool pinned = updated[index].Pinned;
            updated.RemoveAt(index);
            if (pinned && relocated is not null)
            {
                int target = updated.FindIndex(item => SamePath(item.Path, relocated));
                if (target >= 0) updated[target] = updated[target] with { Pinned = true };
            }
            Preferences = Preferences with { Recents = updated };
            await PersistAsync();
        }
    }

    private string? ChooseReplacement(string previousPath)
    {
        var picker = LocalFilePicker(pdfOnly: false, multiselect: false);
        picker.Title = "重新定位 " + Path.GetFileName(previousPath);
        picker.InitialDirectory = DialogDirectory(previousPath);
        return picker.ShowDialog(_window) == true ? Path.GetFullPath(picker.FileName) : null;
    }

    private WorkspaceFileOrigin? RecentOrigin(string path) =>
        Preferences.Recents?.FirstOrDefault(item => SamePath(item.Path, path))?.Origin;

    private static bool MatchesRecent(RecentFile file, string query) =>
        query.Length == 0 || file.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        file.Format is { } format && FileSourceLabels.Format(format).Contains(query, StringComparison.OrdinalIgnoreCase);

    private void Remember(DocumentSession session, WorkspaceFileOrigin? origin)
    {
        var source = session.SourceInfo;
        if (source.LocalPath is not { } path) return;
        var history = new List<RecentFile>(Preferences.Recents ?? []);
        var old = history.FirstOrDefault(item => SamePath(item.Path, path));
        history.RemoveAll(item => SamePath(item.Path, path));
        history.Insert(0, new(path, session.Snapshot.Document.Kind, DateTimeOffset.Now, old?.Pinned ?? false, old?.Example ?? false)
        {
            Origin = origin, Format = source.Format, ReadOnly = source.IsReadOnly
        });
        Preferences = Preferences with { Recents = history.Where(item => item.Pinned).Concat(history.Where(item => !item.Pinned).Take(35)).ToList() };
    }
}

public sealed class OpenFileCenter : Control
{
    static OpenFileCenter() => DefaultStyleKeyProperty.OverrideMetadata(typeof(OpenFileCenter),
        new FrameworkPropertyMetadata(typeof(OpenFileCenter)));
}
