using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

/// <summary>A built-in, statically registered extension. Narrows full-width Latin letters and digits, leaving punctuation intact.</summary>
public static class WorksTextWidthExtension
{
    public static WorksExtensionRegistration Register(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var scope = session.Kind switch
        {
            DocumentKind.Text => WorksObjectPermissions.WriteText,
            DocumentKind.Workbook => WorksObjectPermissions.WriteValues,
            DocumentKind.Presentation => WorksObjectPermissions.WriteSlides,
            _ => throw WorksObjectSnapshot.Invalid("该文档没有可编辑的文字对象。")
        };
        var manifest = new WorksExtensionManifest("works.text-width", "全角英数转半角", new(1, 0), WorksObjectSnapshot.ApiVersion,
            session.Kind, session.Kind switch
            {
                DocumentKind.Text => [DocumentFormat.Works, DocumentFormat.Docx, DocumentFormat.Docm, DocumentFormat.Dotx,
                    DocumentFormat.Dotm, DocumentFormat.Doc, DocumentFormat.Text, DocumentFormat.Rtf, DocumentFormat.Odt, DocumentFormat.Html],
                DocumentKind.Workbook => [DocumentFormat.Works, DocumentFormat.Xlsx, DocumentFormat.Xlsm, DocumentFormat.Xltx,
                    DocumentFormat.Xltm, DocumentFormat.Xls, DocumentFormat.Xlsb, DocumentFormat.Xlt, DocumentFormat.Ods, DocumentFormat.Csv, DocumentFormat.Tsv],
                _ => [DocumentFormat.Works, DocumentFormat.Pptx, DocumentFormat.Potx, DocumentFormat.Ppsx,
                    DocumentFormat.Pptm, DocumentFormat.Potm, DocumentFormat.Ppsm, DocumentFormat.Ppt, DocumentFormat.Odp]
            }, true, session.Kind switch
            {
                DocumentKind.Text => [WorksObjectKind.Paragraph, WorksObjectKind.TableParagraph],
                DocumentKind.Workbook => [WorksObjectKind.Cell],
                _ => [WorksObjectKind.SlideElement, WorksObjectKind.SlideTableCell, WorksObjectKind.SlideNotes]
            }, WorksObjectPermissions.Read | scope);
        return session.RegisterExtension(manifest, ProposeAsync, manifest.Permissions,
            new(TimeSpan.FromSeconds(20), ObjectEdits.MaximumChanges, ObjectEdits.MaximumCharacters));
    }

    private static Task<WorksExtensionProposal> ProposeAsync(WorksObjectSnapshot view, CancellationToken token)
    {
        var edits = ImmutableArray.CreateBuilder<WorksObjectEdit>();
        int characters = 0, remaining = ObjectEdits.MaximumCharacters;
        foreach (var item in view.EnumerateObjects(cancellationToken: token))
        {
            if (item.IsFormula || item.IsRestricted || item.Text.Length == 0 ||
                item.Kind == WorksObjectKind.SlideElement && item.Role is not ("Text" or "Ellipse" or "Rectangle")) continue;
            var text = item.Text;
            char[]? changed = null;
            for (int i = 0; i < text.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (!Wide(text[i])) continue;
                int start = i;
                while (i + 1 < text.Length && Wide(text[i + 1])) i++;
                int length = i - start + 1;
                characters += length;
                if (item.Kind is WorksObjectKind.Paragraph or WorksObjectKind.TableParagraph)
                {
                    Add(WorksObjectEdit.ReplaceRange(item, start, length, string.Create(length, (text, start),
                        static (span, state) =>
                        {
                            for (int j = 0; j < span.Length; j++) span[j] = (char)(state.text[state.start + j] - 0xFEE0);
                        })));
                }
                else
                {
                    changed ??= text.ToCharArray();
                    for (int j = start; j <= i; j++) changed[j] = (char)(text[j] - 0xFEE0);
                }
            }
            if (changed is not null) Add(WorksObjectEdit.SetText(item, new string(changed)));
        }
        int objects = edits.Select(e => e.Target.Key).Distinct().Count();
        string summary = edits.Count == 0 ? "未发现需要转换的全角英文字母或数字。" :
            $"涉及 {objects} 个对象，共 {characters} 个字符。标点和空格保持原样。";
        return Task.FromResult(new WorksExtensionProposal(summary, edits.ToImmutable()));

        static bool Wide(char c) => c is >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ';
        void Add(WorksObjectEdit edit)
        {
            if (edits.Count == ObjectEdits.MaximumChanges || edit.Value.Length > remaining)
                throw WorksSdk.Error("EXTENSION_RESULT_LIMIT", "objects", "转换范围超过单次处理上限，未更改文档。", "在较小的文档中重试。");
            remaining -= edit.Value.Length;
            edits.Add(edit);
        }
    }
}
