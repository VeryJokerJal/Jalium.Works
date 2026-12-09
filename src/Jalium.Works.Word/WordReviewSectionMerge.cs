using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed partial class WordReviewMergePlanner
{
    private Func<Branch, Resolution, PhysicalParagraphMark[]> PlanSectionMarks()
    {
        if (!WordReviewSections.Aligned(_baseline, _current, _left.AfterToBefore) ||
            !WordReviewSections.Aligned(_baseline, _incoming, _right.AfterToBefore))
            return (branch, _) => [.. branch.SectionMarks];

        var changes = new (PhysicalParagraphMark? Current, PhysicalParagraphMark? Incoming, Func<Resolution, bool> ChooseIncoming)[_baseline.SectionBreaks.Length];
        for (int index = 0; index < changes.Length; index++)
        {
            _token.ThrowIfCancellationRequested();
            Guid baselineId = _baseline.SectionBreaks[index].AfterParagraphId;
            Guid currentId = _current.SectionBreaks[index].AfterParagraphId;
            Guid incomingId = _incoming.SectionBreaks[index].AfterParagraphId;
            var baseline = _originalSectionMarks.TryGetValue(baselineId, out var original) ? original : (PhysicalParagraphMark?)null;
            var current = _left.SectionMark(currentId);
            var incoming = _right.SectionMark(incomingId);
            changes[index] = (current, incoming, Pick(baseline, current, incoming,
                (left, right) => left?.Kind == right?.Kind && left?.Removed == right?.Removed && left?.AdoptFollowingStart == right?.AdoptFollowingStart,
                WordReviewPart.SectionStructure,
                () => Boundary(_baseContent, baselineId), () => Boundary(_currentContent, currentId), () => Boundary(_incomingContent, incomingId)));
        }
        return (branch, resolution) =>
        {
            var marks = new List<PhysicalParagraphMark>();
            for (int index = 0; index < changes.Length; index++)
            {
                var change = changes[index];
                if ((change.ChooseIncoming(resolution) ? change.Incoming : change.Current) is { } mark)
                    marks.Add(mark with { ParagraphId = branch.Document.SectionBreaks[index].AfterParagraphId });
            }
            return [.. marks];
        };

        static WordReviewFragment Boundary(WordReviewContent content, Guid id) =>
            content.Paragraph(content.Document.Paragraphs.First(item => item.Id == id), summary: "分节符");
    }

    private SectionFormatPlan[]? PlanSectionFormats()
    {
        if (!WordReviewSections.Aligned(_baseline, _current, _left.AfterToBefore) ||
            !WordReviewSections.Aligned(_baseline, _incoming, _right.AfterToBefore))
            return null;

        var currentMarks = _current.StructureRevisions.OfType<TextSectionFormatRevision>().ToDictionary(item => item.AfterParagraphId ?? Guid.Empty);
        var incomingMarks = _incoming.StructureRevisions.OfType<TextSectionFormatRevision>().ToDictionary(item => item.AfterParagraphId ?? Guid.Empty);
        var plans = new SectionFormatPlan[_baseline.SectionBreaks.Length + 1];
        for (int index = 0; index < plans.Length; index++)
        {
            _token.ThrowIfCancellationRequested();
            var before = TextSectionFormatRevisions.Capture(_baseline, index);
            var left = TextSectionFormatRevisions.Capture(_current, index);
            var right = TextSectionFormatRevisions.Capture(_incoming, index);
            var leftMark = currentMarks.GetValueOrDefault(WordReviewSections.Anchor(_current, index) ?? Guid.Empty);
            var rightMark = incomingMarks.GetValueOrDefault(WordReviewSections.Anchor(_incoming, index) ?? Guid.Empty);
            bool changedLeft = !TextSectionFormatRevisions.SameAt(_baseline, index, before, _current, index, left);
            bool changedRight = !TextSectionFormatRevisions.SameAt(_baseline, index, before, _incoming, index, right);
            bool same = TextSectionFormatRevisions.SameAt(_current, index, left, _incoming, index, right);
            bool preferIncoming = !changedLeft && changedRight || same && leftMark is null && rightMark is not null;
            plans[index] = new(before, left, right, leftMark, rightMark, changedLeft, changedRight, preferIncoming,
                changedLeft && changedRight && !same, null);
        }

        // A new inherited layout can affect other sections. Layouts that cannot coexist require a document layout decision.
        try
        {
            var defaults = new Resolution(ImmutableDictionary<Guid, WordReviewDecision>.Empty, _token);
            ValidateSectionCombination(ApplySectionPlans(_current with { StructureRevisions = [] }, plans, defaults));
            ValidateSectionCombination(ApplySectionPlans(_incoming with { StructureRevisions = [] }, plans, defaults));
        }
        catch (InvalidDataException)
        {
            return null;
        }

        var originalLayouts = _baseline.GetSectionLayouts();
        var currentLayouts = _current.GetSectionLayouts();
        var incomingLayouts = _incoming.GetSectionLayouts();
        for (int index = 0; index < plans.Length; index++)
        {
            _token.ThrowIfCancellationRequested();
            if (!plans[index].Conflicts) continue;
            var baseline = WordReviewSections.Fragment(_baseContent, index, originalLayouts[index]);
            plans[index] = plans[index] with
            {
                Decision = Conflict(WordReviewPart.SectionFormat, baseline.Location, baseline,
                    WordReviewSections.Fragment(_currentContent, index, currentLayouts[index]),
                    WordReviewSections.Fragment(_incomingContent, index, incomingLayouts[index]))
            };
        }
        return plans;

        static void ValidateSectionCombination(TextDocument document)
        {
            DocumentValidation.HeaderFooter(document.HeaderFooter);
            TextSections.Validate(document);
            TextSectionFormatRevisions.Validate(document);
        }
    }

    private TextDocument ApplySectionPlans(TextDocument document, SectionFormatPlan[] plans, Resolution resolution)
    {
        var changes = new Dictionary<Guid, TextSectionFormat>();
        var revisions = document.StructureRevisions.ToBuilder();
        for (int index = 0; index < plans.Length; index++)
        {
            resolution.Token.ThrowIfCancellationRequested();
            var plan = plans[index];
            bool incoming = plan.Decision is { } id ? resolution.Incoming(id) : plan.PreferIncoming;
            var value = incoming ? plan.Incoming : plan.Current;
            Guid? anchor = WordReviewSections.Anchor(document, index);
            if (!TextSectionFormatRevisions.Same(TextSectionFormatRevisions.Capture(document, index), value))
                changes.Add(anchor ?? Guid.Empty, value);
            var mark = incoming ? plan.IncomingRevision : plan.CurrentRevision;
            if (mark is not null)
                revisions.Add(mark with { AfterParagraphId = anchor });
            else if (incoming ? plan.IncomingChanged : plan.CurrentChanged)
                revisions.Add(new TextSectionFormatRevision(Guid.NewGuid(),
                    incoming ? _options.IncomingAuthor : _options.CurrentAuthor, _at, anchor, plan.Baseline));
        }
        document = TextSectionFormatRevisions.Apply(document, changes);
        return document with { StructureRevisions = revisions.ToImmutable() };
    }

    private sealed record SectionFormatPlan(TextSectionFormat Baseline, TextSectionFormat Current, TextSectionFormat Incoming,
        TextSectionFormatRevision? CurrentRevision, TextSectionFormatRevision? IncomingRevision, bool CurrentChanged, bool IncomingChanged,
        bool PreferIncoming, bool Conflicts, Guid? Decision);
}
