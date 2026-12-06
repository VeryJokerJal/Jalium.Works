namespace Jalium.Works.Engine;

/// <summary>Resolves shared list templates and instance-level overrides, including Word style links.</summary>
internal sealed class TextListDefinitions(IEnumerable<TextListStyle> styles, IEnumerable<TextListInstance> lists,
    IEnumerable<TextNamedNumberingStyle> namedStyles)
{
    private readonly Dictionary<Guid, TextListStyle> _styles = styles.ToDictionary(style => style.Id);
    private readonly Dictionary<Guid, TextListInstance> _lists = lists.ToDictionary(list => list.Id);
    private readonly Dictionary<string, Guid> _named = namedStyles.ToDictionary(style => style.Id, style => style.ListId, StringComparer.Ordinal);
    private readonly Dictionary<Guid, TextListLevel?[]> _localLevels = [];
    private readonly Dictionary<Guid, TextListLevel?[]?> _resolved = [];

    internal TextListDefinitions(TextDocument document) : this(document.ListStyles, document.Lists, document.NumberingStyles) { }

    internal TextListLevel?[]? ForStyle(Guid id)
    {
        if (!_styles.TryGetValue(id, out var style)) return null;
        if (style.NumberingStyleId is not { } link) return LocalLevels(style);
        return _named.TryGetValue(link, out var list) ? ForList(list) : null;
    }

    internal TextListLevel?[]? ForList(Guid id)
    {
        if (_resolved.TryGetValue(id, out var levels)) return levels;

        var chain = new List<TextListInstance>();
        while (_lists.TryGetValue(id, out var list) && _styles.TryGetValue(list.StyleId, out var style))
        {
            if (_resolved.TryGetValue(id, out levels)) break;
            // Cache a null entry until this chain is unwound. Revisiting it identifies a cycle.
            _resolved.Add(id, null);
            chain.Add(list);
            if (style.NumberingStyleId is not { } link)
            {
                levels = LocalLevels(style);
                break;
            }
            if (!_named.TryGetValue(link, out id)) break;
        }

        for (int index = chain.Count - 1; index >= 0; index--)
        {
            var list = chain[index];
            if (levels is not null && !list.Overrides.IsEmpty)
            {
                levels = (TextListLevel?[])levels.Clone();
                foreach (var item in list.Overrides)
                {
                    var definition = item.Definition ?? levels[item.Level];
                    if (definition is not null)
                        levels[item.Level] = item.Start is { } start ? definition with { Start = start } : definition;
                }
            }
            _resolved[list.Id] = levels;
        }
        return levels;
    }

    private TextListLevel?[] LocalLevels(TextListStyle style)
    {
        if (_localLevels.TryGetValue(style.Id, out var levels)) return levels;
        levels = new TextListLevel?[TextNumbering.LevelLimit];
        foreach (var level in style.Levels) levels[level.Level] = level;
        _localLevels.Add(style.Id, levels);
        return levels;
    }
}
