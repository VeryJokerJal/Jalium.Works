#if WORKS_VERIFY_EDITOR_LIFETIME
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyTemplateGalleryAsync(string profile)
    {
        const string variable = "JALIUM_WORKS_ORGANIZATION_TEMPLATES";
        string? original = Environment.GetEnvironmentVariable(variable);
        string team = Path.Combine(profile, "TeamTemplates");
        var gallery = _model.Gallery;
        try
        {
            var publisher = new WorksTemplateLibrary(team);
            foreach (var version in new[] { 1, 2 })
            {
                await using var source = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
                    [TextParagraph.Create("{{客户}} · 周报 " + version, ParagraphRole.Title),
                     TextParagraph.Create("{{日期|本周}}")], new PageSetup()));
                await publisher.PublishAsync(source, "项目周报", version);
            }
            Environment.SetEnvironmentVariable(variable, null);
            _model.TemplatesCommand.Execute(null);
            await Until(() => gallery.Cover is not null && gallery.Rows.Length == 4, "system cover");
            var control = (TemplateGallery)_model.CurrentContent;
            var image = LifetimePart<Image>(control, "PART_TemplateCover");
            await Until(() => image is { IsVisible: true, ActualWidth: > 80, Source: not null }, "rendered cover");
            Console.WriteLine("WORKS_TEMPLATE_SYSTEM_OK");
            _model.SearchText = "方案";
            await Until(() => gallery.Rows.Length == 1 && gallery.Title == "品牌方案评审" && gallery.Cover is not null, "search");
            Console.WriteLine("WORKS_TEMPLATE_SEARCH_OK");
            _model.SearchText = "";
            Run("PART_Organization");
            await Until(() => gallery.OrganizationCurrent && gallery.Message.Length > 0, "organization directory");
            var folder = LifetimePart<TextBox>(control, "PART_TeamFolder") ?? throw new InvalidOperationException("Missing template directory.");
            folder.Text = team;
            await Until(() => gallery.Folder == team, "organization folder binding");
            Run("PART_Connect");
            await Until(() => gallery.OrganizationCurrent && gallery.Version == "第 2 版" && gallery.Cover is not null, "team");
            if (gallery.CanCreate || gallery.Rows.Length != 1) throw new InvalidOperationException("Expected a required field.");
            Run("PART_Older");
            await Until(() => gallery.Version == "第 1 版" && gallery.Cover is not null, "older version");
            var before = gallery.Cover;
            var field = Input(control) ?? throw new InvalidOperationException("Missing template field.");
            field.Text = "云帆";
            await Until(() => gallery.CanCreate && gallery.Cover is not null && gallery.Cover != before, "live cover");
            Console.WriteLine("WORKS_TEMPLATE_PREVIEW_OK");
            Run("PART_CreateTemplate");
            await Until(() => _model.ActiveTab?.Session.Snapshot.Document is TextDocument, "create copy");
            if (_model.ActiveTab is not { Session: { IsDirty: true, Path: null, Snapshot.Document: TextDocument word } } ||
                word.Paragraphs[0].Text != "云帆 · 周报 1" || word.Paragraphs[1].Text != "本周" || gallery.Cover is not null)
                throw new InvalidOperationException("Template version, input or independent session state changed.");
            if (!_model.SaveTemplateCommand.CanExecute(null))
                throw new InvalidOperationException("Personal publication command unavailable.");
            var tab = _model.ActiveTab;
            var baseline = tab.Session.Snapshot;
            await _model.SaveTemplateAsync(async dialog =>
            {
                var shown = ShowContentDialogAsync(dialog);
                try
                {
                    var prompt = (TemplateSavePrompt)dialog.Content!;
                    await Until(() => LifetimePart<TextBox>(prompt, "PART_TemplateTitle") is { IsVisible: true }, "publication form");
                    var name = LifetimePart<TextBox>(prompt, "PART_TemplateTitle")!;
                    name.Text = "../";
                    await Until(() => !dialog.IsPrimaryButtonEnabled, "invalid template name");
                    name.Text = "团队周报";
                    await Until(() => dialog.IsPrimaryButtonEnabled, "new template name");
                    Console.WriteLine("WORKS_TEMPLATE_SAVE_PROMPT_OK");
                    var confirm = LifetimePart<Button>(dialog, "PART_PrimaryButton") ??
                        throw new InvalidOperationException("No publish action.");
                    confirm.PerformClick();
                    await Until(() => shown.IsCompleted, "confirm publication");
                    return await shown;
                }
                finally { if (!shown.IsCompleted) dialog.Hide(); }
            });
            if (!tab.Session.IsDirty || tab.Session.Snapshot != baseline || tab.Session.Path is not null)
                throw new InvalidOperationException("Personal publication saved the source document.");
            _model.TemplatesCommand.Execute(null);
            await Until(() => gallery.PersonalCurrent && gallery.Title == "团队周报" && gallery.Cover is not null, "personal version");
            if (gallery.Fields.Length > 0 || !gallery.CanCreate) throw new InvalidOperationException("Personal fields reappeared.");
            Console.WriteLine("WORKS_TEMPLATE_GALLERY_OK");

            void Run(string name)
            {
                var button = LifetimePart<WorkButton>(control, name);
                if (button is not { IsVisible: true, IsEnabled: true, Command: { } command } || !command.CanExecute(null))
                    throw new InvalidOperationException($"Template action unavailable {name}.");
                command.Execute(null);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, original); }

        static TextBox? Input(DependencyObject node)
        {
            if (node is TextBox { Name: "PART_TemplateField", IsVisible: true, DataContext: TemplateInput { Name: "客户" } } field)
                return field;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Input(VisualTreeHelper.GetChild(node, i)!) is { } child) return child;
            return null;
        }

        async Task Until(Func<bool> ready, string step)
        {
            for (int i = 0; i < 120; i++)
            {
                await LifetimeIdleAsync();
                if (ready()) return;
                await Task.Delay(50);
            }
            throw new TimeoutException($"Template {step} / {gallery.Count} / {gallery.Title} / {gallery.Version} / " +
                $"{gallery.CoverMessage} / {gallery.Message} / {_model.Notification}");
        }
    }
}
#endif
