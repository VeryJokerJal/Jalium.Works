using System.Globalization;

namespace Jalium.Works.Notes;

public sealed partial record NotesText
{
    /// <summary>Change a paragraph's role without replacing its text or link.</summary>
    public NotesText FormatBlock(int index, NotesBlockKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var block = At(index);
        return Replace(index, block with { Kind = kind, Checked = kind == NotesBlockKind.Task && block.Checked });
    }

    public NotesText ToggleTask(int index)
    {
        var block = At(index);
        if (block.Kind != NotesBlockKind.Task) throw new InvalidOperationException("请选择待办事项。");
        return Replace(index, block with { Checked = !block.Checked });
    }

    /// <summary>Accept an existing local note link or an HTTP(S) or mail address. Pass null to unlink.</summary>
    public NotesText SetBlockLink(int index, NotesSnapshot snapshot, string? address)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var block = At(index);
        if (address is null) return Replace(index, block with { Target = null, Url = null });
        address = address.Trim();
        if (NotesSdk.ResolveLink(snapshot, address) is { } target)
            return Replace(index, block with { Target = target, Url = null });
        if (!NotesValidation.Link(address))
            throw new ArgumentException("请输入本工作区的有效笔记链接、网页或邮件地址。", nameof(address));
        return Replace(index, block with { Target = null, Url = address });
    }

    /// <summary>Split at a UTF-16 selection. Empty list items finish the list. New tasks are unchecked.</summary>
    public NotesText SplitBlock(int index, int offset, int count = 0)
    {
        var block = At(index);
        Selection(block.Text, offset, count);
        bool list = block.Kind is NotesBlockKind.Bullet or NotesBlockKind.Numbered or NotesBlockKind.Task;
        if (list && block.Text.Length == 0) return FormatBlock(index, NotesBlockKind.Paragraph);
        if (Blocks.Length >= 1024) throw new InvalidDataException("每张文字卡最多 1024 段。");
        var left = block with { Text = block.Text[..offset] };
        var right = block with { Text = block.Text[(offset + count)..] };
        if (right.Text.Length == 0) right = new("", list ? block.Kind : NotesBlockKind.Paragraph);
        else if (offset == 0) left = new("", list ? block.Kind : NotesBlockKind.Paragraph);
        else right = right with { Checked = false };
        return new(Blocks.SetItem(index, left).Insert(index + 1, right));
    }

    /// <summary>Join adjacent blocks. Never expand a link to different text or discard an unrelated link.</summary>
    public NotesText JoinBlocks(int first)
    {
        var a = At(first);
        var b = At(first + 1);
        if (a.Text.Length != 0 && b.Text.Length != 0 && (a.Url != b.Url || a.Target != b.Target))
            throw new InvalidOperationException("这两段的链接不同，先移除或统一链接再合并。");
        if (a.Text.Length + b.Text.Length > 60_000) throw new InvalidDataException("合并后会超过每段 60,000 个字符的限制。");
        var joined = a.Text.Length == 0 ? b : a with { Text = a.Text + b.Text };
        return new(Blocks.SetItem(first, joined).RemoveAt(first + 1));
    }

    /// <summary>Replace a selection with blocks. Keep adjacent formatted text separate when merging would change its link.</summary>
    public NotesText PasteBlocks(int index, int offset, int count, NotesText fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var current = At(index);
        Selection(current.Text, offset, count);
        if (fragment.Blocks.IsDefaultOrEmpty || fragment.Blocks.Length > 1024)
            throw new ArgumentException("请选择有效的笔记内容。", nameof(fragment));
        if (fragment.Blocks.Length == 1 && Plain(fragment.Blocks[0]))
        {
            string replacement = current.Text.Remove(offset, count).Insert(offset, fragment.Blocks[0].Text);
            if (replacement.Length > 60_000) throw new InvalidDataException("粘贴将超过每段 60,000 个字符的限制。");
            return Replace(index, current with { Text = replacement });
        }
        var added = fragment.Blocks.ToBuilder();
        if (offset > 0)
        {
            var prefix = current with { Text = current.Text[..offset] };
            if (Plain(added[0]) && !Linked(prefix)) added[0] = prefix with { Text = prefix.Text + added[0].Text };
            else added.Insert(0, prefix);
        }
        if (offset + count < current.Text.Length)
        {
            var suffix = current with { Text = current.Text[(offset + count)..] };
            if (Plain(added[^1]) && !Linked(suffix)) added[^1] = suffix with { Text = added[^1].Text + suffix.Text };
            else added.Add(suffix);
        }
        if (Blocks.Length - 1 + added.Count > 1024 || added.Any(b => b.Text.Length > 60_000))
            throw new InvalidDataException("粘贴后超过文字卡容量，请拆成几张卡片。");
        return new(Blocks.RemoveAt(index).InsertRange(index, added));
        static bool Plain(NotesBlock b) => b.Kind == NotesBlockKind.Paragraph && !Linked(b);
        static bool Linked(NotesBlock b) => b.Url is not null || b.Target is not null;
    }

    private NotesText Replace(int index, NotesBlock block) => Blocks[index] == block ? this : new(Blocks.SetItem(index, block));

    private NotesBlock At(int index) => (uint)index < (uint)Blocks.Length ? Blocks[index] :
        throw new ArgumentOutOfRangeException(nameof(index));

    internal static void Selection(string text, int offset, int count)
    {
        if (offset < 0 || offset > text.Length || count < 0 || count > text.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(offset));
        var boundaries = StringInfo.ParseCombiningCharacters(text);
        if (!Boundary(offset) || !Boundary(offset + count))
            throw new ArgumentException("请选择完整的文字或符号。", nameof(offset));
        bool Boundary(int p) => p == text.Length || Array.BinarySearch(boundaries, p) >= 0;
    }
}
