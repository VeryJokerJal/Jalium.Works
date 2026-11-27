using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _proofingRequest = new();
    private WordProofingPanel? _proofing;
    private DocumentSnapshot? _proofingSnapshot;

    public static readonly DependencyProperty ProofingVisibilityProperty = DependencyProperty.Register(nameof(ProofingVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty ProofingProviderProperty = DependencyProperty.Register(nameof(ProofingProvider), typeof(IWordProofingProvider),
        typeof(WordEditor), new PropertyMetadata(null, (owner, _) => ((WordEditor)owner).InvalidateProofing()));
    public static readonly DependencyProperty ProofingDictionaryProperty = DependencyProperty.Register(nameof(ProofingDictionary),
        typeof(ImmutableArray<TextProofingTerm>), typeof(WordEditor),
        new PropertyMetadata(ImmutableArray<TextProofingTerm>.Empty, (owner, _) => ((WordEditor)owner).InvalidateProofing()));

    public Visibility ProofingVisibility { get => (Visibility)GetValue(ProofingVisibilityProperty)!; private set => SetValue(ProofingVisibilityProperty, value); }
    public IWordProofingProvider? ProofingProvider { get => GetValue(ProofingProviderProperty) as IWordProofingProvider; set => SetValue(ProofingProviderProperty, value); }
    public ImmutableArray<TextProofingTerm> ProofingDictionary
    {
        get => (ImmutableArray<TextProofingTerm>)GetValue(ProofingDictionaryProperty)!;
        set { TextProofing.ValidateTerms(value); SetValue(ProofingDictionaryProperty, value); }
    }
    public event EventHandler<TextProofingTerm>? PersonalProofingWordAdded;

    private void BindProofing()
    {
        UnbindProofing();
        _proofing = GetTemplateChild("PART_Proofing") as WordProofingPanel;
        if (_proofing is null) return;
        _proofing.Dismissed += ProofingDismissed;
        _proofing.ActionRequested += ProofingAction;
    }

    private void UnbindProofing()
    {
        CloseProofing();
        if (_proofing is null) return;
        _proofing.Dismissed -= ProofingDismissed;
        _proofing.ActionRequested -= ProofingAction;
        _proofing = null;
    }

    private void ToggleProofing()
    {
        if (ProofingVisibility == Visibility.Visible) { CloseProofing(); return; }
        if (_proofing is not { } panel || Session?.Snapshot.Document is not TextDocument document) return;
        CloseComments(); CloseRevisions(); CloseDecorations(); CloseNotes(); CloseReferences();
        _tools.Figures.Close();
        ClosePageView(restoreFocus: false);
        ProofingVisibility = Visibility.Visible;
        panel.CanModify = CanEdit;
        panel.SetDocumentOptions(document.Proofing);
        _ = RunProofingAsync();
    }

    private void CloseProofing()
    {
        CloseStyleInspector();
        _proofingRequest.Cancel();
        _proofingSnapshot = null;
        ProofingVisibility = Visibility.Collapsed;
        if (_proofing is not { } panel) return;
        panel.Report = null;
        panel.CanModify = false;
        panel.Status = "";
    }

    private void ProofingDismissed(object? sender, EventArgs args) => CloseProofing();

    private void InvalidateProofing()
    {
        _proofingRequest.Cancel();
        _proofingSnapshot = null;
        if (_proofing is not { } panel || ProofingVisibility != Visibility.Visible) return;
        panel.Report = null;
        panel.Status = "请重新检查当前文档。";
    }

    private void RefreshProofing(DocumentSnapshot snapshot)
    {
        if (_proofing is not { } panel || ProofingVisibility != Visibility.Visible || snapshot.Document is not TextDocument document) return;
        panel.CanModify = CanEdit && !IsPageViewOpen;
        if (_proofingSnapshot is not { } previous || previous == snapshot) return;
        if ((previous.Document as TextDocument)?.Proofing != document.Proofing) panel.SetDocumentOptions(document.Proofing);
        InvalidateProofing();
    }

    private async Task RunProofingAsync(bool synonyms = false)
    {
        if (Session?.Snapshot is not { Document: TextDocument document } snapshot || _proofing is not { } panel) return;
        var options = new WordProofingOptions { PersonalDictionary = ProofingDictionary };
        if (synonyms)
        {
            if (ReadNavigationRange(document) is not { } range)
            {
                panel.Status = "请将光标放在要查找同义词的正文段落中。";
                return;
            }
            options = options with { Features = WordProofingFeatures.Synonyms, ParagraphIds = [range.ParagraphId] };
        }
        using var request = _proofingRequest.Begin();
        if (request is null) return;
        _proofingSnapshot = snapshot;
        panel.Report = null;
        panel.Status = synonyms ? "正在查找同义词…" : "正在检查正文…";
        try
        {
            var result = await WordSdk.ProofreadAsync(snapshot, ProofingProvider, options, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(_proofing, panel) || Session?.Snapshot != snapshot) return;
                panel.Report = result;
                string summary = !result.Enabled ? "已关闭本文档校对。" : result.Suggestions.IsEmpty ? "未找到建议。" :
                    result.HasMore ? $"显示前 {result.Suggestions.Length} 条建议。" : $"{result.Suggestions.Length} 条建议";
                if (!result.UnavailableLanguages.IsEmpty)
                    summary += " 当前服务没有以下语言的所选功能：" + string.Join("、", result.UnavailableLanguages);
                panel.Status = summary;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => panel.Status = error.Message).ConfigureAwait(false);
        }
    }

    private void ProofingAction(object? sender, WordProofingAction action)
    {
        if (_proofing is not { } panel || Session is not { } session || session.Snapshot is not { Document: TextDocument document } snapshot) return;
        var suggestion = action.Suggestion;
        if (action.Kind is WordProofingActionKind.Check or WordProofingActionKind.Synonyms)
        {
            _ = RunProofingAsync(action.Kind == WordProofingActionKind.Synonyms);
            return;
        }
        if (action.Kind == WordProofingActionKind.Locate && suggestion is not null && suggestion.Revision == snapshot.Revision)
        {
            if (!NavigateTo(suggestion.ParagraphId, suggestion.Start, suggestion.OriginalText.Length))
                panel.Status = "该建议位于表格内。可直接应用，或在表格窗格中查看。";
            return;
        }
        try
        {
            var settings = document.Proofing ?? new TextProofingSettings();
            bool needsSuggestion = action.Kind is WordProofingActionKind.Accept or WordProofingActionKind.IgnoreWord or
                WordProofingActionKind.IgnoreRule or WordProofingActionKind.AddPersonalWord;
            if (needsSuggestion && (suggestion is null || suggestion.Revision != snapshot.Revision || suggestion.DocumentId != document.Id))
                throw new EditConflictException("校对建议已经过期。请重新检查当前文档。");
            if (action.Kind == WordProofingActionKind.AddPersonalWord)
            {
                var words = AddTerm(ProofingDictionary, suggestion!);
                if (words == ProofingDictionary) return;
                ProofingDictionary = words;
                PersonalProofingWordAdded?.Invoke(this, words[^1]);
                _ = RunProofingAsync();
                return;
            }
            if (!panel.CanModify) return;
            DocumentEdit? edit = action.Kind switch
            {
                WordProofingActionKind.Accept => new ApplyTextProofingSuggestion(suggestion!, action.ReplacementIndex, CurrentRevisionAuthor, DateTimeOffset.UtcNow, Guid.NewGuid()),
                WordProofingActionKind.IgnoreWord => new SetTextProofingSettings(settings with { IgnoredWords = AddTerm(settings.IgnoredWords, suggestion!) }),
                WordProofingActionKind.IgnoreRule => new SetTextProofingSettings(settings with
                {
                    IgnoredRules = settings.IgnoredRules.Add(new(suggestion!.Language, suggestion.RuleId))
                }),
                WordProofingActionKind.ToggleEnabled => new SetTextProofingSettings(settings with { Enabled = !settings.Enabled }),
                WordProofingActionKind.SetLanguage => new SetTextProofingSettings(settings with { DefaultLanguage = action.Language }),
                WordProofingActionKind.SetParagraphLanguage or WordProofingActionKind.ToggleParagraph => ParagraphEdit(document, action),
                _ => null
            };
            if (edit is null) return;
            session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", edit, "Desktop"));
            if (session.Snapshot.Document is TextDocument current) panel.SetDocumentOptions(current.Proofing);
            _ = RunProofingAsync();
        }
        catch (Exception error) { panel.Status = error.Message; }
    }

    private SetParagraphProofing ParagraphEdit(TextDocument document, WordProofingAction action)
    {
        if (ReadNavigationRange(document) is not { } range)
            throw new InvalidOperationException("请将光标放在要设置的正文段落中。");
        var options = TextProofing.Find(document, range.ParagraphId).Proofing ?? new TextParagraphProofing();
        var next = action.Kind == WordProofingActionKind.ToggleParagraph
            ? options with { Disabled = !options.Disabled } : options with { Language = action.Language };
        return new(range.ParagraphId, next == new TextParagraphProofing() ? null : next);
    }

    private static ImmutableArray<TextProofingTerm> AddTerm(ImmutableArray<TextProofingTerm> words, TextProofingSuggestion suggestion) =>
        words.Any(word => word.Language.Equals(suggestion.Language, StringComparison.OrdinalIgnoreCase) &&
            word.Word.Equals(suggestion.OriginalText, StringComparison.OrdinalIgnoreCase)) ? words : words.Add(new(suggestion.Language, suggestion.OriginalText));
}
