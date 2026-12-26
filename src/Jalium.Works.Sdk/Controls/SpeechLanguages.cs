using System.Diagnostics.CodeAnalysis;
using Jalium.UI;

namespace Jalium.Works.Sdk.UI;

/// <summary>Language choices shared by dictation, live captions and translation.</summary>
internal sealed class SpeechLanguages : Bindable
{
    private static readonly (string Tag, string Name)[] Choices =
    [
        ("zh-CN", "普通话"), ("zh-TW", "中文（繁体）"), ("en-US", "英语"), ("ja-JP", "日语"),
        ("ko-KR", "韩语"), ("fr-FR", "法语"), ("de-DE", "德语"), ("es-ES", "西班牙语")
    ];
    private readonly string _label;
    private readonly Action<string> _changed;
    private bool _expanded;
    private string _tag;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SpeechLanguages))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Option))]
    internal SpeechLanguages(string label, string tag, Action<string> changed)
    {
        _label = label;
        _tag = tag;
        _changed = changed;
        Toggle = new(() => Expand(!_expanded));
        Options = [.. Choices.Select(item => new Option(item.Name, item.Tag, this))];
    }

    public string Tag => _tag;
    public string Caption => _label + " · " + (Choices.FirstOrDefault(item => item.Tag == _tag).Name ?? _tag);
    public WorksCommand Toggle { get; }
    public Option[] Options { get; }
    public bool IsExpanded => _expanded;
    public Visibility Expanded => UiState.Visible(_expanded);

    internal void Expand(bool value)
    {
        if (Set(ref _expanded, value, nameof(IsExpanded))) Notify(nameof(Expanded));
    }

    internal void Select(string tag)
    {
        Expand(false);
        if (_tag == tag) return;
        _tag = tag;
        Notify(nameof(Tag)); Notify(nameof(Caption));
        foreach (var option in Options) option.Refresh();
        _changed(tag);
    }

    internal sealed class Option(string name, string tag, SpeechLanguages owner) : Bindable
    {
        public string Name => name;
        public bool Current => owner.Tag == tag;
        public string AccessibleName => Current ? $"{name}，已选择" : name;
        public WorksCommand Choose { get; } = new(() => owner.Select(tag));
        internal void Refresh() { Notify(nameof(Current)); Notify(nameof(AccessibleName)); }
    }
}
