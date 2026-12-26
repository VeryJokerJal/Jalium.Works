#if WORKS_VERIFY_SERVICE_RECOVERY
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal Task OpenTestSharedDocument(SharedDocumentConnection connection) => OpenSharedEditorAsync(connection, _lifetime.Token);
}

internal sealed partial class RemoteFilesWorkspace
{
    internal void UseTestServer(HttpClient client, RemoteFileSpaceSnapshot snapshot) => _view.BindTestServer(client, snapshot);

    private sealed partial class View
    {
        internal void BindTestServer(HttpClient client, RemoteFileSpaceSnapshot snapshot)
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
    // No test may open the user's microphone or speakers.
    private sealed class VerificationAudio : Jalium.Works.Notes.INotesAudioDevice
    {
        public int Starts { get; private set; }
        public (TimeSpan Start, TimeSpan End)? Played { get; private set; }

        public Task RecordAsync(Jalium.Works.Notes.NotesRecordingBuffer buffer, CancellationToken token)
        {
            Starts++;
            buffer.Write(new byte[64000]);
            return Task.Delay(Timeout.Infinite, token);
        }

        public Task PlayAsync(Jalium.Works.Notes.NotesAudioClip audio, TimeSpan start, TimeSpan end,
            IProgress<TimeSpan> position, CancellationToken token)
        {
            Played = (start, end);
            return Task.CompletedTask;
        }
    }

    private async Task VerifyServiceRecoveryAsync()
    {
        int exit = 1;
        try
        {
            var root = Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA") ?? throw new InvalidOperationException();
            const string content = "管理会议记录 · 本周完成年度预算复核。采购组将在周五前更新交付计划，财务组据此确认下季度的资金安排。";
            var source = DocumentSession.Create(DocumentKind.Text);
            const string purchase = "采购预算已按批次分配。供应商报价在周五汇总，超过上限的项目单独列明。";
            source.Execute(new ReplaceParagraphs([TextParagraph.Create(content), TextParagraph.Create(purchase)]));
            var paragraphs = ((TextDocument)source.Snapshot.Document).Paragraphs;
            using var payload = new MemoryStream();
            await DocumentStore.WriteCopyAsync(source, payload, DocumentFormat.Works);
            var bytes = payload.ToArray();
            var id = Guid.NewGuid();
            var me = Guid.NewGuid();
            const string name = "经营计划.jwork";
            var version = new RemoteDocumentVersion(3, name, source.Snapshot.Document.Id, DateTimeOffset.UtcNow,
                me, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DocumentFormat.Works);
            var doc = new RemoteDocument(id, name, DocumentKind.Text, RemoteDocumentRole.Editor, version, []);
            var location = new RemoteSearchLocation(RemoteSearchLocationKind.Paragraph, paragraphs[0].Id,
                Start: content.IndexOf("预算", StringComparison.Ordinal), Length: 2);
            var second = new RemoteSearchLocation(RemoteSearchLocationKind.Paragraph, paragraphs[1].Id,
                Start: purchase.IndexOf("预算", StringComparison.Ordinal), Length: 2);
            var service = new TestStorage(doc, location, bytes, me, content, second, purchase);
            var endpoint = new Uri("http://127.0.0.1:5184/");
            using var http = new HttpClient(service, false) { BaseAddress = endpoint };
            _model.RemoteFilesCommand.Execute(null);
            await Until(() => _model.CurrentContent is RemoteFilesWorkspace, "file space");
            var files = (RemoteFilesWorkspace)_model.CurrentContent;
            await Until(() => Find(files, "使用组织登录")?.Command?.CanExecute(null) == true &&
                Find(files, "使用令牌连接文件空间") is not null &&
                Part<TextBox>(files, "PART_DeviceName") is { ActualWidth: > 100, Text.Length: > 0 }, "device login");
            Console.WriteLine("WORKS_DEVICE_LOGIN_OK");
            files.UseTestServer(http, new(1, me, [], [], [
                new(id, name, DocumentKind.Text, RemoteDocumentRole.Editor, 3, bytes.Length, DateTimeOffset.UtcNow,
                    null, null, false, null, null)]) { TenantId = service.Organization });
            var devices = Part<WorksDevicePanel>(files, "PART_DevicePanel") ?? throw new InvalidOperationException("Missing device panel.");
            for (int visit = 0; visit < 3; visit++)
            {
                await Until(() => Find(files, "管理登录设备")?.Command?.CanExecute(null) == true, "device entry");
                Find(files, "管理登录设备")!.Command!.Execute(null);
                await Until(() => Part<TextBlock>(devices, "PART_ThisDevice")?.Text == "设计工作站" &&
                    Find(devices, "注销设备 会议室电脑") is not null && Find(devices, "注销其他所有设备") is not null, "device list");
                if (visit == 0) Console.WriteLine("WORKS_DEVICE_LIST_OK");
                Find(devices, "注销其他所有设备")!.Command!.Execute(null);
                await Until(() => Find(devices, "取消注销") is not null, "review sign out");
                Find(devices, "取消注销")!.Command!.Execute(null);
                await Until(() => Find(devices, "确认注销") is null && Find(devices, "注销设备 会议室电脑")?.Command?.CanExecute(null) == true,
                    "canceled device confirmation");
                if (service.Logouts != 0) throw new InvalidOperationException("A canceled logout modified a device.");
                if (visit < 2)
                {
                    Find(files, "从登录设备返回文件空间")!.Command!.Execute(null);
                    await Until(() => !devices.IsVisible && devices.Snapshot is null, "clear device panel");
                }
            }
            Console.WriteLine("WORKS_DEVICE_REOPEN_OK");
            Find(devices, "注销设备 会议室电脑")!.Command!.Execute(null);
            await Until(() => Find(devices, "确认注销") is not null &&
                Part<TextBlock>(devices, "PART_Question")?.Text.Contains("会议室电脑") == true, "confirm one device");
            Console.WriteLine("WORKS_DEVICE_CONFIRM_OK");
            Find(devices, "确认注销")!.Command!.Execute(null);
            await Until(() => service.Logouts == 1 && devices.Snapshot?.Devices.Length == 1 &&
                Part<TextBlock>(devices, "PART_NoDevices")?.IsVisible == true, "confirmed logout");
            Find(files, "从登录设备返回文件空间")!.Command!.Execute(null);
            await Until(() => !devices.IsVisible && devices.Snapshot is null &&
                Find(files, "打开全文搜索")?.Command?.CanExecute(null) == true, "return to files");
            Console.WriteLine("WORKS_DEVICE_PANEL_OK");
            await Until(() => Find(files, "打开全文搜索") is not null, "search entry");
            Find(files, "打开全文搜索")!.Command!.Execute(null);
            await Until(() => Part<WorksDocumentSearch>(files, "PART_DocumentSearch") is { IsVisible: true } box &&
                Part<TextBox>(box, "PART_SearchText") is not null, "lookless search panel");
            var panel = Part<WorksDocumentSearch>(files, "PART_DocumentSearch")!;
            var field = Part<TextBox>(panel, "PART_SearchText")!;
            var run = Part<WorkButton>(panel, "PART_Search")!;
            var status = Part<TextBlock>(panel, "PART_SearchStatus")!;
            field.Text = "预算";
            await Until(() => run.Command?.CanExecute(null) == true && Find(panel, "正文") is not null, "ready");
            Find(panel, "正文")!.Command!.Execute(null);
            if (service.Searches != 0) throw new InvalidOperationException("Typing sent a search without an explicit action.");
            run.Command!.Execute(null);
            await Until(() => Find(panel, "打开只读快照 " + name) is not null, "visible match");
            if (Find(panel, "打开只读快照 hidden") is not null || !status.Text.StartsWith("2 条结果", StringComparison.Ordinal))
                throw new InvalidOperationException("A hidden result or count leaked into the view.");
            Console.WriteLine("WORKS_SEARCH_FILTER_OK");
            var fullSize = (Width, Height);
            Width = 1010;
            Height = 676;
            await Until(() => ActualWidth <= 1011 && Find(panel, "加入摘录 " + name) is not null, "compact excerpt selection");
            var firstToggle = Find(panel, "加入摘录 " + name)!;
            firstToggle.PerformClick();
            await Until(() => Find(panel, "移出摘录 " + name) is not null && Find(panel, "查看摘录 · 1") is not null, "mark a visible result");
            if (service.Excerpts != 0 || Find(panel, "加入摘录 hidden") is not null)
                throw new InvalidOperationException("Marking an excerpt read content or exposed a hidden document.");
            var otherToggle = Find(panel, "加入摘录 " + name + " 采购预算")!;
            otherToggle.PerformClick();
            await Until(() => Find(panel, "查看摘录 · 2") is not null, "select a second passage from the same document");
            firstToggle.PerformClick();
            await Until(() => otherToggle.Content as string == "已选 1" && !firstToggle.IsCurrent, "renumber remaining excerpts");
            Find(panel, "清空摘录选择")!.PerformClick();
            await Until(() => !otherToggle.IsCurrent && Find(panel, "查看摘录") is null, "clear the selected sources");
            otherToggle.PerformClick();
            firstToggle.PerformClick();
            await Until(() => otherToggle.Content as string == "已选 1" && firstToggle.Content as string == "已选 2" &&
                Find(panel, "查看摘录 · 2") is not null, "choose in reverse document order");
            Find(panel, "查看摘录 · 2")!.PerformClick();
            var excerpts = Part<ScrollViewer>(panel, "PART_ExcerptList")!;
            var back = Part<WorkButton>(panel, "PART_ExcerptsBack")!;
            await Until(() => back.IsKeyboardFocused && VisibleText(excerpts, purchase) && VisibleText(excerpts, content) &&
                Find(excerpts, "打开只读快照 " + name)?.AccessibleName?.Contains("采购预算", StringComparison.Ordinal) == true &&
                service.Excerpts == 1, "read the selected passages in click order and focus the back action");
            firstToggle.Command!.Execute(null);
            if (service.Searches != 1 || firstToggle.Command.CanExecute(null))
                throw new InvalidOperationException("An expired result retained an active excerpt action.");
            back.PerformClick();
            await Until(() => service.Searches == 2 && field.IsKeyboardFocused && Find(panel, "加入摘录 " + name) is not null,
                "return to refreshed search results");
            (Width, Height) = fullSize;
            Find(panel, "加入摘录 " + name)!.PerformClick();
            await Until(() => Find(panel, "查看摘录 · 1") is not null, "select a result again");
            Find(panel, "查看摘录 · 1")!.PerformClick();
            await Until(() => service.Excerpts == 2 && VisibleText(excerpts, content) &&
                Find(excerpts, "打开只读快照 " + name) is not null, "reopen original from a verified excerpt");
            Console.WriteLine("WORKS_SEARCH_EXCERPTS_OK");
            Find(panel, "打开只读快照 " + name)!.Command!.Execute(null);
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: WordEditor word } &&
                Part<RichTextBox>(word, "PART_Text")?.Selection.Text == "预算", "read-only selection");
            Console.WriteLine("WORKS_SEARCH_ACCESS_OK");
            var tabStrip = Part<ScrollViewer>(WorkspaceView, "PART_TabScroll")!;
            var earlier = Part<WorkButton>(WorkspaceView, "PART_EarlierTabs")!;
            var later = Part<WorkButton>(WorkspaceView, "PART_LaterTabs")!;
            await Until(() => tabStrip is { IsVisible: true, ViewportWidth: > 0, ScrollableWidth: <= 0.5 } &&
                !earlier.IsVisible && !later.IsVisible, "hide tab navigation when the documents fit");

            var book = DocumentSession.Create(DocumentKind.Workbook);
            var sheet = ((WorkbookDocument)book.Snapshot.Document).Sheets[0];
            book.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(58, 6), new("预算"))));
            await OpenResult(book, DocumentKind.Workbook, new(RemoteSearchLocationKind.WorksheetCell, sheet.Id,
                Row: 58, Column: 6, Length: 2));
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: ExcelEditor excel } &&
                excel.CapturePresenceLocation() is RemoteCellPresence { CaretRow: 58, CaretColumn: 6 } cell &&
                cell.SheetId == sheet.Id, "worksheet search selection");
            var excelEditor = (ExcelEditor)_model.ActiveTab!.Editor;
            if (Part<WorksSourceReview>(excelEditor, "PART_SourceReview")?.Access is not { } workbookAccess ||
                Part<WorksSourceReview>(excelEditor, "PART_QuerySourceReview")?.Access != workbookAccess ||
                !workbookAccess.GetHistory().IsEmpty)
                throw new InvalidOperationException("A read-only workbook issued a read or lost its source controls.");

            var deck = DocumentSession.Create(DocumentKind.Presentation);
            var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(25, 55, 360, 80), "年度预算");
            var slide = DocumentFactory.CreateSlide() with { Objects = [title] };
            deck.Execute(new SetSlides([DocumentFactory.CreateSlide(), slide]));
            await OpenResult(deck, DocumentKind.Presentation, new(RemoteSearchLocationKind.SlideObject,
                title.Id, slide.Id, Start: 2, Length: 2));
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: PowerPointEditor editor } &&
                editor.CapturePresenceLocation() is RemoteSlidePresence selected && selected.SlideId == slide.Id &&
                selected.ObjectIds is [var pick] && pick == title.Id, "slide search selection");
            Console.WriteLine("WORKS_SEARCH_TARGETS_OK");

            var originalSize = (Width, Height);
            Width = 1010;
            Height = 676;
            const string target = "最终预算已复核，请按此版本提交。";
            string Earlier(int number) => $"第 {number} 轮预算核对已完成，等待下一组数据。";
            var wordReview = DocumentSession.Create(DocumentKind.Text);
            var section = TextParagraph.Create("财务组已完成年度预算复核，明细见附表。");
            wordReview.Execute(new ReplaceParagraphs([section]));
            var wordThread = Guid.NewGuid();
            wordReview.Execute(new AddTextComment(wordThread, section.Id, 6, 4, new(Guid.NewGuid(), "许岚", "请核对年度预算。")));
            for (int i = 1; i <= 6; i++)
                wordReview.Execute(new ReplyToTextComment(wordThread, new(Guid.NewGuid(), "林锐", Earlier(i))));
            var wordReply = Guid.NewGuid();
            wordReview.Execute(new ReplyToTextComment(wordThread, new(wordReply, "许岚", target)));
            await OpenResult(wordReview, DocumentKind.Text, new(RemoteSearchLocationKind.TextComment, wordReply, wordThread, Start: 2, Length: 2));
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: WordEditor editor } &&
                Part<WordCommentsPanel>(editor, "PART_Comments") is { IsVisible: true, CanModify: false } comments &&
                Part<ScrollViewer>(comments, "PART_CommentScroll") is { } scroll &&
                VisibleText(scroll, "匹配的回复") && VisibleText(scroll, target), "scroll to the exact Word reply");
            Console.WriteLine("WORKS_SEARCH_WORD_REPLY_OK");

            var person = new WorksheetCommentPerson(Guid.NewGuid(), "陈思远");
            var first = new WorksheetCommentMessage(Guid.NewGuid(), person.Id, "请确认汇总金额。");
            var last = new WorksheetCommentMessage(Guid.NewGuid(), person.Id, target, ParentId: first.Id);
            var thread = new WorksheetCommentThread(first)
            {
                Replies = [.. Enumerable.Range(1, 6).Select(i => new WorksheetCommentMessage(Guid.NewGuid(), person.Id,
                    Earlier(i), ParentId: first.Id)), last]
            };
            book.Execute(new SetWorksheetCommentThread(sheet.Id, new(58, 6), thread, [person]));
            await OpenResult(book, DocumentKind.Workbook, new(RemoteSearchLocationKind.WorksheetComment, last.Id, sheet.Id, 58, 6, 2, 2));
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: ExcelEditor editor } &&
                editor.CapturePresenceLocation() is RemoteCellPresence { CaretRow: 58, CaretColumn: 6 } &&
                Part<CellGrid>(editor, "PART_Grid") is { } cells && AnchorVisible(cells) &&
                Part<ListBox>(editor, "PART_CommentMessages") is { IsVisible: true, SelectedIndex: 7 } list &&
                VisibleText(list, target), "scroll to the exact Excel reply");
            Console.WriteLine("WORKS_SEARCH_WORKSHEET_REPLY_OK");

            var slideThread = Guid.NewGuid();
            deck.Execute(new AddSlideComment(slideThread, slide.Id, title.Id, new(Guid.NewGuid(), "许岚", "请同步预算数据。")));
            for (int i = 1; i <= 6; i++)
                deck.Execute(new ReplyToSlideComment(slideThread, new(Guid.NewGuid(), "林锐", Earlier(i))));
            var slideReply = Guid.NewGuid();
            deck.Execute(new ReplyToSlideComment(slideThread, new(slideReply, "陈思远", target)));
            deck.Execute(new SetSlideCommentResolved(slideThread, true));
            await OpenResult(deck, DocumentKind.Presentation, new(RemoteSearchLocationKind.SlideComment, slideReply, slideThread, Start: 2, Length: 2));
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: PowerPointEditor editor } &&
                editor.CapturePresenceLocation() is RemoteSlidePresence { ObjectIds: [var shape] } && shape == title.Id &&
                Part<SlideCommentsPane>(editor, "PART_SlideComments") is { IsVisible: true } pane &&
                Part<ListBox>(pane, "PART_CommentThreads") is { IsVisible: true } list &&
                VisibleText(list, "匹配的回复") && VisibleText(list, target) &&
                Find(list, "回复 ") is null, "scroll to the resolved slide reply and select its shape");
            Console.WriteLine("WORKS_SEARCH_SLIDE_REPLY_OK");
            var selectedTab = _model.ActiveTab;
            var originalOrder = _model.Tabs.ToArray();
            await Until(() => earlier is { IsVisible: true, IsEnabled: true } && later is { IsVisible: true, IsEnabled: false } &&
                tabStrip.HorizontalScrollBarVisibility == ScrollBarVisibility.Hidden, "show tab navigation at the right edge");
            await ScrollTabs(earlier, forward: false);
            if (tabStrip.HorizontalOffset > 1 || !later.IsEnabled)
                throw new InvalidOperationException("The first document could not be reached from the overflow controls.");
            await ScrollTabs(later, forward: true);
            if (tabStrip.ScrollableWidth - tabStrip.HorizontalOffset > 1 || !earlier.IsEnabled ||
                selectedTab != _model.ActiveTab || !originalOrder.SequenceEqual(_model.Tabs))
                throw new InvalidOperationException("Browsing document titles moved the current document or lost its position.");
            Console.WriteLine("WORKS_TAB_OVERFLOW_OK");
            (Width, Height) = originalSize;

            var report = await Output.DocumentOutput.RenderPdfAsync(deck.Snapshot, "年度预算");
            using var reportBytes = new MemoryStream(report.Bytes, writable: false);
            var reportSession = await DocumentStore.OpenAsync(reportBytes, "预算审阅.pdf", readOnly: true);
            var reportModel = (PdfDocument)reportSession.Snapshot.Document;
            var index = Pdf.PdfSdk.CreateTextIndex(reportModel, reportSession.Snapshot.Revision, CancellationToken.None);
            var textPage = index.Pages.Single(page => page.PageNumber == 2);
            int offset = textPage.Text.IndexOf("预算", StringComparison.Ordinal);
            if (offset < 0) throw new InvalidDataException("The exported review page lost its searchable text.");
            await OpenResult(reportSession, DocumentKind.Pdf, new(RemoteSearchLocationKind.PdfPageText, reportModel.Id,
                Start: offset, Length: 2) { PageNumber = 2 });
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: Pdf.PdfReader reader } &&
                reader.CapturePresenceLocation() is RemotePagePresence { PageNumber: 2 } &&
                Part<ItemsControl>(reader, "PART_FindCues") is { IsVisible: true, Items.Count: > 0, ActualWidth: > 0 },
                "highlight the exact search target on PDF page two");
            Console.WriteLine("WORKS_SEARCH_PDF_PAGE_OK");

            Width = 990;
            Height = 660;
            var annotated = await Pdf.PdfAnnotationFile.EditAsync(reportModel, new Pdf.PdfAnnotationEdit.Add(2,
                new(Pdf.PdfAnnotationKind.Highlight, new(.028, .08, .138, .15), "请复核年度预算。", "许岚")), CancellationToken.None);
            var mark = (await Pdf.PdfAnnotationFile.ReadAsync(annotated, 2, CancellationToken.None)).Annotations.Single();
            var reviewed = await Pdf.PdfAnnotationFile.EditAsync(annotated,
                new Pdf.PdfAnnotationEdit.Reply(mark.Address, target, "陈思远"), CancellationToken.None);
            using var reviewedBytes = new MemoryStream(reviewed.Bytes.ToArray(), writable: false);
            var reviewedSession = await DocumentStore.OpenAsync(reviewedBytes, "预算审阅.pdf", readOnly: true);
            var remotePdfId = Guid.NewGuid();
            var pageNotes = await Pdf.PdfAnnotationFile.ReadAsync(reviewed, 2, CancellationToken.None);
            var pdfReply = Pdf.PdfReviewMessages.Project(remotePdfId, pageNotes).Single(item => item.Annotation.ReplyTo.HasValue);
            await OpenResult(reviewedSession, DocumentKind.Pdf, new(RemoteSearchLocationKind.PdfAnnotation, pdfReply.MessageId,
                pdfReply.ThreadId, Start: 2, Length: 2) { PageNumber = 2 }, remotePdfId);
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: true, Editor: Pdf.PdfReader view } &&
                view.CapturePresenceLocation() is RemotePagePresence { PageNumber: 2 } &&
                Part<Border>(view, "PART_AnnotationCue") is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } &&
                Part<Pdf.PdfAnnotationPane>(view, "PART_PdfAnnotations") is { IsVisible: true } comments &&
                Part<TextBox>(comments, "PART_ReviewText") is { IsReadOnly: true, IsVisible: true, SelectionStart: 2, SelectionLength: 2 } reply &&
                reply.Text == target && VisibleText(comments, "匹配的回复") && VisibleText(comments, "请复核年度预算。") &&
                Find(comments, "保存批注副本") is null, "show the exact read-only PDF reply and its page marker");
            Console.WriteLine("WORKS_SEARCH_PDF_ANNOTATION_OK");
            var compactReader = (Pdf.PdfReader)_model.ActiveTab!.Editor;
            await Until(() => Part<WorkButton>(compactReader, "PART_AnnotationToggle") is { IsCurrent: true } &&
                Part<ComboBox>(compactReader, "PART_PdfReadingTheme") is { IsVisible: true, ActualWidth: >= 100 } &&
                Part<WorkButton>(compactReader, "PART_CopyPageText") is { IsVisible: true, AccessibleName: "复制本页文本" } copy &&
                Part<TextBox>(compactReader, "PART_PdfPage") is { IsVisible: true } number &&
                Math.Abs(copy.TranslatePoint(default, number).Y) < 2, "keep PDF tools together at the minimum window width");
            Console.WriteLine("WORKS_PDF_COMPACT_TOOLS_OK");
            (Width, Height) = originalSize;

            _model.RemoteFilesCommand.Execute(null);
            await Until(() => panel.IsVisible, "return to search");
            service.SearchUnavailable = true;
            field.Text = "会议";
            await Until(() => run.Command.CanExecute(null), "search after return");
            run.Command.Execute(null);
            await Until(() => service.Searches == 4 && status.Text.Contains("搜索暂不可用"), "bounded read retries");
            if (Find(panel, "打开只读快照 ") is not null) throw new InvalidOperationException("Stale search result after outage.");
            _model.NewTextCommand.Execute(null);
            await Until(() => _model.ActiveTab is { Session.IsReadOnly: false, Editor: WordEditor editor } &&
                Part<RichTextBox>(editor, "PART_Text") is not null, "local editor during search outage");
            var local = _model.ActiveTab!;
            var headers = Part<WorkItemsControl>(WorkspaceView, "PART_OpenTabs")!;
            FrameworkElement? CurrentHeader() => headers.ItemContainerGenerator.ContainerFromItem(local) as FrameworkElement;
            bool EntireHeaderVisible()
            {
                if (CurrentHeader() is not { ActualWidth: > 0 } item) return false;
                double x = item.TranslatePoint(default, tabStrip).X;
                return x >= -1 && x + item.ActualWidth <= tabStrip.ViewportWidth + 1;
            }

            await Until(() => local.IsUncreated && !local.IsModifiedFile && EntireHeaderVisible() &&
                tabStrip.HorizontalOffset > 0 && !later.IsEnabled, "show the new document at the right edge");
            double shortWidth = CurrentHeader()!.ActualWidth;
            const string draft = "本地文件照常保存";
            Part<RichTextBox>((WordEditor)local.Editor, "PART_Text")!.Selection.Text = draft;
            if (!local.Editor.TryCommitPendingInput()) throw new InvalidOperationException("Local edit failed.");
            string path = Path.Combine(root, "2027 年度经营预算与项目计划（第一季度）最终版.docx");
            await DocumentStore.SaveFileAsync(local.Session, path);
            local.Document.Rename(Path.GetFileNameWithoutExtension(path));
            await Until(() => !local.HasPendingStorage && CurrentHeader()!.ActualWidth > shortWidth + 10 &&
                EntireHeaderVisible() && !later.IsEnabled && Find(tabStrip, local.CloseTabName) is { ActualWidth: >= 24 },
                "keep the longer saved title and its close button visible");
            await using var reopened = await WordSdk.OpenAsync(path);
            if (WordSdk.GetDocument(reopened).Paragraphs[0].Text != draft || service.Searches != 4)
                throw new InvalidOperationException("Search outage interfered with local editing.");
            Console.WriteLine("WORKS_SEARCH_OUTAGE_OK");

            var wordEditor = (WordEditor)local.Editor;
            var review = Part<WorksSourceReview>(wordEditor, "PART_SourceReview") ?? throw new InvalidOperationException("Missing source review.");
            var access = review.Access ?? throw new InvalidOperationException("Missing source history.");
            var imagePath = Path.Combine(root, "budget.png");
            await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            var picture = new TextPicture(Guid.NewGuid(), Guid.Empty, 90, 56, AlternateText: "预算图")
                { LinkTarget = new Uri(imagePath).AbsoluteUri };
            var body = ((TextDocument)local.Session.Snapshot.Document).Paragraphs[0];
            local.Session.Execute(new SetParagraphPicture(body.Id, picture, 0));
            var initial = local.Session.Snapshot;
            await Until(() => !local.IsUncreated && local.IsModifiedFile && EntireHeaderVisible(), "show the modified file");
            tabStrip.ScrollToHorizontalOffset(0);
            await Until(() => !earlier.IsEnabled && later.IsEnabled && !EntireHeaderVisible(), "browse away from the active tab");
            string savedTitle = local.Title;
            double longWidth = CurrentHeader()!.ActualWidth;
            local.Document.Rename("预算");
            await Until(() => CurrentHeader()!.ActualWidth < longWidth - 10, "shrink an offscreen title");
            local.Document.Rename(savedTitle);
            await Until(() => CurrentHeader()!.ActualWidth >= longWidth - 1, "grow an offscreen title");
            if (tabStrip.HorizontalOffset > 1 || _model.ActiveTab != local)
                throw new InvalidOperationException("Renaming an offscreen document interrupted manual tab browsing.");
            await ScrollTabs(later, forward: true);
            await Until(EntireHeaderVisible, "return to the full modified tab");
            Console.WriteLine("WORKS_TAB_RENAME_OK");
            await Until(() => Find(wordEditor, "插入选项卡") is not null, "insert tab");
            Find(wordEditor, "插入选项卡")!.Command!.Execute("Insert");
            await Until(() => Find(wordEditor, "图片属性")?.Command?.CanExecute(null) == true, "picture properties");
            Find(wordEditor, "图片属性")!.Command!.Execute(null);
            await Until(() => Find(wordEditor, "更新链接图片预览")?.Command?.CanExecute(null) == true &&
                Part<TextBlock>(wordEditor, "PART_PictureSourceLabel")?.Text == "budget.png", "linked picture");
            if (!access.GetHistory().IsEmpty) throw new InvalidOperationException("Selecting a picture read its source.");
            Find(wordEditor, "更新链接图片预览")!.Command!.Execute(null);
            await Until(() => Find(review, "拒绝读取图片") is not null &&
                Part<TextBlock>(review, "PART_SourceAddress")?.Text == imagePath, "approval with resolved path");
            Console.WriteLine("WORKS_SOURCE_PROMPT_OK");
            Find(review, "拒绝读取图片")!.Command!.Execute(null);
            await Until(() => access.GetHistory() is [{ Status: WorksSourceStatus.Denied, ApprovedAt: null }] &&
                Find(wordEditor, "更新链接图片预览")?.Command?.CanExecute(null) == true, "denied read");
            if (local.Session.Snapshot != initial) throw new InvalidOperationException("Deny changed the document.");
            Find(wordEditor, "更新链接图片预览")!.Command!.Execute(null);
            await Until(() => Find(review, "允许读取一次图片") is not null, "allow once");
            Find(review, "允许读取一次图片")!.Command!.Execute(null);
            await Until(() => local.Session.Snapshot.Document is TextDocument current &&
                current.Paragraphs[0].Runs.Any(r => r.Picture?.Id == picture.Id && r.Picture.AssetId != Guid.Empty) &&
                Part<TextBlock>(review, "PART_SourceStatus")?.Text == "已读取", "updated picture and activity");
            await Until(() => Find(review, "查看更早的来源记录") is not null, "source paging");
            Find(review, "查看更早的来源记录")!.Command!.Execute(null);
            await Until(() => Part<TextBlock>(review, "PART_SourceStatus")?.Text == "未授权", "denied activity");
            Find(wordEditor, "更新链接图片预览")!.Command!.Execute(null);
            await Until(() => Find(review, "允许读取一次图片") is not null, "no implicit second grant");
            Find(wordEditor, "关闭图片属性")!.Command!.Execute(null);
            await Until(() => access.GetHistory() is [{ Status: WorksSourceStatus.Canceled },
                { Status: WorksSourceStatus.Completed, ApprovedAt: not null }, { Status: WorksSourceStatus.Denied }],
                "closing a pending review");
            Console.WriteLine("WORKS_SOURCE_REVIEW_OK");

            await VerifyTabMenuAsync();

            service.WritesUnavailable = true;
            var sharedHttp = new HttpClient(service, false) { BaseAddress = endpoint };
            var shared = new WorksSharedDocumentSession(new(sharedHttp, "shared-document"),
                new(service.Shared, DateTimeOffset.UtcNow.AddMinutes(15), "test-ticket", Guid.NewGuid()));
            await _model.OpenTestSharedDocument(new(sharedHttp, shared, _ => Task.FromResult(shared)));
            var tab = _model.ActiveTab!;
            var storage = tab.Document.SharedStorage ?? throw new InvalidOperationException("Missing shared editor.");
            tab.TogglePresence.Execute(null);
            await Until(() => Find(tab.Frame, "开启实时同步") is not null, "sync controls");
            tab.Session.Execute(new ReplaceParagraphs([TextParagraph.Create("等待确认的修订")]));
            Find(tab.Frame, "开启实时同步")!.Command!.Execute(null);
            await Until(() => storage.Offline && tab.SaveLabel == "保存草稿", "automatic offline transition", 47);
            var attempts = service.Attempts;
            if (attempts.Length != 4 || attempts.Distinct().Count() != 1 || !storage.Draft.HasPendingSubmission ||
                !File.Exists(storage.Draft.Path)) throw new InvalidOperationException("Automatic retries did not keep the frozen submission.");
            const string latest = "离线期间继续修改";
            tab.Session.Execute(new ReplaceParagraphs([TextParagraph.Create(latest)]));
            if (!await _model.SaveAsync(tab) || !tab.Session.IsDirty || service.Attempts.Length != 4)
                throw new InvalidOperationException("Local save must not acknowledge a remote revision.");
            var copy = Path.Combine(root, "checkpoint.shared");
            File.Copy(storage.Draft.Path, copy);
            var recovered = await WorksSharedDraft.OpenAsync(copy);
            using (recovered.Draft)
                if (recovered.Session.Snapshot.Document is not TextDocument read || read.Paragraphs[0].Text != latest ||
                    !recovered.Draft.HasPendingSubmission) throw new InvalidOperationException("New edits or original payload lost.");
            Console.WriteLine("WORKS_SHARED_CHECKPOINT_OK");
            service.WritesUnavailable = false;
            await Until(() => Find(tab.Frame, "恢复连接") is not null && Find(tab.Frame, "暂停实时同步") is null &&
                tab.Presence?.PanelTitle == "离线编辑", "resume button");
            Find(tab.Frame, "恢复连接")!.Command!.Execute(null);
            await Until(() => storage.Draft.BaseRevision == 5 && !tab.Session.IsDirty && !storage.IsTransferring, "resume");
            var replayed = service.Attempts;
            if (replayed.Length != 6 || replayed[4] != attempts[0] || replayed[5].Key == attempts[0].Key ||
                replayed[5].Digest == attempts[0].Digest || storage.Draft.HasPendingSubmission ||
                storage.SyncState.State != WorksCircuitState.Ready || File.Exists(storage.Draft.Path))
                throw new InvalidOperationException("Resume did not acknowledge the exact pending and later revisions in order.");
            await Until(() => Find(tab.Frame, "暂停实时同步") is not null && Find(tab.Frame, "离线编辑") is not null,
                "restored collaboration controls");
            Find(tab.Frame, "暂停实时同步")!.Command!.Execute(null);
            Find(tab.Frame, "离线编辑")!.Command!.Execute(null);
            await Until(() => storage.Offline && Find(tab.Frame, "恢复连接") is not null &&
                Find(tab.Frame, "开启实时同步") is null, "manual offline");
            Find(tab.Frame, "恢复连接")!.Command!.Execute(null);
            await Until(() => !storage.Offline && !storage.AutomaticSynchronization && Find(tab.Frame, "开启实时同步") is not null,
                "restore manual mode");
            if (service.Attempts.Length != 6) throw new InvalidOperationException("Manual mode started an upload.");
            Console.WriteLine("WORKS_SHARED_OFFLINE_OK");
            await VerifyDiagramAsync();
            await VerifyNotesAsync();
            exit = 0;

            async Task VerifyNotesAsync()
            {
                _model.NotesCommand.Execute(null);
                await Until(() => _model.CurrentContent is Jalium.Works.Notes.NotesWorkspace
                    { CurrentPageId: not null, CurrentSectionId: not null }, "load notebooks");
                var notes = (Jalium.Works.Notes.NotesWorkspace)_model.CurrentContent;
                WorkButton Button(string name) => Part<WorkButton>(notes, "PART_" + name)!;
                TextBox Field(string name) => Part<TextBox>(notes, "PART_" + name)!;
                await Until(() => Button("NewNote") is { IsVisible: true, ActualWidth: > 20 }, "notes action strip");
                Button("NewNote").PerformClick();
                await Until(() => Field("NewTitle").IsVisible, "new note");
                if (OperatingSystem.IsLinux())
                {
                    await Until(() => Field("NewTitle").IsKeyboardFocused, "new page name focus");
                    await SendVerificationKeysAsync("Escape");
                    await Until(() => Button("NewNote").IsKeyboardFocused && !Field("NewTitle").IsVisible, "restore notes focus");
                    await SendVerificationKeysAsync("ctrl+n");
                    await Until(() => Field("NewTitle").IsKeyboardFocused, "open notes with shortcut");
                }
                const string name = "复核本地笔记";
                Field("NewTitle").Text = name;
                if (OperatingSystem.IsLinux()) await SendVerificationKeysAsync("Return");
                else Button("CreateNote").PerformClick();
                await Until(() => notes.Snapshot!.Nodes.Any(n => n.Id == notes.CurrentPageId && n.Title == name), "commit note");
                var id = notes.CurrentPageId!.Value;
                var section = notes.CurrentSectionId!.Value;
                Button("History").PerformClick();
                await Until(() => Field("VersionName").IsVisible, "notes history");
                Field("VersionName").Text = "初版";
                Button("SaveVersion").PerformClick();
                await Until(() => notes.Snapshot!.History.Any(v => v.PageId == id && v.Label == "初版"), "create notes checkpoint");
                Button("CloseLibrary").PerformClick();
                Button("ManageNote").PerformClick();
                await Until(() => Field("Rename").IsVisible, "rename notes");
                Field("Rename").Text = "修订稿";
                Button("RenameNote").PerformClick();
                await Until(() => notes.Snapshot!.Nodes.Any(n => n.Id == id && n.Title == "修订稿"), "edited note");
                Button("History").PerformClick();
                await Until(() => Button("RestoreEntry").IsVisible, "version preview");
                Button("RestoreEntry").PerformClick();
                await Until(() => notes.Snapshot!.Nodes.Any(n => n.Id == id && n.Title == name) &&
                    notes.Snapshot!.History.Count(v => v.PageId == id) == 2, "restore before rename");
                Button("ManageNote").PerformClick();
                await Until(() => Button("TrashNote").IsVisible, "notes manage");
                Button("TrashNote").PerformClick();
                await Until(() => Button("ConfirmRemoval").IsVisible, "confirm notes removal");
                Button("ConfirmRemoval").PerformClick();
                await Until(() => notes.Snapshot!.Nodes.Any(n => n.Id == id && n.DeletedUtc.HasValue), "remove page");
                Button("RecycleBin").PerformClick();
                await Until(() => Button("RestoreEntry").IsVisible, "notes recycle bin");
                Button("RestoreEntry").PerformClick();
                await Until(() => notes.CurrentPageId == id && notes.Snapshot!.Nodes.Any(n => n.Id == id && !n.DeletedUtc.HasValue),
                    "restore note");
                Button("ProtectSection").PerformClick();
                var secret = Part<PasswordBox>(notes, "PART_SectionPassword")!;
                var repeat = Part<PasswordBox>(notes, "PART_PasswordAgain")!;
                await Until(() => secret.IsVisible && repeat.IsVisible, "notes secret fields");
                string password = Guid.NewGuid().ToString("N");
                secret.Password = repeat.Password = password;
                Button("SectionApply").PerformClick();
                await Until(() => !notes.IsChangingSection && notes.CurrentPageId is null && !secret.IsVisible &&
                    notes.Snapshot!.LockedSections.Any(s => s.SectionId == section), "seal notes");
                if (secret.Password.Length != 0 || repeat.Password.Length != 0 || notes.Snapshot!.History.Any(v => v.PageId == id) ||
                    !Jalium.Works.Notes.NotesSdk.Search(notes.Snapshot!, name).IsEmpty)
                    throw new InvalidOperationException("Locked page or credentials were retained by the workspace.");
                Button("BlankAction").PerformClick();
                await Until(() => secret.IsVisible && !repeat.IsVisible, "unlock notebook");
                secret.Password = password;
                Button("SectionApply").PerformClick();
                await Until(() => !notes.IsChangingSection && !secret.IsVisible &&
                    notes.Snapshot!.UnlockedSections.Contains(section) && notes.Snapshot!.History.Count(v => v.PageId == id) == 2, "unseal notes");
                await notes.FlushAsync();
                using var stored = await Jalium.Works.Notes.NotesSdk.OpenAsync(notes.StoragePath!);
                if (!stored.Snapshot.LockedSections.Any(s => s.SectionId == section) || stored.Snapshot.Nodes.Any(n => n.Id == id))
                    throw new InvalidOperationException("Unlocking notes changed the protected file.");
                Button("CopyNote").PerformClick();
                await Until(() => Button("ExportPackage").IsVisible, "page export choices");
                Button("ExportPackage").PerformClick();
                await Until(() => Button("TransferConfirm").IsVisible, "page package scope preview");
                Button("CloseLibrary").PerformClick();
                var oldRevision = notes.Snapshot!.Revision;
                await notes.ReviewImportAsync("legacy.one", ReadOnlyMemory<byte>.Empty);
                await Until(() => Button("CloseLibrary").IsVisible && !Button("TransferConfirm").IsVisible,
                    "unsupported notebook cannot be imported");
                Button("CloseLibrary").PerformClick();
                await notes.ReviewImportAsync("采购表.html", System.Text.Encoding.UTF8.GetBytes(
                    "<html><body><table><tr><td>供应商</td><td>采购</td></tr><tr><td>园林</td><td>交期已确认</td></tr></table></body></html>"));
                await Until(() => Button("TransferConfirm").IsVisible, "web note preflight");
                if (notes.Snapshot!.Revision != oldRevision) throw new InvalidOperationException("Review wrote into a notebook.");
                Button("TransferConfirm").PerformClick();
                await Until(() => notes.Snapshot!.Revision == oldRevision + 1 &&
                    notes.Snapshot.Objects.Any(o => o.PageId == notes.CurrentPageId && o.Content is Jalium.Works.Notes.NotesTable),
                    "accept web note");
                var layer = Part<FrameworkElement>(notes, "PART_CardLayer")!;
                await Until(() => FindCell(layer) is not null && HitsCell(), "table cell visible through ink layer");
                Find(notes, "缩小笔记画布")!.PerformClick();
                Find(notes, "缩小笔记画布")!.PerformClick();
                Find(notes, "手写画笔")!.PerformClick();
                await Until(() => Find(notes, "手写画笔")!.IsCurrent && !HitsCell(), "ink receives input");
                Find(notes, "编辑笔记卡片")!.PerformClick();
                await Until(HitsCell, "restore cell input at reduced zoom");
                FindCell(layer)!.Text = "采购单位";
                await notes.FlushAsync();
                if (!notes.Snapshot!.Objects.Any(o => o.PageId == notes.CurrentPageId &&
                    o.Content is Jalium.Works.Notes.NotesTable t && t.Rows[0][0] == "采购单位"))
                    throw new InvalidOperationException("Edited notes cell was not committed.");

                bool HitsCell()
                {
                    if (FindCell(layer) is not { } cell) return false;
                    var point = cell.TranslatePoint(new(20, cell.ActualHeight / 2), notes);
                    for (var node = notes.InputHitTest(point) as DependencyObject; node is not null;
                        node = VisualTreeHelper.GetParent(node))
                        if (node == cell) return true;
                    return false;
                }

                static TextBox? FindCell(DependencyObject node)
                {
                    if (node is TextBox { Text: "供应商", IsVisible: true, ActualWidth: > 24, ActualHeight: > 5 } cell)
                        return cell;
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        if (FindCell(VisualTreeHelper.GetChild(node, i)!) is { } found) return found;
                    return null;
                }
                Console.WriteLine("WORKS_NOTES_TRANSFER_UI_OK");

                var device = new VerificationAudio();
                notes.AudioDevice = device;
                Button("Voice").PerformClick();
                await Until(() => Button("VoiceBegin").IsVisible, "audio input consent");
                if (device.Starts != 0) throw new InvalidOperationException("Microphone opened without consent.");
                Button("VoiceBegin").PerformClick();
                await Until(() => notes.IsRecording && Button("VoiceStop").IsVisible, "start synthetic input");
                Button("VoiceStop").PerformClick();
                await Until(() => !notes.IsRecording && notes.HasPendingRecording && Button("VoiceInsert").IsVisible, "review audio");
                Button("CloseLibrary").PerformClick();
                await Until(() => Button("VoiceKeep").IsVisible, "recording loss warning");
                Button("VoiceKeep").PerformClick();
                await Until(() => Button("VoiceStart").IsVisible, "keep recording");
                var seek = Part<Slider>(notes, "PART_VoiceSeek")!;
                seek.Value = 250;
                Button("VoiceStart").PerformClick();
                seek.Value = 750;
                Button("VoiceEnd").PerformClick();
                Button("VoiceToggle").PerformClick();
                await Until(() => device.Played.HasValue, "preview synthetic interval");
                if (device.Played != (TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500)))
                    throw new InvalidOperationException("The player received the wrong recording interval.");
                Button("VoiceTranscript").PerformClick();
                Field("VoiceText").Text = "供应商复核完成";
                Button("AddCue").PerformClick();
                Button("VoiceInsert").PerformClick();
                await Until(() => !notes.HasPendingRecording && !Button("VoiceInsert").IsVisible, "save time note");
                await notes.FlushAsync();
                var note = Jalium.Works.Notes.NotesSdk.Search(notes.Snapshot!, "供应商复核完成").Single();
                var audio = Jalium.Works.Notes.NotesSdk.OpenRecording(notes.Snapshot!, note.Target.ObjectId!.Value);
                if (note.Kind != Jalium.Works.Notes.NotesSearchKind.Transcript || audio.Excerpt(note.ItemIndex!.Value).FrameCount != 16000)
                    throw new InvalidOperationException("Editing or saving changed a recording marker.");
                Console.WriteLine("WORKS_NOTES_AUDIO_UI_OK");
                Find(notes, "添加文字笔记")!.PerformClick();
                await Until(() => CurrentParagraph(notes) is not null, "new paragraph focus");
                var field = CurrentParagraph(notes)!;
                field.Text = "核对十月承运清单";
                field.Select(2, 0);
                await Until(() => Jalium.Works.Notes.NotesSdk.Search(notes.Snapshot!, field.Text).Length == 1, "paragraph autosave");
                if (!field.IsKeyboardFocused || field.CaretIndex != 2)
                    throw new InvalidOperationException("Autosave interrupted text editing.");
                Find(notes, "待办")!.PerformClick();
                await Until(() => Find(notes, "标记为完成，核对十月") is not null, "format task");
                Find(notes, "标记为完成，核对十月")!.PerformClick();
                await notes.FlushAsync();
                var textId = Jalium.Works.Notes.NotesSdk.Search(notes.Snapshot!, "十月承运").Single().Target.ObjectId!.Value;
                var data = Jalium.Works.Notes.NotesSdk.ExportTextFragment(notes.Snapshot!, textId);
                if (!data.Text.Contains("[x] 核对十月承运清单", StringComparison.Ordinal))
                    throw new InvalidOperationException("Task editing lost its state.");
                if (!Button("CollapseText").IsVisible) Find(notes, "展开编辑文字卡")!.PerformClick();
                await Until(() => Button("CollapseText").IsVisible && CurrentParagraph(notes)?.Text == "核对十月承运清单",
                    "expanded card focus");
                Button("CollapseText").PerformClick();
                await Until(() => !Button("CollapseText").IsVisible && CurrentParagraph(notes) is not null, "resume paragraph");
                Console.WriteLine("WORKS_NOTES_TEXT_UI_OK");

                static TextBox? CurrentParagraph(DependencyObject node)
                {
                    if (node is TextBox { IsVisible: true, IsKeyboardFocused: true, AcceptsReturn: true } field) return field;
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                        if (CurrentParagraph(VisualTreeHelper.GetChild(node, i)!) is { } focused) return focused;
                    return null;
                }
                Console.WriteLine("WORKS_NOTES_DESKTOP_OK");
            }

            async Task VerifyDiagramAsync()
            {
                var drawingSize = (Width, Height);
                _model.VisioCommand.Execute(null);
                await Until(() => _model.CurrentContent is Jalium.Works.Visio.VisioWorkspace { Session: not null }, "load diagram");
                var drawing = (Jalium.Works.Visio.VisioWorkspace)_model.CurrentContent;
                var session = drawing.Session!;
                var starter = session.Current.Pages[0];
                var basis = starter.Shapes.Single(item => item.Label == "核对预算");
                await Until(() => Part<FrameworkElement>(drawing, "PART_DrawingPage") is { ActualWidth: > 200 } &&
                    Find(drawing, basis.Label) is { ActualHeight: > 15 }, "diagram geometry");
                var inspectorToggle = Part<WorkButton>(drawing, "PART_InspectorToggle")!;
                if (!inspectorToggle.IsCurrent) inspectorToggle.PerformClick();
                await Until(() => Part<TextBox>(drawing, "PART_Label")!.IsVisible, "open diagram properties");
                Find(drawing, basis.Label)!.PerformClick();
                await Until(() => drawing.SelectionId == basis.Id, "select shape");
                var labelBox = Part<TextBox>(drawing, "PART_Label")!;
                if (labelBox.Text != basis.Label) throw new InvalidOperationException("Invalid diagram inspector value.");
                labelBox.Text = "核对项目预算";
                await Until(() => drawing.HasUnappliedChanges && Part<WorkButton>(drawing, "PART_Apply")!.IsEnabled, "diagram draft");
                Part<WorkButton>(drawing, "PART_Apply")!.PerformClick();
                await Until(() => session.Current.Revision == 1 && !drawing.IsSaving && !drawing.HasUnappliedChanges, "apply label");
                if (session.Current.Pages[0].Shapes.Single(s => s.Id == basis.Id).Label != "核对项目预算")
                    throw new InvalidOperationException("Diagram label not committed.");
                Part<WorkButton>(drawing, "PART_Connect")!.PerformClick();
                await Until(() => Find(drawing, "部门审批") is not null, "diagram target");
                Find(drawing, "部门审批")!.PerformClick();
                await Until(() => session.Current.Revision == 2 && !drawing.IsSaving, "connect two shapes");
                if (session.Current.Pages[0].Connectors[^1].From.ShapeId != basis.Id ||
                    session.Current.Pages[0].Connectors.Length != starter.Connectors.Length + 1)
                    throw new InvalidOperationException("Diagram connector lost its source.");
                await Until(() => Find(drawing, "核对项目预算") is not null, "shape after connector update");
                var realized = Find(drawing, "核对项目预算");
                (Width, Height) = (1010, 676);
                await Until(() => Part<FrameworkElement>(drawing, "PART_DrawingPage")!.ActualWidth is > 200 and < 930, "compact diagram");
                if (!ReferenceEquals(realized, Find(drawing, "核对项目预算")))
                    throw new InvalidOperationException("Resizing the diagram replaced a realized shape.");
                Part<WorkButton>(drawing, "PART_NewPage")!.PerformClick();
                await Until(() => Find(drawing, "跨职能泳道") is not null, "diagram templates");
                if (OperatingSystem.IsLinux())
                {
                    await Until(() => Part<WorkButton>(drawing, "PART_BlankPage")!.IsKeyboardFocused, "focus blank template");
                    await SendVerificationKeysAsync("Escape");
                    await Until(() => Part<WorkButton>(drawing, "PART_NewPage")!.IsKeyboardFocused &&
                        !Part<WorkButton>(drawing, "PART_BlankPage")!.IsVisible, "close diagram templates and restore focus");
                    await SendVerificationKeysAsync("Return");
                    await Until(() => Find(drawing, "跨职能泳道") is not null, "reopen diagram templates");
                }
                Find(drawing, "跨职能泳道")!.PerformClick();
                await Until(() => session.Current.Pages.Length == 2 && !drawing.IsSaving, "new diagram page");
                if (drawing.CurrentPageId != session.Current.Pages[1].Id) throw new InvalidOperationException("Incorrect active diagram page.");
                Part<WorkButton>(drawing, "PART_Undo")!.PerformClick();
                await Until(() => session.Current.Pages.Length == 1 && !drawing.IsSaving, "undo diagram page");
                Part<WorkButton>(drawing, "PART_Redo")!.PerformClick();
                await Until(() => session.Current.Pages.Length == 2 && !drawing.IsSaving, "redo diagram page");
                (Width, Height) = drawingSize;
                if (drawing.CurrentPageId != starter.Id) Find(drawing, starter.Name)!.PerformClick();
                await Until(() => Find(drawing, "核对项目预算") is not null, "return to flowchart");
                // A small work area can keep the workspace compact even at its restored size.
                if (!inspectorToggle.IsCurrent) inspectorToggle.PerformClick();
                await Until(() => labelBox.IsVisible, "reopen compact diagram properties");
                Find(drawing, "核对项目预算")!.PerformClick();
                Part<WorkButton>(drawing, "PART_Data")!.PerformClick();
                var fieldName = Part<TextBox>(drawing, "PART_FieldName")!;
                await Until(() => fieldName.IsVisible && fieldName.ActualWidth > 80, "shape data editor");
                fieldName.Text = "数量";
                Part<TextBox>(drawing, "PART_FieldValue")!.Text = "6";
                await Until(() => drawing.HasUnappliedChanges, "edit shape field");
                Part<WorkButton>(drawing, "PART_Apply")!.PerformClick();
                await Until(() => !drawing.IsSaving && Find(drawing, "数量") is not null, "save shape field");
                Part<WorkButton>(drawing, "PART_Properties")!.PerformClick();
                var widthBox = Part<TextBox>(drawing, "PART_Width")!;
                await Until(() => widthBox.IsVisible, "diagram dimensions");
                widthBox.Text = "=Prop.数量 * 20";
                await Until(() => drawing.HasUnappliedChanges, "edit shape formula");
                Part<WorkButton>(drawing, "PART_Apply")!.PerformClick();
                await Until(() => !drawing.IsSaving && Budget().Width == 120 && !drawing.HasUnappliedChanges, "shape formula result");
                Part<WorkButton>(drawing, "PART_Data")!.PerformClick();
                await Until(() => Find(drawing, "数量") is not null, "shape field selector");
                Find(drawing, "数量")!.PerformClick();
                var valueBox = Part<TextBox>(drawing, "PART_FieldValue")!;
                await Until(() => valueBox.Text == "6", "load shape field");
                valueBox.Text = "7";
                await Until(() => drawing.HasUnappliedChanges, "change shape field");
                if (OperatingSystem.IsLinux())
                {
                    valueBox.Focus();
                    await SendVerificationKeysAsync("ctrl+Return");
                }
                else Part<WorkButton>(drawing, "PART_Apply")!.PerformClick();
                await Until(() => !drawing.IsSaving && Budget().Width == 140, "edited data drives width");
                Console.WriteLine("WORKS_VISIO_FIELDS_OK");
                Part<WorkButton>(drawing, "PART_Properties")!.PerformClick();
                if (OperatingSystem.IsLinux())
                {
                    var page = Part<FrameworkElement>(drawing, "PART_DrawingPage")!;
                    page.Focus();
                    await SendVerificationKeysAsync("Right");
                    await Until(() => !drawing.IsSaving && Budget().X == basis.X + 1, "move diagram with keyboard");
                    await SendVerificationKeysAsync("ctrl+z");
                    await Until(() => !drawing.IsSaving && Budget().X == basis.X, "undo shape motion");
                    await SendVerificationKeysAsync("F2");
                    await Until(() => labelBox.IsKeyboardFocused, "focus shape label");
                    labelBox.Text = "临时编辑";
                    await Until(() => drawing.HasUnappliedChanges, "shape label draft");
                    await SendVerificationKeysAsync("Escape");
                    await Until(() => !drawing.HasUnappliedChanges && labelBox.Text == "核对项目预算", "cancel shape draft");
                    await Until(() => Find(drawing, "核对项目预算") is { ActualHeight: > 20 }, "locate shape for drag");
                    await DragDiagramAsync(Find(drawing, "核对项目预算")!, true);
                    await Until(() => Part<TextBlock>(drawing, "PART_DrawingStatus")!.Text == "已取消拖动", "cancel shape drag");
                    if (Budget().X != basis.X || Budget().Y != basis.Y) throw new InvalidOperationException("Escape committed a shape move.");
                    await DragDiagramAsync(Find(drawing, "核对项目预算")!, false);
                    await Until(() => !drawing.IsSaving && Budget().Y < basis.Y - 8, "drag shape on canvas");
                    if (session.Current.Pages[0].Connectors[^1].From.ShapeId != basis.Id)
                        throw new InvalidOperationException("A drag disconnected the shape.");
                    Console.WriteLine("WORKS_VISIO_GESTURES_OK");
                }
                Find(drawing, "核对项目预算")!.PerformClick();
                Part<WorkButton>(drawing, "PART_Data")!.PerformClick();
                var table = Jalium.Works.Visio.DiagramTable.Parse("进度.csv", "单号,数量,达标率\n采购-001,4,71\n采购-002,7,92");
                drawing.PreviewTable(table);
                var sourceKey = Part<TextBox>(drawing, "PART_TableKey")!;
                var attach = Part<WorkButton>(drawing, "PART_Bind")!;
                await Until(() => sourceKey.IsVisible && Find(drawing, "达标率") is not null, "display data preview");
                if (attach.IsEnabled) throw new InvalidOperationException("Linking to an existing shape field would overwrite it.");
                sourceKey.Text = "002";
                await Until(() => Find(drawing, "采购-001") is null && Find(drawing, "采购-002") is not null, "find exact diagram row");
                Find(drawing, "达标率")!.PerformClick();
                await Until(() => attach.IsEnabled && Part<TextBox>(drawing, "PART_Destination")!.Text == "达标率", "inspect selected column");
                attach.PerformClick();
                await Until(() => !drawing.IsSaving && !sourceKey.IsVisible && Budget().Fields.Length == 2 &&
                    Part<WorkButton>(drawing, "PART_Unlink")!.IsVisible, "associate a diagram field");
                if (Budget().Fields[1] is not { Value: "92", Link.Key: "采购-002" })
                    throw new InvalidOperationException("Mapped diagram row changed.");
                Part<WorkButton>(drawing, "PART_Indicator")!.PerformClick();
                await Until(() => Part<TextBox>(drawing, "PART_Low")!.IsVisible, "set shape data range");
                Part<TextBox>(drawing, "PART_Low")!.Text = "70";
                Part<TextBox>(drawing, "PART_High")!.Text = "85";
                Part<WorkButton>(drawing, "PART_ApplyIndicator")!.PerformClick();
                await Until(() => !drawing.IsSaving && Budget().Indicator is { Low: 70, High: 85 }, "set data graphic");
                Part<WorkButton>(drawing, "PART_Unlink")!.PerformClick();
                await Until(() => !drawing.IsSaving && Budget().Fields[1].Link is null && Budget().Fields[1].Value == "92",
                    "unlink the shape and retain its value");
                Part<WorkButton>(drawing, "PART_Undo")!.PerformClick();
                await Until(() => !drawing.IsSaving && Budget().Fields[1].Link?.Source == "进度.csv", "undo unlink");
                Console.WriteLine("WORKS_VISIO_TABLE_OK");
                Part<WorkButton>(drawing, "PART_Review")!.PerformClick();
                var comment = Part<TextBox>(drawing, "PART_Comment")!;
                await Until(() => comment.IsVisible && comment.ActualWidth > 120, "open diagram review");
                Part<TextBox>(drawing, "PART_Author")!.Text = "陈程";
                comment.Text = "请补上本季度的预算明细。";
                await Until(() => drawing.HasUnappliedChanges && Part<WorkButton>(drawing, "PART_Post")!.IsEnabled, "diagram comment draft");
                Part<WorkButton>(drawing, "PART_Post")!.PerformClick();
                await Until(() => !drawing.IsSaving && Find(drawing, "回复批注") is not null, "post a diagram comment");
                Find(drawing, "回复批注")!.PerformClick();
                await Until(() => comment.IsKeyboardFocused, "focus a diagram reply");
                Part<TextBox>(drawing, "PART_Author")!.Text = "何雨";
                comment.Text = "已与采购清单核对。";
                await Until(() => drawing.HasUnappliedChanges, "draft a diagram reply");
                if (OperatingSystem.IsLinux()) await SendVerificationKeysAsync("ctrl+Return");
                else Part<WorkButton>(drawing, "PART_Post")!.PerformClick();
                await Until(() => !drawing.IsSaving && session.Current.Pages[0].Comments.Length == 2, "post a diagram reply");
                var discussion = session.Current.Pages[0].Comments;
                if (discussion[0].TargetId != basis.Id || discussion[1].ReplyTo != discussion[0].Id)
                    throw new InvalidOperationException("Thread is incorrectly anchored.");
                Find(drawing, "解决")!.PerformClick();
                await Until(() => !drawing.IsSaving && Find(drawing, "重新打开") is not null, "resolve a diagram comment");
                Part<WorkButton>(drawing, "PART_Changes")!.PerformClick();
                var issuedCopy = Jalium.Works.Visio.VisioSdk.CreateReviewCopy(session.Current, starter.Id);
                var other = starter.Shapes[0];
                var returnedCopy = Jalium.Works.Visio.VisioSdk.Move(issuedCopy, starter.Id, other.Id, new(48, 144));
                returnedCopy = Jalium.Works.Visio.VisioSdk.AddComment(returnedCopy, starter.Id, other.Id, "苏雪", "建议提前发起申请。", DateTimeOffset.UtcNow);
                drawing.PreviewReview(issuedCopy, returnedCopy);
                var merge = Part<WorkButton>(drawing, "PART_Merge")!;
                await Until(() => merge.IsVisible && !merge.IsEnabled, "block ungranted movement in a review");
                Part<WorkButton>(drawing, "PART_Positions")!.PerformClick();
                await Until(() => merge.IsEnabled, "authorize diagram positions");
                merge.PerformClick();
                await Until(() => !drawing.IsSaving && session.Current.Pages[0].Comments.Length == 3 &&
                    session.Current.Pages[0].Shapes[0].X == 48, "merge authorized positions and comments");
                Part<WorkButton>(drawing, "PART_Undo")!.PerformClick();
                await Until(() => !drawing.IsSaving && session.Current.Pages[0].Comments.Length == 2 &&
                    session.Current.Pages[0].Shapes[0].X == other.X, "undo the complete diagram review");
                Console.WriteLine("WORKS_VISIO_REVIEW_OK");
                var beforePreview = session.Current;
                var sourceFolder = Directory.CreateTempSubdirectory("works-visio-preview-");
                try
                {
                    string sourcePath = Path.Combine(sourceFolder.FullName, "采购 · 归档.vsdm");
                    byte[] sourcePackage = VisioPackageFixture.Drawing(macro: true);
                    await File.WriteAllBytesAsync(sourcePath, sourcePackage);
                    await _model.OpenPathAsync(sourcePath);
                    var accept = Part<WorkButton>(drawing, "PART_AcceptImport")!;
                    var saveCopy = Part<WorkButton>(drawing, "PART_SaveImport")!;
                    var nextPage = Part<WorkButton>(drawing, "PART_ImportNext")!;
                    var previous = Part<WorkButton>(drawing, "PART_ImportPrevious")!;
                    var current = Part<TextBlock>(drawing, "PART_ImportPage")!;
                    await Until(() => accept.IsVisible && !accept.IsCurrent && saveCopy.IsVisible && !saveCopy.IsEnabled &&
                        nextPage.IsEnabled && !previous.IsEnabled && current.Text.Contains("采购", StringComparison.Ordinal) &&
                        Part<FrameworkElement>(drawing, "PART_ImportPreview")!.ActualWidth > 100, "diagram import and loss review");
                    if (OperatingSystem.IsLinux()) await SendVerificationKeysAsync("alt+Right");
                    else nextPage.PerformClick();
                    await Until(() => !nextPage.IsEnabled && previous.IsEnabled &&
                        current.Text.Contains("备用", StringComparison.Ordinal), "next page of imported drawing");
                    previous.PerformClick();
                    accept.PerformClick();
                    await Until(() => nextPage.IsEnabled && !previous.IsEnabled && accept.IsCurrent && saveCopy.IsEnabled,
                        "confirm diagram import limitations");
                    accept.PerformClick();
                    await Until(() => !saveCopy.IsEnabled, "revoke diagram import confirmation");
                    if (OperatingSystem.IsLinux()) await SendVerificationKeysAsync("Escape");
                    else Part<WorkButton>(drawing, "PART_ClosePanel")!.PerformClick();
                    await Until(() => !accept.IsVisible && (!OperatingSystem.IsLinux() ||
                        Part<WorkButton>(drawing, "PART_OpenDrawing")!.IsKeyboardFocused), "close import and restore focus");
                    var unchanged = await File.ReadAllBytesAsync(sourcePath);
                    if (!sourcePackage.SequenceEqual(unchanged) || drawing.Session != session ||
                        session.Current != beforePreview || Directory.EnumerateFiles(sourceFolder.FullName).Count() != 1)
                        throw new InvalidOperationException("Import preview modified a file or replaced the active drawing.");
                    string legacy = Path.Combine(sourceFolder.FullName, "旧图示.vsd");
                    await File.WriteAllBytesAsync(legacy, [0, 1, 2]);
                    await drawing.PreviewMigrationAsync(legacy);
                    await Until(() => Part<WorkButton>(drawing, "PART_Report")!.IsVisible && !saveCopy.IsVisible &&
                        !accept.IsVisible && !nextPage.IsVisible, "blocked legacy drawing still offers a report");
                    Part<WorkButton>(drawing, "PART_ClosePanel")!.PerformClick();
                    await Until(() => !Part<WorkButton>(drawing, "PART_Report")!.IsVisible, "release import preview");
                    Console.WriteLine("WORKS_VISIO_IMPORT_OK");
                }
                finally { sourceFolder.Delete(true); }
                var reopened = await Jalium.Works.Visio.VisioSdk.OpenAsync(session.StoragePath!);
                if (!Jalium.Works.Visio.VisioSdk.Serialize(reopened.Current).SequenceEqual(Jalium.Works.Visio.VisioSdk.Serialize(session.Current)))
                    throw new InvalidOperationException("Diagram storage differs from the visible revision.");
                Console.WriteLine("WORKS_VISIO_DESKTOP_OK");

                Jalium.Works.Visio.DiagramShape Budget() => session.Current.Pages[0].Shapes.Single(s => s.Id == basis.Id);

                async Task DragDiagramAsync(WorkButton shape, bool cancel)
                {
                    await Task.Delay(450);
                    var grab = shape.TranslatePoint(new(shape.ActualWidth / 2, shape.ActualHeight / 2), this);
                    string id = ((nuint)Handle).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    string Px(double value) => Math.Round(value * DpiScale).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await Pointer("mousemove", "--window", id, Px(grab.X), Px(grab.Y), "mousedown", "1");
                    try
                    {
                        await Task.Delay(100);
                        await Pointer("mousemove", "--window", id, Px(grab.X), Px(grab.Y - 15));
                        await Until(() => Part<FrameworkElement>(drawing, "PART_Ghost")!.IsVisible, "shape drag preview");
                        await Pointer("mousemove", "--window", id, Px(grab.X), Px(grab.Y - 54));
                        await Task.Delay(100);
                        if (cancel)
                        {
                            // xdotool --clearmodifiers releases a held X11 button before the key arrives.
                            await Pointer("key", "Escape");
                            await Until(() => !drawing.IsMouseCaptured && !Part<FrameworkElement>(drawing, "PART_Ghost")!.IsVisible,
                                "cancel the diagram preview while the pointer is still down");
                        }
                    }
                    finally { await Pointer("mouseup", "1"); }

                    static async Task Pointer(params string[] args)
                    {
                        var info = new ProcessStartInfo("xdotool") { UseShellExecute = false };
                        foreach (string arg in args) info.ArgumentList.Add(arg);
                        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to test the diagram pointer.");
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
                        if (process.ExitCode != 0) throw new InvalidOperationException("Could not dispatch diagram pointer input.");
                    }
                }
            }

            async Task ScrollTabs(WorkButton button, bool forward)
            {
                for (int i = 0; i < originalOrder.Length && button.IsEnabled; i++)
                {
                    double before = tabStrip.HorizontalOffset;
                    button.PerformClick();
                    await Until(() => (tabStrip.HorizontalOffset - before) * (forward ? 1 : -1) > 0.5,
                        "scroll to the adjacent document title");
                    await Task.Delay(70);
                }
                if (button.IsEnabled) throw new InvalidOperationException("A tab navigation button stayed enabled at its limit.");
            }

            async Task OpenResult(DocumentSession model, DocumentKind kind, RemoteSearchLocation target, Guid? remoteId = null)
            {
                _model.RemoteFilesCommand.Execute(null);
                await Until(() => ReferenceEquals(files, _model.CurrentContent), "file space navigation");
                using var data = new MemoryStream();
                var format = kind == DocumentKind.Pdf ? DocumentFormat.Pdf : DocumentFormat.Works;
                await DocumentStore.WriteCopyAsync(model, data, format);
                var revision = version with { ModelId = model.Snapshot.Document.Id, Bytes = data.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(data.ToArray())), Format = format,
                    Name = kind == DocumentKind.Pdf ? "预算审阅.pdf" : $"{kind}.jwork" };
                var snapshot = new RemoteDocument(remoteId ?? Guid.NewGuid(), revision.Name, kind, RemoteDocumentRole.Reader, revision, []);
                data.Position = 0;
                await _model.OpenSearchSnapshotAsync(files, data, snapshot,
                    new(snapshot.Id, revision.Revision, revision.ModelId, target), CancellationToken.None);
            }

            async Task VerifyTabMenuAsync()
            {
                var before = _model.Tabs.ToArray();
                var snapshot = local.Session.Snapshot;
                var launcher = Part<WorkButton>(WorkspaceView, "PART_MoreTabsButton")!;
                var filter = Part<TextBox>(WorkspaceView, "PART_TabMenuFilter")!;
                var viewport = Part<ScrollViewer>(WorkspaceView, "PART_TabMenuScroll")!;
                var items = Part<WorkItemsControl>(WorkspaceView, "PART_TabMenuItems")!;
                var exitButton = Part<WorkButton>(WorkspaceView, "PART_TabExit")!;
                launcher.PerformClick();
                await Until(() => filter.IsKeyboardFocused && viewport.IsVisible && viewport.ScrollableHeight > 0 &&
                    _model.MenuTabs.SequenceEqual(before) && VisibleText(viewport, local.ViewTitle) &&
                    VisibleText(viewport, local.TabSaveState), "reveal the active document and its storage state");
                filter.Text = "没有这个文档";
                await Until(() => _model.MenuTabs.Count == 0 && VisibleText(WorkspaceView, "没有匹配的标签"),
                    "explain an empty document filter");
                (Width, Height) = (1010, 676);
                filter.Text = "2027 docx 未保存";
                await Until(() => ActualWidth <= 1030 && _model.MenuTabs is [var match] && match == local &&
                    Find(items, local.TabDescription) is { ActualWidth: > 260 } && VisibleText(viewport, local.TabDetail) &&
                    exitButton.TranslatePoint(default, WorkspaceView).Y + exitButton.ActualHeight <= WorkspaceView.ActualHeight + 1,
                    "match the title, format and pending state at compact width");
                filter.Text = Path.GetFileName(Path.GetDirectoryName(path))!;
                await Until(() => _model.MenuTabs.Contains(local), "find the document by its containing folder");
                filter.Text = "pdf";
                await Until(() => _model.MenuTabs.Count >= 2 && _model.MenuTabs.All(item => item.Kind == DocumentKind.Pdf) &&
                    Find(items, _model.MenuTabs[0].TabDescription) is not null, "filter the tab list without switching documents");
                if (_model.MenuTabs.Select(item => item.TabDetail).Distinct().Count() < 2)
                    throw new InvalidOperationException("The matching PDF page and annotation have indistinguishable rows.");
                var target = _model.MenuTabs[0];
                if (OperatingSystem.IsLinux())
                {
                    await SendVerificationKeysAsync("Down");
                    await Until(() => Find(items, target.TabDescription)?.IsKeyboardFocused == true,
                        "focus the first matching document with the down arrow");
                    await SendVerificationKeysAsync("Return");
                }
                else Find(items, target.TabDescription)!.PerformClick();
                await Until(() => _model.ActiveTab == target && !_model.MoreTabMenuOpen && !filter.IsVisible,
                    "activate the selected read-only document");
                launcher.PerformClick();
                await Until(() => filter.IsKeyboardFocused && filter.Text.Length == 0 && _model.MenuTabs.SequenceEqual(before) &&
                    exitButton.TranslatePoint(default, WorkspaceView).Y + exitButton.ActualHeight <= WorkspaceView.ActualHeight + 1,
                    "clear the filter and expose actions after reopening");
                if (OperatingSystem.IsLinux())
                {
                    await SendVerificationKeysAsync("Escape");
                    await Until(() => launcher.IsKeyboardFocused && !_model.MoreTabMenuOpen, "return focus to the menu launcher");
                    await SendVerificationKeysAsync("ctrl+Tab");
                    var neighbor = before[(Array.IndexOf(before, target) + 1) % before.Length];
                    await Until(() => _model.ActiveTab == neighbor, "cycle to the next open tab");
                    await SendVerificationKeysAsync("ctrl+shift+Tab");
                    await Until(() => _model.ActiveTab == target, "cycle back to the prior tab");
                }
                else launcher.PerformClick();
                _model.SelectTab(local);
                (Width, Height) = originalSize;
                await Until(() => _model.ActiveTab == local && EntireHeaderVisible(), "return to the local document");
                if (!before.SequenceEqual(_model.Tabs) || snapshot.Revision != local.Session.Snapshot.Revision ||
                    service.Searches != 4 || !local.IsModifiedFile)
                    throw new InvalidOperationException("Tab browsing modified document state, reordered tabs or invoked the remote service.");
                Console.WriteLine("WORKS_TAB_MENU_OK");
            }

            async Task Until(Func<bool> condition, string phase, int seconds = 12)
            {
                var timer = Stopwatch.StartNew();
                while (!condition())
                {
                    if (timer.Elapsed.TotalSeconds > seconds)
                        throw new TimeoutException($"{phase} searches={service.Searches} writes={service.Attempts.Length} " +
                            $"tab={_model.ActiveTab?.FileStatus} sync={_model.ActiveTab?.Presence?.SynchronizationStatus}");
                    await Task.Delay(70);
                }
            }
        }
        catch (Exception error) { Console.Error.WriteLine($"Service recovery verification failed: {error}"); }
        Application.Current!.Shutdown(exit);

        static T? Part<T>(Control root, string part) where T : class => root.Template?.FindName(part, root) as T;
        static bool AnchorVisible(CellGrid grid)
        {
            var cell = grid.BoundsFor(grid.Anchor);
            var view = grid.ContentViewport;
            return !cell.IsEmpty && !view.IsEmpty && cell.X >= view.X - 1 && cell.Right <= view.Right + 1 &&
                cell.Y >= view.Y - 1 && cell.Bottom <= view.Bottom + 1;
        }

        static bool VisibleText(FrameworkElement viewport, string text)
        {
            return viewport.IsVisible && FindText(viewport);
            bool FindText(DependencyObject node)
            {
                if (node is TextBlock { IsVisible: true, ActualHeight: > 0, ActualWidth: > 0 } label && label.Text == text)
                {
                    double y = label.TranslatePoint(default, viewport).Y;
                    return y >= -1 && y + label.ActualHeight <= viewport.ActualHeight + 1;
                }
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (VisualTreeHelper.GetChild(node, i) is { } child && FindText(child)) return true;
                return false;
            }
        }
        static WorkButton? Find(DependencyObject item, string label)
        {
            if (item is WorkButton { IsVisible: true, ActualWidth: > 0 } button &&
                button.AccessibleName?.StartsWith(label, StringComparison.Ordinal) == true) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
                if (Find(VisualTreeHelper.GetChild(item, i)!, label) is { } match) return match;
            return null;
        }
    }

    // This handler never opens a socket. It deliberately returns one inaccessible hit and an
    // ambiguous write failure so the real client, templates and on-disk draft protocol run together.
    private sealed class TestStorage(RemoteDocument document, RemoteSearchLocation location, byte[] content, Guid owner,
        string excerpt, RemoteSearchLocation second, string purchase) : HttpMessageHandler
    {
        internal Guid Organization { get; } = Guid.NewGuid();
        private readonly Guid _current = Guid.NewGuid(), _meetingRoom = Guid.NewGuid();
        internal int Logouts;
        private readonly object _gate = new();
        private RemoteDocumentVersion _head = document.CurrentVersion;
        private readonly List<(string Key, string Digest)> _attempts = [];
        internal volatile bool SearchUnavailable, WritesUnavailable;
        internal int Searches, Excerpts;
        internal RemoteDocumentVersion Head { get { lock (_gate) return _head; } }
        internal (string Key, string Digest)[] Attempts { get { lock (_gate) return [.. _attempts]; } }
        internal RemoteSharedDocument Shared => new(document.Id, document.Name, document.Kind, RemoteLinkAccess.Edit, true, Head);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var json = WorksProtocolJson.Default;
            if (path == "/v1/sessions" && request.Method == HttpMethod.Get)
            {
                var now = DateTimeOffset.UtcNow;
                var current = new RemoteDevice(_current, "设计工作站", true, true, now.AddMinutes(-12), now, now.AddHours(7));
                var room = new RemoteDevice(_meetingRoom, "会议室电脑", true, true, now.AddHours(-3), now.AddMinutes(-7), now.AddHours(3));
                return Reply(new RemoteDeviceDirectory(Organization, owner, _current, Logouts == 0 ? [current, room] : [current]),
                    json.RemoteDeviceDirectory);
            }
            if (path.StartsWith("/v1/sessions/", StringComparison.Ordinal))
            {
                if (request.Method != HttpMethod.Delete || path != $"/v1/sessions/{_meetingRoom:D}")
                    throw new InvalidOperationException("The wrong device was selected for logout.");
                Interlocked.Increment(ref Logouts);
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/search", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Searches);
                if (SearchUnavailable) return new(HttpStatusCode.ServiceUnavailable);
                var hit = new RemoteDocumentSearchHit(document.Id, Head.Revision, document.Name, document.Kind,
                    RemoteSearchField.Content, location, "管理会议记录 · 本周完成年度预算复核");
                var next = hit with { Location = second, Snippet = "采购预算已按批次分配" };
                return Reply(new RemoteDocumentSearchResult([hit, next, hit with { DocumentId = Guid.NewGuid(),
                    Name = "hidden.jwork", Snippet = "private" }], false, false), json.RemoteDocumentSearchResult);
            }
            if (path.EndsWith("/search/excerpts", StringComparison.Ordinal))
            {
                int visit = Interlocked.Increment(ref Excerpts);
                var selection = await request.Content!.ReadFromJsonAsync(json.RemoteExcerptRequest, token);
                RemoteSearchLocation[] expected = visit == 1 ? [second, location] : [location];
                if (selection is not { Text: "预算" } || selection.Sources.IsDefault ||
                    !selection.Sources.Select(item => item.Location).SequenceEqual(expected) ||
                    selection.Sources.Any(item => item.DocumentId != document.Id || item.Revision != Head.Revision))
                    throw new InvalidOperationException("The excerpt request did not match the selected sources in order.");
                var rows = expected.Select(place => new RemoteDocumentExcerpt(new(document.Id, Head.Revision,
                    document.Name, document.Kind, RemoteSearchField.Content, place, place == location ? excerpt : purchase), 0, false));
                return Reply(new RemoteDocumentExcerpts([.. rows]), json.RemoteDocumentExcerpts);
            }
            if (path.EndsWith("/search/resolve", StringComparison.Ordinal))
                return Reply(new RemoteSearchNavigation(document.Id, Head.Revision, Head.ModelId, location), json.RemoteSearchNavigation);
            if (path.EndsWith("/artifact", StringComparison.Ordinal) || path.Contains("/editing/", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            if (path.EndsWith("/presence", StringComparison.Ordinal))
                return Reply(new RemotePresenceSnapshot(Head.Revision, null, 40, []), json.RemotePresenceSnapshot);
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            if (path.EndsWith("/editing", StringComparison.Ordinal) && request.Method == HttpMethod.Put)
            {
                byte[] payload = await request.Content!.ReadAsByteArrayAsync(token);
                var key = request.Headers.GetValues("Idempotency-Key").Single();
                var digest = Convert.ToHexString(SHA256.HashData(payload));
                lock (_gate)
                {
                    _attempts.Add((key, digest));
                    if (WritesUnavailable) return new(HttpStatusCode.ServiceUnavailable);
                    _head = _head with { Revision = _head.Revision + 1, Sha256 = digest, Bytes = payload.Length };
                    return Reply(_head, json.RemoteDocumentVersion);
                }
            }
            if (path == "/v1/shared") return Reply(Shared, json.RemoteSharedDocument);
            if (path == $"/v1/documents/{document.Id:D}") return Reply(document, json.RemoteDocument);
            throw new InvalidOperationException($"Unexpected test route {request.Method} {path}.");
        }

        private static HttpResponseMessage Reply<T>(T value, JsonTypeInfo<T> type) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value, type) };
    }
}
#endif
