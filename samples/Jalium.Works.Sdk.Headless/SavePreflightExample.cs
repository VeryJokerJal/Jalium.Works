using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class SavePreflightExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string reviewed = "已复核的标题";
        var title = TextParagraph.Create("原始标题", ParagraphRole.Heading);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title], new PageSetup()));
        var original = session.PreflightSave(Format.Text);
        if (original.DocumentId != session.DocumentId || original.Revision != session.GetSnapshot().Revision ||
            original.State != SavePreflightState.RequiresConfirmation ||
            !original.Notices.Any(notice => notice.Code == "EXPORT-TEXT"))
            throw new InvalidDataException("Plain text preflight omitted a heading's format loss.");

        using var output = new MemoryStream();
        await VerifyRejectionAsync(() => session.SaveCopyWithPreflightAsync(output, original, cancellationToken: token),
            "EXPORT_LOSS_BLOCKED");
        session.ApplyCommands(new(session.DocumentId, original.Revision, Guid.NewGuid(), "save-preflight-sample",
            [new ReplaceParagraphs([title with { Runs = [new TextRun(reviewed)] }])]));
        await VerifyRejectionAsync(() => session.SaveCopyWithPreflightAsync(output, original, allowLoss: true, cancellationToken: token),
            "REVISION_CONFLICT");
        if (output.Length != 0) throw new InvalidDataException("A rejected save changed the caller's stream.");

        var approved = session.PreflightSave(Format.Text);
        var written = await session.SaveCopyWithPreflightAsync(output, approved, allowLoss: true, cancellationToken: token);
        output.Position = 0;
        await using var plain = await WordSdk.OpenAsync(output, new WorksOpenOptions("reviewed.txt"), token);
        if (written.Revision != approved.Revision || written.SourceCommitted ||
            WordSdk.GetDocument(plain).Paragraphs.Single().Text != reviewed)
            throw new InvalidDataException("The confirmed plain-text write did not use the reviewed revision.");

        const string password = "AOT-save-preflight-sample!";
        var protectedPlan = session.PreflightSave(Format.Docx, protectWithPassword: true);
        using var encrypted = new MemoryStream();
        await VerifyRejectionAsync(() => session.SaveCopyWithPreflightAsync(encrypted, protectedPlan, cancellationToken: token),
            "REVISION_CONFLICT");
        if (encrypted.Length != 0) throw new InvalidDataException("A password-intent mismatch wrote an unprotected output.");
        await session.SaveProtectedCopyWithPreflightAsync(encrypted, protectedPlan, password, cancellationToken: token);
        encrypted.Position = 0;
        await using var reopened = await WordSdk.OpenProtectedAsync(encrypted, new WorksOpenOptions("reviewed.docx"), password, token);
        if (!reopened.IsPasswordProtected || WordSdk.GetDocument(reopened).Paragraphs.Single().Text != reviewed)
            throw new InvalidDataException("The confirmed encrypted copy did not retain its password or text.");

        Console.WriteLine("WORKS_SAVE_PREFLIGHT_OK");
    }

    private static async Task VerifyRejectionAsync(Func<Task> attempt, string code)
    {
        try { await attempt(); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == code) { return; }
        throw new InvalidDataException($"Expected save preflight diagnostic {code}.");
    }
}
