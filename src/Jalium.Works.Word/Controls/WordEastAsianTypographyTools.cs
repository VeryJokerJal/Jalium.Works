using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class SectionTools
    {
        private DocumentSnapshot? _eastAsianSnapshot;
        private ImmutableArray<Guid> _eastAsianParagraphs = [];
        private (int Kinsoku, int Latin, int Digits, int Compression) _savedEastAsian;
        private int _eastAsianKinsoku, _eastAsianLatin, _eastAsianDigits, _eastAsianCompression;

        public int EastAsianKinsoku { get => _eastAsianKinsoku; set => SetEastAsianOption(ref _eastAsianKinsoku, value); }
        public int EastAsianLatin { get => _eastAsianLatin; set => SetEastAsianOption(ref _eastAsianLatin, value); }
        public int EastAsianDigits { get => _eastAsianDigits; set => SetEastAsianOption(ref _eastAsianDigits, value); }
        public int EastAsianCompression { get => _eastAsianCompression; set => SetEastAsianOption(ref _eastAsianCompression, value); }

        public bool HasEastAsianParagraphs => !_eastAsianParagraphs.IsEmpty;
        public string EastAsianTarget => _eastAsianParagraphs.Length switch
        {
            0 => "请在正文选择段落",
            1 => "当前段落",
            int count => $"已选 {count} 段"
        };

        public bool CanSetEastAsianTypography => ParagraphLayoutOpen && _owner.CanEdit &&
            _eastAsianSnapshot?.Document is TextDocument { EditingProtection: not { IsActive: true } };

        private bool CanApplyEastAsianTypography => CanSetEastAsianTypography &&
            (EastAsianCompression != _savedEastAsian.Compression || HasEastAsianParagraphs &&
                (HasParagraphChange(EastAsianKinsoku, _savedEastAsian.Kinsoku) ||
                 HasParagraphChange(EastAsianLatin, _savedEastAsian.Latin) ||
                 HasParagraphChange(EastAsianDigits, _savedEastAsian.Digits)));

        private static bool HasParagraphChange(int value, int saved) => value != 0 && value != saved;

        private void SetEastAsianOption(ref int field, int value, [CallerMemberName] string? property = null)
        {
            if (value is >= 0 and <= 3 && Set(ref field, value, property)) ApplyParagraphLayout.Requery();
        }

        private void RefreshEastAsianTypography(DocumentSnapshot? snapshot)
        {
            var document = snapshot?.Document as TextDocument;
            ImmutableArray<TextParagraph> selected = document is null ? [] : SelectedParagraphs(document);
            var ids = selected.Select(paragraph => paragraph.Id).ToImmutableArray();
            if (ReferenceEquals(snapshot, _eastAsianSnapshot) && ids.AsSpan().SequenceEqual(_eastAsianParagraphs.AsSpan())) return;

            _eastAsianSnapshot = snapshot;
            _eastAsianParagraphs = ids;
            _savedEastAsian = (
                ParagraphOption(selected, typography => typography.UseKinsoku),
                ParagraphOption(selected, typography => typography.SpaceLatin),
                ParagraphOption(selected, typography => typography.SpaceDigits),
                document?.PunctuationCompression is { } compression ? (int)compression + 1 : 0);
            EastAsianKinsoku = _savedEastAsian.Kinsoku;
            EastAsianLatin = _savedEastAsian.Latin;
            EastAsianDigits = _savedEastAsian.Digits;
            EastAsianCompression = _savedEastAsian.Compression;
            Notify(nameof(EastAsianTarget));
            Notify(nameof(HasEastAsianParagraphs));
            Notify(nameof(CanSetEastAsianTypography));
            ApplyParagraphLayout.Requery();

            static int ParagraphOption(ImmutableArray<TextParagraph> paragraphs, Func<TextTypography, bool?> read)
            {
                if (paragraphs.IsEmpty) return 0;
                bool? value = paragraphs[0].Typography is { } first ? read(first) : null;
                return paragraphs.All(paragraph => (paragraph.Typography is { } current ? read(current) : null) == value)
                    ? value switch { true => 2, false => 3, null => 1 }
                    : 0;
            }
        }

        private void ApplyEastAsianTypography()
        {
            if (!CanApplyEastAsianTypography || _eastAsianSnapshot is not { } baseline) return;
            var paragraphs = _eastAsianParagraphs;
            var edit = new SetTextEastAsianTypography(paragraphs,
                ParagraphChange(EastAsianKinsoku, _savedEastAsian.Kinsoku),
                ParagraphChange(EastAsianLatin, _savedEastAsian.Latin),
                ParagraphChange(EastAsianDigits, _savedEastAsian.Digits),
                EastAsianCompression == _savedEastAsian.Compression ? TextPunctuationCompressionChange.Unchanged
                    : (TextPunctuationCompressionChange)(EastAsianCompression + 1));
            if (!_owner.TryCommitPendingInput() || _owner.Session is not { } session) return;
            var current = session.Snapshot;
            RefreshEastAsianTypography(current);
            if (!ReferenceEquals(current, baseline) || !_eastAsianParagraphs.AsSpan().SequenceEqual(paragraphs.AsSpan()))
            {
                FormatError = "正文或选区已变化，请重新检查中文排版设置。";
                return;
            }

            try
            {
                session.Execute(EditCommand.Create(baseline, edit, "Desktop"));
                FormatError = "";
                RefreshEastAsianTypography(session.Snapshot);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException)
            {
                FormatError = error.Message;
            }
        }

        private static TextTypographyChange ParagraphChange(int value, int saved) =>
            HasParagraphChange(value, saved) ? (TextTypographyChange)value : TextTypographyChange.Unchanged;
    }
}
