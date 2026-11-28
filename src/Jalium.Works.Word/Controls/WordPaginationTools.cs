using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class SectionTools
    {
        private TextParagraphPagination _pagination = TextParagraphPagination.Empty;
        private int _pagingSelectionCount;
        private bool _canAdjustPagination, _canResetPagination;

        public WorksCommand InsertPageBreak { get; }
        public WorksCommand ChangePagination { get; }
        public WorksCommand ResetPagination { get; }
        public bool WidowControl => _pagination.WidowControl == true;
        public bool KeepWithNext => _pagination.KeepWithNext == true;
        public bool KeepTogether => _pagination.KeepTogether == true;
        public bool PageBreakBefore => _pagination.PageBreakBefore == true;
        public string PaginationTarget => _pagingSelectionCount switch
        {
            0 => "请在正文选择段落", 1 => "当前段落", _ => $"已选 {_pagingSelectionCount} 段"
        };

        internal void RefreshPagination()
        {
            if (!IsOpen) return;
            var document = _owner.Session?.Snapshot.Document as TextDocument;
            var selected = document is not null ? SelectedParagraphs(document) : [];
            var combined = TextParagraphPagination.Empty;
            if (!selected.IsEmpty)
            {
                var styles = new TextStyleResolver(document!.Styles);
                var values = selected.Select(paragraph => TextStyleResolver.Pagination(paragraph, styles.ForParagraph(paragraph))).ToArray();
                combined = new(values.All(value => value.WidowControl != false), values.All(value => value.KeepWithNext == true),
                    values.All(value => value.KeepTogether == true), values.All(value => value.PageBreakBefore == true));
            }
            if (_pagination != combined)
            {
                _pagination = combined;
                Notify(nameof(WidowControl));
                Notify(nameof(KeepWithNext));
                Notify(nameof(KeepTogether));
                Notify(nameof(PageBreakBefore));
            }
            if (_pagingSelectionCount != selected.Length)
            {
                _pagingSelectionCount = selected.Length;
                Notify(nameof(PaginationTarget));
            }
            _canAdjustPagination = _owner.CanEdit && document?.EditingProtection?.IsActive != true && !selected.IsEmpty;
            _canResetPagination = _canAdjustPagination && selected.Any(paragraph => paragraph.Pagination is not null);
            ChangePagination.Requery();
            ResetPagination.Requery();
        }

        private ImmutableArray<TextParagraph> SelectedParagraphs(TextDocument document)
        {
            if (_owner._editor is not { } editor || _owner.RichPasteSelection(editor, document) is not { } selection)
                return [];
            int first = DocumentValidation.FindIndex(document.Paragraphs, paragraph => paragraph.Id == selection.Start.ParagraphId);
            int last = DocumentValidation.FindIndex(document.Paragraphs, paragraph => paragraph.Id == selection.End.ParagraphId);
            if (last > first && selection.End.Offset == 0) last--;
            return first >= 0 && last >= first ? document.Paragraphs.Slice(first, last - first + 1) : [];
        }

        private void ApplyPagination(string? option)
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session?.Snapshot.Document is not TextDocument document) return;
            var selected = SelectedParagraphs(document);
            if (selected.IsEmpty) return;
            RefreshPagination();
            var edits = selected.Select(paragraph =>
            {
                var value = paragraph.Pagination ?? TextParagraphPagination.Empty;
                return (DocumentEdit)new SetTextParagraphPagination(paragraph.Id, option switch
                {
                    nameof(WidowControl) => value with { WidowControl = !WidowControl },
                    nameof(KeepWithNext) => value with { KeepWithNext = !KeepWithNext },
                    nameof(KeepTogether) => value with { KeepTogether = !KeepTogether },
                    nameof(PageBreakBefore) => value with { PageBreakBefore = !PageBreakBefore },
                    _ => null
                });
            }).ToImmutableArray();
            _owner.Execute(edits.Length == 1 ? edits[0] : new EditBatch(edits));
        }
    }
}
