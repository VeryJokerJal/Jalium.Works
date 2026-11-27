using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordProofingActionKind { Check, Synonyms, Locate, Accept, IgnoreWord, IgnoreRule, AddPersonalWord, SetLanguage, SetParagraphLanguage, ToggleEnabled, ToggleParagraph }

public sealed record WordProofingAction(WordProofingActionKind Kind, TextProofingSuggestion? Suggestion = null, int ReplacementIndex = 0,
    string? Language = null);

/// <summary>A lookless panel for reviewing proofing results and requesting document edits.</summary>
public sealed class WordProofingPanel : Control
{
    private readonly ProofingModel _model;

    static WordProofingPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordProofingPanel), new FrameworkPropertyMetadata(typeof(WordProofingPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProofingModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProofingRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReplacementRow))]
    public WordProofingPanel() => _model = new(this);

    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(nameof(Report), typeof(WordProofingReport),
        typeof(WordProofingPanel), new PropertyMetadata(null, (owner, _) => ((WordProofingPanel)owner)._model.ReplaceResults()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordProofingPanel), new PropertyMetadata(false, (owner, _) => ((WordProofingPanel)owner)._model.Requery()));

    public WordProofingReport? Report { get => GetValue(ReportProperty) as WordProofingReport; set => SetValue(ReportProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler? Dismissed;
    public event EventHandler<WordProofingAction>? ActionRequested;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ProofingSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    internal string Status { set => _model.Status = value; }
    internal void SetDocumentOptions(TextProofingSettings? options)
    {
        _model.Language = options?.DefaultLanguage ?? "";
        _model.EnabledLabel = options?.Enabled == false ? "启用校对" : "关闭校对";
    }

    private sealed record ProofingRow(TextProofingSuggestion Suggestion)
    {
        public string Text => Suggestion.OriginalText;
        public string Detail => Suggestion.Kind switch
        {
            TextProofingKind.Spelling => "拼写", TextProofingKind.Grammar => "语法",
            TextProofingKind.AutoCorrection => "自动更正建议", _ => "同义词"
        } + " · " + Suggestion.Language;
    }

    private sealed record ReplacementRow(int Index, string Value)
    {
        public string Label => Value.Length == 0 ? "删除此处" : Value;
    }

    private sealed class ProofingModel : Bindable
    {
        private readonly WordProofingPanel _owner;
        private ProofingRow? _selected;
        private ReplacementRow? _replacement;
        private string _status = "", _language = "", _enabledLabel = "关闭校对";

        internal ProofingModel(WordProofingPanel owner)
        {
            _owner = owner;
            Dismiss = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Check = new(() => Request(WordProofingActionKind.Check));
            Synonyms = new(() => Request(WordProofingActionKind.Synonyms));
            Locate = new(() => Request(WordProofingActionKind.Locate), () => Selected is not null);
            Accept = new(() => Request(WordProofingActionKind.Accept), () => owner.CanModify && Selected is not null && Replacement is not null);
            IgnoreRule = new(() => Request(WordProofingActionKind.IgnoreRule), () => owner.CanModify && Selected is not null);
            IgnoreWord = new(() => Request(WordProofingActionKind.IgnoreWord), () => owner.CanModify && CanAddWord);
            AddPersonalWord = new(() => Request(WordProofingActionKind.AddPersonalWord), () => CanAddWord);
            SetLanguage = new(() => Request(WordProofingActionKind.SetLanguage), () => owner.CanModify);
            SetParagraphLanguage = new(() => Request(WordProofingActionKind.SetParagraphLanguage), () => owner.CanModify);
            ToggleEnabled = new(() => Request(WordProofingActionKind.ToggleEnabled), () => owner.CanModify);
            ToggleParagraph = new(() => Request(WordProofingActionKind.ToggleParagraph), () => owner.CanModify);
        }

        public WorksCommand Dismiss { get; }
        public WorksCommand Check { get; }
        public WorksCommand Synonyms { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Accept { get; }
        public WorksCommand IgnoreRule { get; }
        public WorksCommand IgnoreWord { get; }
        public WorksCommand AddPersonalWord { get; }
        public WorksCommand SetLanguage { get; }
        public WorksCommand SetParagraphLanguage { get; }
        public WorksCommand ToggleEnabled { get; }
        public WorksCommand ToggleParagraph { get; }
        public ImmutableArray<ProofingRow> Items { get; private set; } = [];
        public ImmutableArray<ReplacementRow> Replacements { get; private set; } = [];
        public string Status { get => _status; set => Set(ref _status, value); }
        public string Language { get => _language; set => Set(ref _language, value); }
        public string EnabledLabel { get => _enabledLabel; set => Set(ref _enabledLabel, value); }
        public string Explanation => Selected?.Suggestion.Explanation ?? "";
        public Visibility ResultVisibility => UiState.Visible(Selected is not null);
        private bool CanAddWord => Selected?.Suggestion is { Kind: TextProofingKind.Spelling or TextProofingKind.AutoCorrection } item &&
            item.OriginalText.Length <= TextProofing.MaximumWord && !item.OriginalText.Any(char.IsWhiteSpace);

        public ProofingRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                Replacements = value?.Suggestion.Replacements.Select((text, index) => new ReplacementRow(index, text)).ToImmutableArray() ?? [];
                Notify(nameof(Replacements));
                Replacement = Replacements.FirstOrDefault();
                Notify(nameof(Explanation));
                Notify(nameof(ResultVisibility));
                Requery();
            }
        }

        public ReplacementRow? Replacement
        {
            get => _replacement;
            set { if (Set(ref _replacement, value)) Accept.Requery(); }
        }

        internal void ReplaceResults()
        {
            Items = _owner.Report?.Suggestions.Select(item => new ProofingRow(item)).ToImmutableArray() ?? [];
            Notify(nameof(Items));
            Selected = Items.FirstOrDefault();
        }

        internal void Requery()
        {
            Locate.Requery(); Accept.Requery(); IgnoreWord.Requery(); IgnoreRule.Requery(); AddPersonalWord.Requery();
            SetLanguage.Requery(); SetParagraphLanguage.Requery(); ToggleEnabled.Requery(); ToggleParagraph.Requery();
        }

        private void Request(WordProofingActionKind kind) => _owner.ActionRequested?.Invoke(_owner,
            new(kind, Selected?.Suggestion, Replacement?.Index ?? 0, string.IsNullOrWhiteSpace(Language) ? null : Language.Trim()));
    }
}
