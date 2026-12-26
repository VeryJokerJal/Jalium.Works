using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    internal override IReadOnlyList<EditorCommand> CreateEditorCommands()
    {
        if (_tools.Speech.IsOpen) return [];
        if (IsPageViewOpen)
            return !_showingMergePreview && _pageView is { } page ? page.PageCommands(this) : [];

        bool Body() => CanEdit && _inlineCellDraft is null && !HasInputComposition;
        bool Format() => Body() && Session?.Snapshot.Document is TextDocument
            { EditingProtection: not { RestrictFormatting: true, IsActive: true } };
        EditorCommand Style(string id, string name, string keywords, string mode) =>
            new(this, "word." + id, name, keywords, _tools.FormatCommand, mode, Format);
        EditorCommand Action(string id, string name, string keywords, WorksCommand command) =>
            new(this, "word." + id, name, keywords, command, available: () => !IsPageViewOpen);

        return
        [
            Style("bold", "加粗", "粗体 bold", "Bold"),
            Style("italic", "倾斜", "斜体 italic", "Italic"),
            Style("underline", "下划线", "underline", "Underline"),
            Action("page-view", "切换到页面视图", "分页 预览 page view", _tools.OpenPageViewCommand),
            Action("outline", "文档大纲", "导航 outline", _tools.ToggleOutlineCommand),
            Action("comments", "批注", "审阅 comments", _tools.ToggleCommentsCommand),
            Action("proofing", "拼写与校对", "检查 spelling proofing", _tools.ToggleProofingCommand),
            new(this, "word.speech", "听写与转录", "语音 录音 字幕 访谈 speech dictate transcript", _tools.Speech.Open, available: Body),
            Action("revisions", "修订", "审阅 track changes", _tools.ToggleRevisionsCommand),
            Action("styles", "样式检查器", "格式 styles", _tools.ToggleStylesCommand),
            new(this, "word.insert-table", "插入表格", "insert table", _tools.InsertTableCommand, available: Body),
            new(this, "word.insert-contents", "插入目录", "contents toc", _tools.InsertContentsCommand, available: Body),
            new(this, "word.update-fields", "更新域", "目录 fields", _tools.UpdateFieldsCommand, available: Body),
            Style("heading", "一级标题", "样式 heading 1", "Heading"),
            Style("subheading", "二级标题", "样式 heading 2", "Subheading"),
            Style("body", "正文样式", "normal body", "Body"),
            Style("left", "左对齐", "段落 align left", "Left"),
            Style("center", "居中对齐", "段落 align center", "Center"),
            Style("right", "右对齐", "段落 align right", "Right")
        ];
    }
}

public sealed partial class WordPageView
{
    internal IReadOnlyList<EditorCommand> PageCommands(WordEditor editor)
    {
        bool Editing() => ReferenceEquals(EditingHost, editor) && IsVisible && _editing && !HasInputComposition &&
            _editPoint is not null && _textLayout is not null && _snapshot?.Document is TextDocument
                { EditingProtection: not { RestrictFormatting: true, IsActive: true } };
        return
        [
            new(editor, "word.bold", "加粗", "粗体 bold", _tools.Character.Bold, available: Editing),
            new(editor, "word.italic", "倾斜", "斜体 italic", _tools.Character.Italic, available: Editing),
            new(editor, "word.underline", "下划线", "underline", _tools.Character.Underline, available: Editing),
            new(editor, "word.preview-cache", "预览缓存", "节省内存 清空 cache memory",
                _tools.Cache.Toggle, available: () => IsVisible && ReferenceEquals(EditingHost, editor))
        ];
    }
}
