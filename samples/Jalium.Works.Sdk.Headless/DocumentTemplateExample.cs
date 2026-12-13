using Jalium.Works.Engine;
using Jalium.Works.Sdk;

internal static class DocumentTemplateExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        string root = Directory.CreateTempSubdirectory("works-template-").FullName;
        try
        {
            // Stage a JWORK file, then mount that folder as read-only organization content.
            var author = new WorksTemplateLibrary(Path.Combine(root, "published"));
            var library = new WorksTemplateLibrary(Path.Combine(root, "mine"), Path.Combine(root, "published"));
            var brief = await library.OpenAsync((await library.ListAsync(WorksTemplateScope.System, token))[0], token);
            await using var example = brief.Create();
            if (((TextDocument)example.GetSnapshot().Document).Paragraphs[0].Text != "项目交付简报")
                throw new InvalidDataException("A system template lost its default title.");

            await using var source = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
                [TextParagraph.Create("{{客户}} · 项目周报", ParagraphRole.Title)], new PageSetup()));
            await author.PublishAsync(source, "项目周报", 1, token);
            var id = (await library.ListAsync(WorksTemplateScope.Organization, token)).Single();
            var template = await library.OpenAsync(id, token);
            using var cover = new MemoryStream();
            await template.RenderCoverAsync(cover, token);
            await using var first = template.Create(new Dictionary<string, string> { ["客户"] = "北岸" });
            await using var second = template.Create(new Dictionary<string, string> { ["客户"] = "南湖" });
            var title = Heading(first);
            first.ApplyCommands(new(first.DocumentId, 0, Guid.NewGuid(), "author",
                [new ReplaceTextRanges([new(title.Id, 0, "北岸", "新城")], "author", DateTimeOffset.UtcNow)]));
            await using var third = (await library.OpenAsync(id, token)).Create(new Dictionary<string, string> { ["客户"] = "北岸" });
            if (cover.Length == 0 || id.Scope != WorksTemplateScope.Organization || first.DocumentId == second.DocumentId ||
                Heading(first).Text != "新城 · 项目周报" || Heading(second).Text != "南湖 · 项目周报" ||
                Heading(third).Text != "北岸 · 项目周报" || Heading(source).Text != "{{客户}} · 项目周报" ||
                first.SourceFormat is not null || second.GetSnapshot().Revision != 0 || !second.IsDirty)
                throw new InvalidDataException("Template or session isolation failed.");
            Console.WriteLine("WORKS_TEMPLATE_LIBRARY_OK");
        }
        finally { Directory.Delete(root, recursive: true); }

        static TextParagraph Heading(WorksSession session) => ((TextDocument)session.GetSnapshot().Document).Paragraphs[0];
    }
}
