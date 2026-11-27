using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordEditingProtectionExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);

        var title = TextParagraph.Create("Workshop dispatch", ParagraphRole.Heading);
        var line = TextParagraph.Create("Delivery window: Morning");
        await using var dispatch = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, line], new PageSetup()));
        int start = line.Text.IndexOf("Morning", StringComparison.Ordinal);
        var range = new TextEditableRange(Guid.NewGuid(), new(line.Id, start), new(line.Id, line.Text.Length));
        WordSdk.SetEditableRanges(dispatch, [range]);
        WordSdk.SetEditingProtection(dispatch, new(TextEditingMode.ReadOnly));
        WordSdk.ReplaceEditableText(dispatch, line.Id, start, "Morning".Length, [new TextRun("Afternoon")], "Dispatch");
        await SaveAndCheck(dispatch, "dispatch-window", reopened =>
        {
            var document = WordSdk.GetDocument(reopened);
            if (WordSdk.GetEditingProtection(reopened) is not { IsActive: true, Mode: TextEditingMode.ReadOnly } ||
                WordSdk.GetEditingTargets(reopened).Single() is not { CanEdit: true } target || target.Id != range.Id ||
                target.End.Offset - target.Start.Offset != "Afternoon".Length || document.Paragraphs[1].Text != "Delivery window: Afternoon")
                throw new InvalidDataException("The protected delivery window did not survive reopening.");
            ExpectDenied(() => WordSdk.ReviseText(reopened, title.Id, 0, 0, [new TextRun("Change")], "Dispatch"));
        });

        var heading = TextParagraph.Create("Dispatch acknowledgement", ParagraphRole.Heading);
        var name = TextParagraph.Create("Received by: ");
        var approval = TextParagraph.Create("Receipt confirmed: ");
        await using var form = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [heading, name, approval], new PageSetup()));
        var recipient = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Recipient", "recipient") { Required = true };
        var confirmed = new TextContentControl(Guid.NewGuid(), TextControlKind.CheckBox, "Confirm receipt", "receipt") { Checked = false };
        WordSdk.SetContentControl(form, name.Id, recipient, name.Text.Length);
        WordSdk.SetContentControl(form, approval.Id, confirmed, approval.Text.Length);
        WordSdk.SetEditingProtection(form, new(TextEditingMode.FillForms));
        WordSdk.FillContentControl(form, name.Id, recipient.Id, new(Text: "Alex Rivera"));
        WordSdk.FillContentControl(form, approval.Id, confirmed.Id, new(Checked: true));
        await SaveAndCheck(form, "dispatch-form", reopened =>
        {
            var fields = WordSdk.GetEditingTargets(reopened);
            if (fields.Length != 2 || fields.Any(field => !field.IsFormField || !field.CanEdit) ||
                !WordSdk.GetUnfilledRequiredControls(reopened).IsEmpty)
                throw new InvalidDataException("The protected form fields did not survive reopening.");
            ExpectDenied(() => WordSdk.SetContentControl(reopened, name.Id, recipient with { Title = "Unapproved change" }));
            WordSdk.FillContentControl(reopened, name.Id, recipient.Id, new(Text: "Jordan Ellis"));
        });

        Console.WriteLine("WORD_EDITING_PROTECTION_OK");
        return 0;

        async Task SaveAndCheck(WorksSession session, string name, Action<WorksSession> check)
        {
            foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
            {
                string path = Path.Combine(directory, name + DocumentStore.Extension(format));
                await using (var output = File.Create(path))
                    await session.SaveCopyAsync(output, format, cancellationToken: token);
                await using var reopened = await WordSdk.OpenAsync(path, token);
                check(reopened);
            }
        }

        static void ExpectDenied(Action edit)
        {
            try { edit(); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "PERMISSION_DENIED") { return; }
            throw new InvalidDataException("An edit outside the allowed scope was accepted.");
        }
    }
}
