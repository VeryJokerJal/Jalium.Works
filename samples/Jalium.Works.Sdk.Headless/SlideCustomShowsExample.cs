using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideCustomShowsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        var last = new Slide(Guid.NewGuid(), "#FFFFFF", [], "Briefing notes");
        var show = new PresentationCustomShow(Guid.NewGuid(), "Project briefing", [last.Id, first.Id, last.Id]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, last]));
        PowerPointSdk.SetCustomShows(session, [show], show.Id);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Odp, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("show" + DocumentStore.Extension(format)), token);
            var deck = PowerPointSdk.GetDocument(reopened);
            if (deck.CustomShows.Single() is not { } actual || actual.Name != show.Name || deck.DefaultCustomShowId != actual.Id ||
                !PowerPointSdk.GetSlideShowOrder(reopened).SequenceEqual(show.SlideIds))
                throw new InvalidDataException("The named PowerPoint show lost its order or default selection.");
        }
        Console.WriteLine("Verified native PPTX, ODP and JWORK custom shows with repeated slides.");

        Guid opening = Guid.NewGuid(), closing = Guid.NewGuid();
        PowerPointSdk.AddSection(session, opening, "项目背景", first.Id);
        PowerPointSdk.AddSection(session, closing, "交付计划", last.Id);
        using var original = new MemoryStream();
        await session.SaveCopyAsync(original, DocumentFormat.Pptx, cancellationToken: token);
        const string slidePart = "ppt/slides/slide1.xml";
        XNamespace presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace vendor = "urn:example:source-slide-order";
        using (var archive = new ZipArchive(original, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry(slidePart)!;
            XElement slide;
            using (var input = entry.Open()) slide = XElement.Load(input);
            slide.Add(new XElement(presentation + "extLst", new XElement(presentation + "ext",
                new XAttribute("uri", vendor.NamespaceName), new XElement(vendor + "record", "保留项目评审记录"))));
            entry.Delete();
            using var output = archive.CreateEntry(slidePart).Open();
            slide.Save(output);
        }

        byte[] unchanged = SlideBytes(original.ToArray(), slidePart);
        original.Position = 0;
        await using var source = await PowerPointSdk.OpenAsync(original, new("原位重排.pptx"), token);
        PowerPointSdk.MoveSection(source, closing, 0);
        PowerPointSdk.RenameSection(source, opening, "背景与目标");
        using var reordered = new MemoryStream();
        var saved = await source.SaveCopyAsync(reordered, DocumentFormat.Pptx, cancellationToken: token);
        if (!saved.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED") ||
            !unchanged.SequenceEqual(SlideBytes(reordered.ToArray(), slidePart)))
            throw new InvalidDataException("Reordering a presentation changed an untouched slide part.");
        reordered.Position = 0;
        await using var readback = await PowerPointSdk.OpenAsync(reordered, new("原位重排.pptx"), token);
        var result = PowerPointSdk.GetDocument(readback);
        if (!result.Slides.Select(slide => slide.Id).SequenceEqual([last.Id, first.Id]) ||
            !result.Sections.Select(section => section.Name).SequenceEqual(["交付计划", "背景与目标"]) ||
            !PowerPointSdk.GetSlideShowOrder(readback).SequenceEqual(show.SlideIds))
            throw new InvalidDataException("The native slide sequence, section names, or custom show changed after reopening.");
        Console.WriteLine("WORKS_NATIVE_SLIDE_ORDER_SDK_OK");

        readback.ApplyCommands(new(readback.DocumentId, readback.GetSnapshot().Revision, Guid.NewGuid(),
            "Remove the briefing slide", [new SetSlides(result.Slides.RemoveAt(0))]));
        using var removed = new MemoryStream();
        var removal = await readback.SaveCopyAsync(removed, DocumentFormat.Pptx, cancellationToken: token);
        if (!removal.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED") ||
            !unchanged.SequenceEqual(SlideBytes(removed.ToArray(), slidePart)))
            throw new InvalidDataException("Removing a presentation slide changed an untouched slide part.");
        removed.Position = 0;
        using (var archive = new ZipArchive(removed, ZipArchiveMode.Read, leaveOpen: true))
            if (archive.GetEntry("ppt/slides/slide2.xml") is not null ||
                archive.GetEntry("ppt/notesSlides/notesSlide2.xml") is not null)
                throw new InvalidDataException("The removed slide or its notes remained in the updated package.");
        removed.Position = 0;
        await using var remaining = await PowerPointSdk.OpenAsync(removed, new("原位删除.pptx"), token);
        if (PowerPointSdk.GetDocument(remaining).Slides.Single().Id != first.Id ||
            !PowerPointSdk.GetSlideShowOrder(remaining).SequenceEqual([first.Id]))
            throw new InvalidDataException("Removing a slide broke the remaining page or the custom show.");
        Console.WriteLine("WORKS_NATIVE_SLIDE_REMOVAL_SDK_OK");

        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(64, 70, 360, 48), "交付复盘");
        var added = new Slide(Guid.NewGuid(), "#FFFFFF", [title], "讲者备注");
        PowerPointSdk.InsertSlide(remaining, 1, added);
        using var inserted = new MemoryStream();
        var addition = await remaining.SaveCopyAsync(inserted, DocumentFormat.Pptx, cancellationToken: token);
        if (!addition.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED"))
            throw new InvalidDataException("The new slide did not save into the original presentation package.");
        inserted.Position = 0;
        await using var editable = await PowerPointSdk.OpenAsync(inserted, new("原位新增.pptx"), token);
        Guid copyId = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(editable, added.Id, copyId);
        using var duplicated = new MemoryStream();
        var copySave = await editable.SaveCopyAsync(duplicated, DocumentFormat.Pptx, cancellationToken: token);
        if (!copySave.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED") ||
            !unchanged.SequenceEqual(SlideBytes(duplicated.ToArray(), slidePart)))
            throw new InvalidDataException("Copying the new slide changed an untouched slide part.");
        duplicated.Position = 0;
        await using var copied = await PowerPointSdk.OpenAsync(duplicated, new("原位复制.pptx"), token);
        var pages = PowerPointSdk.GetDocument(copied).Slides;
        if (!pages.Select(slide => slide.Id).SequenceEqual([first.Id, added.Id, copyId]) ||
            pages[2].Objects.Single() is not { Text: "交付复盘", Id: var copyShape } || copyShape == title.Id ||
            pages[2].Notes != added.Notes)
            throw new InvalidDataException("The copied slide lost editable content, notes, or its own identity.");
        Console.WriteLine("WORKS_NATIVE_SLIDE_INSERTION_SDK_OK");

        Guid nativeCopy = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(copied, first.Id, nativeCopy);
        using var rawDuplicate = new MemoryStream();
        var nativeSave = await copied.SaveCopyAsync(rawDuplicate, DocumentFormat.Pptx, cancellationToken: token);
        if (!nativeSave.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-NATIVE-SLIDE-COPY") ||
            !unchanged.SequenceEqual(SlideBytes(rawDuplicate.ToArray(), slidePart)))
            throw new InvalidDataException("Copying the slide with an extension did not preserve the original part.");
        rawDuplicate.Position = 0;
        using (var archive = new ZipArchive(rawDuplicate, ZipArchiveMode.Read, leaveOpen: true))
        {
            int occurrences = 0;
            foreach (var entry in archive.Entries.Where(entry => entry.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal)))
            {
                using var input = entry.Open();
                if (XElement.Load(input).Descendants(vendor + "record").Any(node => node.Value == "保留项目评审记录")) occurrences++;
            }
            if (occurrences != 2) throw new InvalidDataException("The opaque extension did not follow the copied slide.");
        }
        rawDuplicate.Position = 0;
        await using var readNativeCopy = await PowerPointSdk.OpenAsync(rawDuplicate, new("复制原生扩展.pptx"), token);
        if (!PowerPointSdk.GetDocument(readNativeCopy).Slides.Select(page => page.Id).SequenceEqual([first.Id, nativeCopy, added.Id, copyId]))
            throw new InvalidDataException("The native extension copy lost slide identities or order.");
        Console.WriteLine("WORKS_NATIVE_SLIDE_COPY_SDK_OK");

        static byte[] SlideBytes(byte[] originalBytes, string part)
        {
            using var bytes = new MemoryStream(originalBytes);
            using var archive = new ZipArchive(bytes);
            using var stream = archive.GetEntry(part)!.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
