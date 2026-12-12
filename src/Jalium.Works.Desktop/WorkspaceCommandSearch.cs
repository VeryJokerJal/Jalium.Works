namespace Jalium.Works.Desktop;

internal sealed record WorkspaceAction(string Id, string Title, string Group, string Icon, string Keywords,
    Func<bool> Available, Action Invoke, string Shortcut = "", bool CanAssign = true);

internal static class WorkspaceCommandSearch
{
    // Tokenize once per edit. Require all tokens, allowing the group, translated name and key
    // to supply different parts of the same query. Ties preserve the editor's suggested order.
    internal static WorkspaceAction[] Find(IEnumerable<WorkspaceAction> commands, string query,
        IReadOnlyDictionary<string, string>? shortcuts)
    {
        var terms = query.Trim().TrimStart('>').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return commands.Select(command => (Command: command, Score: Score(command)))
            .Where(item => item.Score >= 0)
            .OrderByDescending(item => item.Command.Available())
            .ThenByDescending(item => item.Score)
            .Select(item => item.Command).ToArray();

        int Score(WorkspaceAction item)
        {
            if (terms.Length == 0) return 0;
            int score = 0;
            var extra = WorkspaceShortcuts.For(shortcuts, item.Id);
            const StringComparison match = StringComparison.OrdinalIgnoreCase;
            foreach (var term in terms)
            {
                if (item.Title.Equals(term, match)) score += 12;
                else if (item.Title.StartsWith(term, match)) score += 8;
                else if (item.Title.Contains(term, match)) score += 6;
                else if (item.Shortcut.Equals(term, match) || extra.Equals(term, match)) score += 12;
                else if (item.Keywords.Contains(term, match) || item.Id.Contains(term, match)) score += 4;
                else if (item.Group.Contains(term, match) || item.Shortcut.Contains(term, match) || extra.Contains(term, match)) score++;
                else return -1;
            }
            return score;
        }
    }
}

internal static class WorkspaceShortcuts
{
    // Keep text entry, AltGr and existing editor, workspace and IME shortcuts out of the assignable set.
    internal const string Prefix = "Ctrl+Shift+";

    internal static bool IsAllowed(string? chord)
    {
        if (chord is null || !chord.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        string key = chord[Prefix.Length..];
        return key switch
        {
            "F" or "G" or "H" or "K" or "N" or "O" or "P" or "Q" or "S" or "U" or "W" or "Y" or "Z" => false,
            [>= 'A' and <= 'Z'] or [>= '0' and <= '9'] or ['F', >= '1' and <= '9'] or "F10" or "F11" or "F12" => true,
            _ => false
        };
    }

    internal static string For(IReadOnlyDictionary<string, string>? bindings, string id) =>
        bindings is not null && bindings.TryGetValue(id, out string? chord) && IsAllowed(chord) ? chord : "";

    internal static string? Owner(IReadOnlyDictionary<string, string>? bindings, string chord) =>
        bindings?.FirstOrDefault(pair => pair.Value == chord).Key;

    // Reject ambiguous bindings from a hand-edited or partially upgraded profile.
    internal static Dictionary<string, string> Load(IReadOnlyDictionary<string, string>? saved) =>
        (saved ?? new Dictionary<string, string>()).Where(item =>
                item.Key.Length is > 0 and <= 96 && IsAllowed(item.Value))
            .GroupBy(item => item.Value, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Single().Key, group => group.Key, StringComparer.Ordinal);

    internal static Dictionary<string, string> Change(IReadOnlyDictionary<string, string>? previous, string id, string chord)
    {
        var updated = Load(previous);
        updated.Remove(id);
        if (chord.Length == 0) return updated;
        if (!IsAllowed(chord)) throw new ArgumentException("该组合键不可分配。", nameof(chord));
        if (Owner(updated, chord) is not null) throw new InvalidOperationException("该快捷键已分配给其他命令。");
        updated[id] = chord;
        return updated;
    }
}
