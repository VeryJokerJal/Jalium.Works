#if WORKS_VERIFY_EDITOR_LIFETIME
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyShapeClipboardAsync(string profile)
    {
        const string ink = "#7554BE";
        const string label = "交付计划";
        const string description = "评审里程碑";
        string sourcePath = Path.Combine(profile, "图形源.pptx");
        string wordPath = Path.Combine(profile, "图形审阅.docx");
        string sheetPath = Path.Combine(profile, "图形汇总.xlsx");
        var original = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(125, 105, 170, 92),
            label, 19, "#172A26", ink, Stroke: "#543890", Rotation: 18, AlternateText: description);
        var slide = new Slide(Guid.NewGuid(), null, [original]);
        var overview = new Slide(Guid.NewGuid(), null, [], "评审结论");
        var paragraph = TextParagraph.Create("本页记录项目的评审结果。");
        await using (var deck = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide, overview])
        {
            Sections = [new(Guid.NewGuid(), "里程碑", [slide.Id]), new(Guid.NewGuid(), "结论", [overview.Id])]
        }))
            await deck.SaveAsync(sourcePath);
        XNamespace pptx = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace vendor = "urn:example:slide-copy-verification";
        using (var package = ZipFile.Open(sourcePath, ZipArchiveMode.Update))
        {
            const string part = "ppt/slides/slide2.xml";
            var entry = package.GetEntry(part)!;
            XElement body;
            using (var input = entry.Open()) body = XElement.Load(input);
            body.Add(new XElement(pptx + "extLst", new XElement(pptx + "ext", new XAttribute("uri", vendor.NamespaceName),
                new XElement(vendor + "origin", "保留评审记录"))));
            entry.Delete();
            using var output = package.CreateEntry(part).Open();
            body.Save(output);
        }
        await using (var doc = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new())))
            await doc.SaveAsync(wordPath);
        await using (var book = ExcelSdk.Create())
            await book.SaveAsync(sheetPath);

        var presentation = await OpenAsync<PowerPointEditor>(sourcePath);
        await WaitAsync(() => LifetimePart<SlideStage>(presentation, "PART_Stage") is { IsVisible: true }, "open the source slide");
        if (!presentation.LocateCompatibilityTarget(new(slide.Id, original.Id)))
            throw new InvalidOperationException("The source shape could not be selected.");
        var stage = LifetimePart<SlideStage>(presentation, "PART_Stage")!;
        stage.Focus();
        await WaitAsync(() => stage.IsKeyboardFocused, "focus the slide stage");
        await SendClipboardShortcutAsync("ctrl+c");
        await WaitAsync(() => Clipboard.GetDataObject() is { } data && WorksClipboardHost.ReadShape(data) is
            { Root.Text: label, Root.Kind: TextFigureKind.Ellipse, Root.AlternateText: description }, "copy the editable slide shape");

        var word = await OpenAsync<WordEditor>(wordPath);
        var wordTab = _model.ActiveTab!;
        if (LifetimePart<WordPageView>(word, "PART_PageView") is not { IsVisible: true })
        {
            await WaitAsync(() => Find<WorkButton>(word, button => button.AccessibleName == "页面视图" && button.IsEnabled) is not null,
                "find the Word page view command");
            Find<WorkButton>(word, button => button.AccessibleName == "页面视图" && button.IsEnabled)!.PerformClick();
        }
        await WaitAsync(() => LifetimePart<WordPageView>(word, "PART_PageView") is { IsVisible: true } page &&
            Find<WorkButton>(page, button => button.Content is "编辑页面" && button.IsEnabled) is not null, "open the fixed Word page");
        var pageView = LifetimePart<WordPageView>(word, "PART_PageView")!;
        Find<WorkButton>(pageView, button => button.Content is "编辑页面")!.PerformClick();
        await WaitAsync(() => pageView.ChartPastePosition is not null, "locate the Word paste position");
        if (!word.TryPasteFixedPageShape(pageView))
            throw new InvalidOperationException("The Word page did not receive the editable shape clipboard.");
        LifetimePart<Button>(await ReviewAsync(), "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => wordTab.Session.Snapshot.Document is TextDocument { Figures: [{ Root.Text: label, Root.Fill: ink }] },
            "commit an editable figure in Word");
        var inserted = ((TextDocument)wordTab.Session.Snapshot.Document).Figures[0];
        if (!await _model.SaveAsync(wordTab, saveAs: false) || wordTab.Session.IsDirty)
            throw new InvalidOperationException("The Word figure could not be saved to the current DOCX.");
        await using (var saved = await WordSdk.OpenAsync(wordPath))
            if (WordSdk.GetDocument(saved).Figures.Single().Root.Id != inserted.Root.Id)
                throw new InvalidOperationException("The saved DOCX lost the editable figure.");
        if (!word.LocateCompatibilityTarget(new(inserted.AnchorParagraphId, ObjectId: inserted.Root.Id)))
            throw new InvalidOperationException("The pasted Word figure could not be selected.");
        await WaitAsync(() => LifetimePart<WorkButton>(word, "PART_CopyWordShape") is { IsVisible: true, IsEnabled: true },
            "find the copy shape button");
        LifetimePart<WorkButton>(word, "PART_CopyWordShape")!.PerformClick();
        await WaitAsync(() => Clipboard.GetDataObject() is { } data && WorksClipboardHost.ReadShape(data)?.Root.Id == inserted.Root.Id,
            "copy the editable Word figure");

        var excel = await OpenAsync<ExcelEditor>(sheetPath);
        var excelTab = _model.ActiveTab!;
        await WaitAsync(() => LifetimePart<CellGrid>(excel, "PART_Grid")?.Sheet is not null, "open the destination worksheet");
        var grid = LifetimePart<CellGrid>(excel, "PART_Grid")!;
        var cell = new CellAddress(4, 2);
        var before = excelTab.Session.Snapshot;
        await StartWorksheetPasteAsync();
        LifetimePart<Button>(await ReviewAsync(), "PART_CloseButton")!.PerformClick();
        await WaitAsync(() => FindReview() is null, "cancel the worksheet shape paste");
        if (!ReferenceEquals(before, excelTab.Session.Snapshot))
            throw new InvalidOperationException("Canceling paste changed the worksheet.");
        await StartWorksheetPasteAsync();
        LifetimePart<Button>(await ReviewAsync(), "PART_SecondaryButton")!.PerformClick();
        await WaitAsync(() => excelTab.Session.Snapshot.Document is WorkbookDocument { Sheets: [{ Drawings: [{ } shape] }] } &&
            shape.Kind == WorksheetDrawingKind.Ellipse && shape.Text == label && shape.AlternateText == description &&
            shape.Anchor.From.Cell == cell && shape.Fill.HasValue && shape.Fill != 0xFF7554BEU, "paste a worksheet shape with destination colors");
        excelTab.UndoCommand.Execute(null);
        await WaitAsync(() => excelTab.Session.Snapshot.Document is WorkbookDocument { Sheets: [{ Drawings.IsEmpty: true }] },
            "undo the worksheet shape paste");

        presentation = await OpenAsync<PowerPointEditor>(sourcePath);
        var slideTab = _model.ActiveTab!;
        await WaitAsync(() => LifetimePart<SlideStage>(presentation, "PART_Stage") is { IsVisible: true }, "return to the presentation");
        stage = LifetimePart<SlideStage>(presentation, "PART_Stage")!;
        stage.Focus();
        await WaitAsync(() => stage.IsKeyboardFocused, "focus the presentation paste destination");
        await SendClipboardShortcutAsync("ctrl+v");
        LifetimePart<Button>(await ReviewAsync(), "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ Objects.Length: 2 }, _] },
            "insert a second editable shape in PowerPoint");
        if (!await _model.SaveAsync(slideTab, saveAs: false) || slideTab.Session.IsDirty)
            throw new InvalidOperationException("The slide shape could not be saved to the current PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(sourcePath))
        {
            var objects = PowerPointSdk.GetDocument(saved).Slides.Single(page => page.Id == slide.Id).Objects;
            if (objects.Length != 2 || objects[0].Id != original.Id || objects[1].Kind != SlideObjectKind.Ellipse ||
                objects[1].Text != label || objects[1].AlternateText != description)
                throw new InvalidOperationException("The saved PPTX lost the original or pasted shape.");
        }
        Console.WriteLine("WORKS_NATIVE_OBJECT_APPEND_DESKTOP_OK");
        Console.WriteLine("WORKS_SHAPE_CLIPBOARD_DESKTOP_OK");

        await WaitAsync(() => LifetimePart<WorkButton>(presentation, "PART_MoveSlideLater") is { IsVisible: true, IsEnabled: true },
            "find the move slide command");
        LifetimePart<WorkButton>(presentation, "PART_MoveSlideLater")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument deck &&
            deck.Slides[0].Id == overview.Id && deck.Sections[1].SlideIds.AsSpan().SequenceEqual([overview.Id, slide.Id]),
            "move the slide to the next section");
        if (!await _model.SaveAsync(slideTab, saveAs: false) || slideTab.Session.IsDirty)
            throw new InvalidOperationException("The reordered slides could not be saved to the current PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(sourcePath))
        {
            var deck = PowerPointSdk.GetDocument(saved);
            if (deck.Slides[0].Id != overview.Id || deck.Slides[0].Notes != overview.Notes || deck.Slides[1].Id != slide.Id ||
                deck.Slides[1].Objects[0].Id != original.Id || !deck.Sections[0].SlideIds.IsEmpty ||
                !deck.Sections[1].SlideIds.AsSpan().SequenceEqual([overview.Id, slide.Id]))
                throw new InvalidOperationException("The reordered PPTX lost a slide, object identity, or section assignment.");
        }
        Console.WriteLine("WORKS_NATIVE_SLIDE_ORDER_DESKTOP_OK");

        await WaitAsync(() => LifetimePart<WorkButton>(presentation, "PART_DeleteSlide") is { IsVisible: true, IsEnabled: true },
            "find the delete slide command");
        LifetimePart<WorkButton>(presentation, "PART_DeleteSlide")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ } page] } &&
            page.Id == overview.Id, "remove the slide from the presentation");
        if (!await _model.SaveAsync(slideTab, saveAs: false) || slideTab.Session.IsDirty)
            throw new InvalidOperationException("Removing the slide could not be saved to the current PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(sourcePath))
        {
            var remaining = PowerPointSdk.GetDocument(saved).Slides.Single();
            if (remaining.Id != overview.Id || remaining.Notes != overview.Notes)
                throw new InvalidOperationException("Removing a slide changed the surviving slide or its notes.");
        }
        Console.WriteLine("WORKS_NATIVE_SLIDE_REMOVAL_DESKTOP_OK");

        await WaitAsync(() => LifetimePart<WorkButton>(presentation, "PART_DuplicateSlide") is { IsVisible: true, IsEnabled: true },
            "find the duplicate slide command");
        LifetimePart<WorkButton>(presentation, "PART_DuplicateSlide")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument { Slides: [_, { } copy] } &&
            copy.Id != overview.Id && copy.Notes == overview.Notes, "duplicate the slide with notes");
        Guid duplicate = ((PresentationDocument)slideTab.Session.Snapshot.Document).Slides[1].Id;
        await WaitAsync(() => LifetimePart<WorkButton>(presentation, "PART_InsertSlide") is { IsVisible: true, IsEnabled: true },
            "find the insert slide command");
        LifetimePart<WorkButton>(presentation, "PART_InsertSlide")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument { Slides: [_, _, { } added] } &&
            added.Id != overview.Id && added.Id != duplicate, "insert a slide after the copy");
        if (!await _model.SaveAsync(slideTab, saveAs: false) || slideTab.Session.IsDirty)
            throw new InvalidOperationException("The added slides could not be saved to the current PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(sourcePath))
        {
            var pages = PowerPointSdk.GetDocument(saved).Slides;
            if (pages.Length != 3 || pages[0].Id != overview.Id || pages[1].Id != duplicate || pages[1].Notes != overview.Notes)
                throw new InvalidOperationException("The current PPTX lost the inserted slide, copied notes, or original identity.");
        }
        Console.WriteLine("WORKS_NATIVE_SLIDE_INSERTION_DESKTOP_OK");
        using (var package = ZipFile.OpenRead(sourcePath))
        {
            int occurrences = 0;
            foreach (var entry in package.Entries.Where(entry => entry.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal)))
            {
                using var input = entry.Open();
                if (XElement.Load(input).Descendants(vendor + "origin").Any(node => node.Value == "保留评审记录")) occurrences++;
            }
            if (occurrences != 2) throw new InvalidOperationException("The desktop copy lost the original slide extension.");
        }
        Console.WriteLine("WORKS_NATIVE_SLIDE_COPY_DESKTOP_OK");

        await WaitAsync(() => LifetimePart<WorkButton>(presentation, "PART_ShowSlideComments") is { IsVisible: true, IsEnabled: true },
            "find the presentation review command");
        LifetimePart<WorkButton>(presentation, "PART_ShowSlideComments")!.PerformClick();
        await WaitAsync(() => LifetimePart<SlideCommentsPane>(presentation, "PART_SlideComments") is { IsVisible: true } pane &&
            LifetimePart<TextBox>(pane, "PART_CommentBody") is { IsVisible: true }, "open the presentation review editor");
        var commentsPane = LifetimePart<SlideCommentsPane>(presentation, "PART_SlideComments")!;
        const string reviewText = "请核对第三区的图表。";
        LifetimePart<TextBox>(commentsPane, "PART_CommentAuthor")!.SetCurrentValue(TextBox.TextProperty, "Lin");
        LifetimePart<TextBox>(commentsPane, "PART_CommentBody")!.SetCurrentValue(TextBox.TextProperty, reviewText);
        await WaitAsync(() => LifetimePart<WorkButton>(commentsPane, "PART_SendComment") is { IsEnabled: true },
            "enter a presentation review comment");
        LifetimePart<WorkButton>(commentsPane, "PART_SendComment")!.PerformClick();
        await WaitAsync(() => slideTab.Session.Snapshot.Document is PresentationDocument deck && deck.CommentThreads.Any(thread =>
            thread.Messages[0].Body == reviewText), "commit a presentation review comment");
        if (!await _model.SaveAsync(slideTab, saveAs: false) || slideTab.Session.IsDirty)
            throw new InvalidOperationException("The review comment did not save into the original PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(sourcePath))
            if (PowerPointSdk.GetCommentThreads(saved).Single().Messages[0].Body != reviewText)
                throw new InvalidOperationException("The current PPTX lost the review comment.");
        Console.WriteLine("WORKS_NATIVE_PRESENTATION_REVIEW_DESKTOP_OK");

        string modernPath = Path.Combine(profile, "现代批注.pptx");
        var textBox = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(36, 48, 200, 72), "源数据");
        var modernSlide = new Slide(Guid.NewGuid(), null, [textBox]);
        await using (var seed = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [modernSlide])))
            await seed.SaveAsync(modernPath);
        using (var package = ZipFile.Open(modernPath, ZipArchiveMode.Update)) ModernSlideReviewFixture.Attach(package);
        var modernEditor = await OpenAsync<PowerPointEditor>(modernPath);
        var modernTab = _model.ActiveTab!;
        await WaitAsync(() => LifetimePart<WorkButton>(modernEditor, "PART_ShowSlideComments") is { IsVisible: true, IsEnabled: true },
            "show imported modern review");
        LifetimePart<WorkButton>(modernEditor, "PART_ShowSlideComments")!.PerformClick();
        await WaitAsync(() => LifetimePart<SlideCommentsPane>(modernEditor, "PART_SlideComments") is { IsVisible: true } pane &&
            Find<WorkButton>(pane, button => button.Content is "重新打开" && button.IsEnabled) is not null, "find the imported modern thread");
        var modernPane = LifetimePart<SlideCommentsPane>(modernEditor, "PART_SlideComments")!;
        Find<WorkButton>(modernPane, button => button.Content is "重新打开" && button.IsEnabled)!.PerformClick();
        await WaitAsync(() => Find<WorkButton>(modernPane, button => button.Content is "回复" && button.IsEnabled) is not null,
            "enable the modern reply command");
        Find<WorkButton>(modernPane, button => button.Content is "回复" && button.IsEnabled)!.PerformClick();
        const string modernReply = "已复核这项数据。";
        var composer = LifetimePart<TextBox>(modernPane, "PART_CommentBody")!;
        await WaitAsync(() => composer.IsKeyboardFocusWithin, "move focus into the reply editor");
        composer.SetCurrentValue(TextBox.TextProperty, modernReply);
        await WaitAsync(() => LifetimePart<WorkButton>(modernPane, "PART_SendComment") is { IsEnabled: true, Content: "发送回复" },
            "enter the modern reply");
        await SendClipboardShortcutAsync("Escape");
        await WaitAsync(() => composer.Text == modernReply && composer.IsKeyboardFocusWithin &&
            LifetimePart<WorkButton>(modernPane, "PART_SendComment") is { Content: "添加批注" },
            "leave reply mode without losing the review draft");
        await WaitAsync(() => Find<WorkButton>(modernPane, button => button.Content is "引用回复" && button.IsEnabled) is not null,
            "find the reply to the imported message");
        Find<WorkButton>(modernPane, button => button.Content is "引用回复" && button.IsEnabled)!.PerformClick();
        await WaitAsync(() => composer.IsKeyboardFocusWithin && composer.Text == modernReply &&
            LifetimePart<WorkButton>(modernPane, "PART_SendComment") is { IsEnabled: true, Content: "发送回复" },
            "target the imported reply");
        await SendClipboardShortcutAsync("ctrl+Return");
        await WaitAsync(() => modernTab.Session.Snapshot.Document is PresentationDocument deck &&
            deck.CommentThreads is [{ Resolved: false, Messages.Length: 3 } review] &&
            review.Messages[2].ReplyTo == review.Messages[1].Id && composer.Text == "", "commit the nested modern reply");
        if (!await _model.SaveAsync(modernTab, saveAs: false) || modernTab.Session.IsDirty)
            throw new InvalidOperationException("The modern reply did not save into the original PPTX.");
        await using (var saved = await PowerPointSdk.OpenAsync(modernPath))
        {
            var modern = PowerPointSdk.GetCommentThreads(saved).Single();
            if (modern.Resolved || modern.Anchor.ObjectId != textBox.Id || modern.Messages[2].Body != modernReply ||
                modern.Messages[2].ReplyTo != modern.Messages[1].Id)
                throw new InvalidOperationException("The current PPTX lost the modern review state, anchor or reply.");
        }
        Console.WriteLine("WORKS_NATIVE_MODERN_PRESENTATION_REVIEW_DESKTOP_OK");

        await WaitAsync(() => LifetimePart<WorkButton>(modernEditor, "PART_DuplicateSlide") is { IsVisible: true, IsEnabled: true },
            "find the duplicate command on the reviewed slide");
        LifetimePart<WorkButton>(modernEditor, "PART_DuplicateSlide")!.PerformClick();
        await WaitAsync(() => modernTab.Session.Snapshot.Document is PresentationDocument { Slides.Length: 2, CommentThreads.Length: 2 } &&
            Find<WorkButton>(modernPane, button => button.Content is "解决" && button.IsEnabled) is not null,
            "select the copy of the reviewed slide");
        Find<WorkButton>(modernPane, button => button.Content is "解决" && button.IsEnabled)!.PerformClick();
        await WaitAsync(() => modernTab.Session.Snapshot.Document is PresentationDocument deck &&
            deck.CommentThreads is [{ Resolved: false }, { Resolved: true } copied] && copied.Anchor.SlideId == deck.Slides[1].Id,
            "resolve only the copied review");
        var pending = LifetimePart<WorkButton>(modernPane, "PART_PendingOnly")!;
        pending.PerformClick();
        await WaitAsync(() => pending.IsCurrent && Find<TextBlock>(modernPane, label => label.Text == "没有待处理的批注") is not null,
            "filter the resolved thread on the copied slide");
        pending.PerformClick();
        await WaitAsync(() => !pending.IsCurrent && Find<WorkButton>(modernPane, button => button.Content is "重新打开") is not null,
            "restore the resolved thread");
        Console.WriteLine("WORKS_PRESENTATION_REVIEW_KEYBOARD_OK");
        if (!await _model.SaveAsync(modernTab, saveAs: false) || modernTab.Session.IsDirty)
            throw new InvalidOperationException("Saving the modern review copy changed the source location.");
        await using (var saved = await PowerPointSdk.OpenAsync(modernPath))
        {
            var slides = PowerPointSdk.GetDocument(saved).Slides;
            var sourceReview = PowerPointSdk.GetCommentThreads(saved, slides[0].Id).Single();
            var copiedReview = PowerPointSdk.GetCommentThreads(saved, slides[1].Id).Single();
            if (sourceReview.Resolved || !copiedReview.Resolved || sourceReview.Id == copiedReview.Id ||
                copiedReview.Anchor.ObjectId != slides[1].Objects.Single().Id || copiedReview.Anchor.ObjectId == textBox.Id ||
                copiedReview.Messages[2].Body != modernReply || copiedReview.Messages[2].ReplyTo != copiedReview.Messages[1].Id)
                throw new InvalidOperationException("Duplicating the reviewed slide lost its independent object, reply or state.");
        }
        Console.WriteLine("WORKS_NATIVE_MODERN_REVIEW_COPY_DESKTOP_OK");

        LifetimePart<SlideStage>(modernEditor, "PART_Stage")!.Focus();
        await SendClipboardShortcutAsync("ctrl+f");
        await WaitAsync(() => LifetimePart<TextBox>(modernEditor, "PART_DeckSearch") is { IsVisible: true, IsKeyboardFocusWithin: true },
            "open presentation search with focus");
        var search = LifetimePart<TextBox>(modernEditor, "PART_DeckSearch")!;
        search.SetCurrentValue(TextBox.TextProperty, modernReply);
        await WaitAsync(() => LifetimePart<ListBox>(modernEditor, "PART_DeckSearchResults") is { Items.Count: 2 },
            "find both copied replies");
        await SendClipboardShortcutAsync("Return");
        await WaitAsync(() => ReviewVisible(1), "highlight the original message in the visible review area");
        await SendClipboardShortcutAsync("Return");
        await WaitAsync(() => ReviewVisible(2), "highlight the copied message in the visible review area");
        await SendClipboardShortcutAsync("Escape");
        await WaitAsync(() => !search.IsVisible && Find<Border>(modernPane, item => item.Name == "PART_ReviewMatch") is null,
            "clear the review highlight when search closes");
        if (modernTab.Session.IsDirty) throw new InvalidOperationException("Review search changed the saved presentation.");
        Console.WriteLine("WORKS_PRESENTATION_REVIEW_SEARCH_DESKTOP_OK");

        LifetimePart<WorkButton>(modernEditor, "PART_ShowSlideComments")!.PerformClick();
        await WaitAsync(() => Find<WorkButton>(modernEditor, button => button.Content is "编辑富文本" && button.IsEnabled) is not null,
            "find the text formatting entry for the copied shape");
        Find<WorkButton>(modernEditor, button => button.Content is "编辑富文本" && button.IsEnabled)!.PerformClick();
        var formatting = LifetimePart<SlideRichTextPane>(modernEditor, "PART_SlideRichText")!;
        await WaitAsync(() => LifetimePart<TextBox>(formatting, "PART_Paragraph") is { IsVisible: true, Text: "源数据" } &&
            LifetimePart<WorkButton>(formatting, "PART_CommentSelection") is { IsVisible: true, IsEnabled: true },
            "find the selected text review entry");
        var reviewField = LifetimePart<TextBox>(formatting, "PART_Paragraph")!;
        reviewField.Focus();
        reviewField.Select(1, 2);
        await WaitAsync(() => reviewField.IsKeyboardFocusWithin && reviewField.SelectedText == "数据", "select the source word");
        await SendClipboardShortcutAsync("ctrl+alt+m");
        await WaitAsync(() => composer.IsKeyboardFocusWithin &&
            Find<TextBlock>(modernPane, label => label.Text == "批注 「数据」") is not null, "quote the selected word");
        const string question = "确认这两个字的口径。";
        composer.SetCurrentValue(TextBox.TextProperty, question);
        await WaitAsync(() => LifetimePart<WorkButton>(modernPane, "PART_SendComment") is { IsEnabled: true },
            "write a review for the selected text");
        await SendClipboardShortcutAsync("ctrl+Return");
        await WaitAsync(() => modernTab.Session.Snapshot.Document is PresentationDocument { CommentThreads.Length: 3 } deck &&
            deck.CommentThreads.Any(item => item.Anchor.SlideId == deck.Slides[1].Id &&
                item.Anchor.TextRange is { Start: 1, Quote: "数据" } && item.Messages[0].Body == question), "create a text review on the copy");
        if (!await _model.SaveAsync(modernTab, saveAs: false) || modernTab.Session.IsDirty)
            throw new InvalidOperationException("The selected text review was not saved to the original file.");
        await using (var saved = await PowerPointSdk.OpenAsync(modernPath))
        {
            var ranged = PowerPointSdk.GetCommentThreads(saved).Single(item => item.Anchor.TextRange is not null);
            if (PowerPointSdk.LocateComment(saved, ranged.Id).TextRange != new SlideCommentTextRange(1, "数据"))
                throw new InvalidOperationException("The selected text review did not locate the saved range.");
        }
        pending.PerformClick();
        await WaitAsync(() => pending.IsCurrent && Find<TextBlock>(modernPane, label => label.Text == question) is not null,
            "isolate the open text review");
        Find<WorkButton>(modernPane, button => button.Content is "定位" && button.IsEnabled)!.PerformClick();
        await WaitAsync(() => reviewField.IsKeyboardFocusWithin && reviewField.SelectedText == "数据" && reviewField.SelectionStart == 1,
            "restore the exact text selection and focus from the review");
        if (modernTab.Session.IsDirty) throw new InvalidOperationException("Selecting a quoted range edited the document.");
        Console.WriteLine("WORKS_PRESENTATION_TEXT_RANGE_DESKTOP_OK");

        bool ReviewVisible(int number)
        {
            var list = LifetimePart<ListBox>(modernPane, "PART_CommentThreads")!;
            if (Find<Border>(list, item => item.Name == "PART_ReviewMatch") is null ||
                Find<TextBlock>(list, item => item.Text?.StartsWith($"第 {number} 张", StringComparison.Ordinal) == true) is null ||
                Find<TextBlock>(list, item => item.Text == modernReply) is not { ActualHeight: > 0 } target)
                return false;
            double top = target.TranslatePoint(default, list).Y;
            return top >= -1 && top + target.ActualHeight <= list.ActualHeight + 1;
        }

        async Task<T> OpenAsync<T>(string path) where T : DocumentPane
        {
            await _model.OpenPathAsync(path, remember: false, autoShow: true);
            await WaitAsync(() => _model.ActiveTab is { Editor: T } tab && tab.Session.Path == path, $"open {Path.GetFileName(path)}");
            return (T)_model.ActiveTab!.Editor;
        }

        async Task StartWorksheetPasteAsync()
        {
            grid.Select(cell, cell, scroll: true);
            grid.Focus();
            await WaitAsync(() => grid.IsKeyboardFocused, "focus the destination cell");
            await SendClipboardShortcutAsync("ctrl+v");
        }

        async Task<ContentDialog> ReviewAsync()
        {
            await WaitAsync(() => FindReview()?.Content is WorksPasteReview review &&
                LifetimePart<WorksShapeSurface>(review, "PART_ShapePreview") is
                    { IsVisible: true, ActualWidth: > 150, Shape: { Text: label } }, "render the vector paste preview");
            return FindReview()!;
        }

        ContentDialog? FindReview() => Find<ContentDialog>(this, dialog => dialog.Content is WorksPasteReview);
    }
}
#endif
