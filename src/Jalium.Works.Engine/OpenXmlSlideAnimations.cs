using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<SlideAnimation> ReadSlideAnimations(XElement slide, string part, int slideIndex, Guid slideId,
        IReadOnlyDictionary<uint, Guid> shapes, ImmutableArray<SlideObject> objects, IReadOnlySet<uint> mediaIds, PackageReader package,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var ns = slide.Name.Namespace;
        var timing = slide.Element(ns + "timing");
        bool limited = slide.Elements().Where(item => item.Name.LocalName == "AlternateContent")
            .Any(item => item.Descendants(ns + "timing").Any());
        var supported = ImmutableArray.CreateBuilder<SlideAnimation>();
        var unsupportedGroups = new List<string>();
        var unsupportedTargets = ImmutableArray.CreateBuilder<CompatibilityTarget>();
        int pathSegments = 0;
        var targets = timing is null ? null : SlideObjectTree.All(objects).ToDictionary(shape => shape.Id);
        if (timing is not null)
        {
            limited |= timing.Elements().Any(item => item.Name.LocalName is not ("tnLst" or "bldLst")) ||
                Child(timing, "bldLst")?.Elements().Any(item => !SupportedBuild(item)) == true ||
                Child(timing, "extLst") is not null;
            var roots = Child(timing, "tnLst")?.Elements().ToArray() ?? [];
            var root = roots.Length == 1 && roots[0].Name.LocalName == "par" ? Child(roots[0], "cTn") : null;
            var rootChildren = Child(root, "childTnLst")?.Elements().Where(item => !IsMediaNode(item)).ToArray();
            limited |= Attr(root, "nodeType") != "tmRoot" || rootChildren is null;
            int ordinal = 0;
            bool sawMain = false;
            var triggers = new HashSet<Guid>();
            foreach (var sequence in rootChildren ?? [])
            {
                var sequenceTime = sequence.Name == ns + "seq" ? Child(sequence, "cTn") : null;
                Guid? triggerObject = null;
                string sequenceName = "主序列";
                if (sequenceTime is not null && Attr(sequenceTime, "nodeType") == "mainSeq" && !sawMain)
                    sawMain = true;
                else if (sequenceTime is not null && TryObjectAnimationTrigger(sequence, sequenceTime, out uint number) &&
                    shapes.TryGetValue(number, out Guid id) && targets!.ContainsKey(id) && triggers.Add(id))
                {
                    triggerObject = id;
                    sequenceName = $"触发对象 {number}";
                }
                else
                {
                    Unsupported(sequence, $"时间线 {Attr(sequenceTime, "id") ?? "?"}");
                    continue;
                }

                int groupIndex = 0;
                foreach (var group in Child(sequenceTime, "childTnLst")?.Elements() ?? [])
                {
                    package.CheckCancellation();
                    var batch = Group(group, groupIndex++ == 0, Attr(sequenceTime, "id"), triggerObject, ref ordinal);
                    int segments = batch.IsDefaultOrEmpty ? 0 : batch.Sum(item => item.Path?.Segments.Length ?? 0);
                    if (batch.IsDefaultOrEmpty || supported.Count + batch.Length > SlideAnimations.MaximumEffects ||
                        pathSegments + segments > SlideAnimations.MaximumPathSegmentsPerSlide)
                    {
                        Unsupported(group, $"{sequenceName}第 {groupIndex} 组");
                        continue;
                    }
                    pathSegments += segments;
                    supported.AddRange(batch);
                }
            }
        }
        if (limited)
        {
            string groups = unsupportedGroups.Count == 0 ? "" : $"涉及{string.Join("、", unsupportedGroups)}。";
            notices.Add(Loss("PPT-ANIMATION", part,
                "部分动画组、触发条件或分段效果只随未改动的原 PPTX 保留。受支持的独立动画组可放映和编辑。" + groups) with
                { Targets = unsupportedTargets.Count == 0 ? [new(slideId)] : unsupportedTargets.ToImmutable() });
        }
        return supported.ToImmutable();

        void Unsupported(XElement element, string label)
        {
            limited = true;
            if (unsupportedGroups.Count >= 12) return;
            var ids = element.Descendants(ns + "spTgt").Select(target => Attr(target, "spid"))
                .Where(value => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)).Distinct().Take(6).ToArray();
            string list = string.Join("、", ids);
            unsupportedGroups.Add(list.Length == 0 ? label : $"{label}（对象 {list}）");
            int before = unsupportedTargets.Count;
            foreach (var number in ids)
                if (shapes.TryGetValue(uint.Parse(number!, CultureInfo.InvariantCulture), out Guid objectId))
                    unsupportedTargets.Add(new(slideId, objectId, label));
            if (unsupportedTargets.Count == before) unsupportedTargets.Add(new(slideId, Segment: label));
        }

        bool IsMediaNode(XElement element) => element.Name.LocalName is "audio" or "video" &&
            uint.TryParse(Attr(Child(Child(Child(element, "cMediaNode"), "tgtEl"), "spTgt"), "spid"),
                NumberStyles.None, CultureInfo.InvariantCulture, out uint shape) && mediaIds.Contains(shape);

        ImmutableArray<SlideAnimation> Group(XElement group, bool firstGroup, string? sequenceId, Guid? triggerObject, ref int ordinal)
        {
            var node = group.Name == ns + "par" ? Child(group, "cTn") : null;
            if (node is null || !PlainContainer(node) || !TryAnimationGroupDelay(node, sequenceId, firstGroup, out long groupDelay) ||
                (groupDelay >= 0 && !firstGroup) || (triggerObject.HasValue && firstGroup && groupDelay != 0))
                return default;
            var result = ImmutableArray.CreateBuilder<SlideAnimation>();
            long previousStart = 0, previousEnd = 0;
            foreach (var layer in Child(node, "childTnLst")?.Elements() ?? [])
            {
                var layerNode = layer.Name == ns + "par" ? Child(layer, "cTn") : null;
                if (layerNode is null || !PlainContainer(layerNode) || !TryDelay(layerNode, out long layerDelay)) return default;
                foreach (var row in Child(layerNode, "childTnLst")?.Elements() ?? [])
                {
                    if (result.Count == SlideAnimations.MaximumEffects || row.Name != ns + "par" ||
                        Child(row, "cTn") is not { } effectNode || !TryDelay(effectNode, out long rowDelay))
                        return default;
                    var trigger = Attr(effectNode, "nodeType") switch
                    {
                        "clickEffect" => SlideAnimationTrigger.OnClick,
                        "withEffect" => SlideAnimationTrigger.WithPrevious,
                        "afterEffect" => SlideAnimationTrigger.AfterPrevious,
                        _ => (SlideAnimationTrigger?)null
                    };
                    bool requiredClick = groupDelay < 0 && result.Count == 0;
                    bool acceptsClick = requiredClick || triggerObject.HasValue && firstGroup && result.Count == 0;
                    if (trigger is null || trigger == SlideAnimationTrigger.OnClick && !acceptsClick ||
                        trigger != SlideAnimationTrigger.OnClick && requiredClick)
                        return default;
                    long start = Math.Max(groupDelay, 0) + layerDelay + rowDelay;
                    long delay = start - (trigger == SlideAnimationTrigger.AfterPrevious ? previousEnd : previousStart);
                    if (start > int.MaxValue || delay < 0 || delay > SlideAnimations.MaximumDelay || !ReadEffect(effectNode, trigger.Value, (uint)delay,
                            package.Identity($"slide:{slideIndex}:animation:{ordinal++}"), out var effect))
                        return default;
                    result.Add(triggerObject is null ? effect : effect with { TriggerObjectId = triggerObject });
                    previousStart = start;
                    previousEnd = start + SlideAnimations.TotalDuration(effect);
                }
            }
            return result.ToImmutable();
        }

        bool ReadEffect(XElement node, SlideAnimationTrigger trigger, uint delay, Guid id, out SlideAnimation effect)
        {
            effect = null!;
            if (!TryAnimationPreset(node, out var kind, out var direction) || !KnownTiming(node, effectRoot: true))
                return false;
            var children = Child(node, "childTnLst")?.Elements().Take(5).ToArray() ?? [];
            if (children.Length is < 1 or > 4) return false;

            AnimationTarget target = default;
            var timing = new AnimationTiming(1, 1, false, null);
            var motion = children.Where(item => item.Name != ns + "set").ToArray();
            bool enters = SlideAnimations.IsEntrance(kind), exits = SlideAnimations.IsExit(kind);
            bool timed = SlideAnimations.IsTimed(kind);
            if (timed)
            {
                if (motion.Length != (SlideAnimations.IsFly(kind) ? 2 : 1)) return false;
                for (int index = 0; index < motion.Length; index++)
                {
                    if (!Behavior(motion[index], out var shape, out var time) ||
                        !ReadEffectTiming(node, time, out var properties) ||
                        (index != 0 && (shape != target || properties != timing))) return false;
                    target = shape;
                    timing = properties;
                }
            }
            else if (motion.Length != 0 || children.Length != 1 || Attr(node, "repeatCount") is not null ||
                Attr(node, "autoRev") is not (null or "0" or "false") ||
                Attr(node, "accel") is not null || Attr(node, "decel") is not null) return false;

            var sets = new HashSet<string>();
            foreach (var set in children.Where(item => item.Name == ns + "set"))
            {
                if (!enters && !exits || !Behavior(set, out var setTarget, out var time) ||
                    target.ObjectId != Guid.Empty && target != setTarget || Attr(time, "dur") != "1" ||
                    !TryDelay(time, out long offset) || Attr(time, "repeatCount") is not null ||
                    Attr(time, "autoRev") is not (null or "0" or "false") ||
                    !BehaviorAttributes(set).SequenceEqual(["style.visibility"]))
                    return false;
                string? value = Attr(Child(Child(set, "to"), "strVal"), "val");
                long finish = (long)timing.Duration * timing.Repeats * (timing.Reverse ? 2 : 1);
                if (value is not ("visible" or "hidden") || !sets.Add(value) ||
                    (value == "visible" ? !enters || offset != 0 : !timed ? enters || offset != 0 :
                        enters != timing.Reverse || offset < finish - 1 || offset > finish))
                    return false;
                target = setTarget;
            }

            effect = new(id, target.ObjectId, kind, trigger, timing.Duration, delay, timing.Repeats, timing.Reverse)
                { Direction = direction, Easing = timing.Easing, Part = target.Part };
            return (!timed || TryReadAnimationBehavior(motion, ref effect)) && SlideAnimations.IsValid(effect);
        }

        bool Behavior(XElement leaf, out AnimationTarget target, out XElement time)
        {
            var common = Child(leaf, "cBhvr");
            var source = Child(Child(common, "tgtEl"), "spTgt");
            target = default;
            time = Child(common, "cTn")!;
            if (time is null || !KnownTiming(time, effectRoot: false) || source is null ||
                !uint.TryParse(Attr(source, "spid"), NumberStyles.None, CultureInfo.InvariantCulture, out uint shape) ||
                !shapes.TryGetValue(shape, out Guid objectId) || !targets!.TryGetValue(objectId, out var model) ||
                !ReadAnimationPart(source, out var animationPart) || !SlideAnimations.SupportsPart(model, animationPart))
                return false;
            target = new(objectId, animationPart);
            return true;
        }
    }

    private static bool PlainContainer(XElement node) =>
        node.Attributes().Where(item => !item.IsNamespaceDeclaration).All(item => item.Name.LocalName is "id" or "fill") &&
        node.Elements().All(item => item.Name.LocalName is "stCondLst" or "childTnLst");

    private static bool KnownTiming(XElement node, bool effectRoot) =>
        node.Attributes().Where(item => !item.IsNamespaceDeclaration).All(item => item.Name.LocalName is "id" or "dur" or "fill" or "repeatCount" or "autoRev" or "accel" or "decel" ||
            effectRoot && item.Name.LocalName is "presetClass" or "presetID" or "presetSubtype" or "grpId" or "nodeType") &&
        node.Elements().All(item => item.Name.LocalName == "stCondLst" || effectRoot && item.Name.LocalName == "childTnLst");

    private static bool TryDelay(XElement node, out long delay, bool allowIndefinite = false)
    {
        delay = 0;
        var conditions = Child(node, "stCondLst");
        if (conditions is null) return true;
        var items = conditions.Elements().ToArray();
        if (items.Length != 1 || items[0].Name.LocalName != "cond" || items[0].HasElements ||
            items[0].Attributes().Any(item => !item.IsNamespaceDeclaration && item.Name.LocalName != "delay")) return false;
        string? text = Attr(items[0], "delay");
        if (text == "indefinite" && allowIndefinite) { delay = -1; return true; }
        return text is null || long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out delay) && delay <= 64_000_000_000;
    }

    private static bool Repeat(XElement effect, XElement behavior, out uint count, out bool reverse)
    {
        count = 1;
        reverse = false;
        string? effectRepeat = Attr(effect, "repeatCount"), behaviorRepeat = Attr(behavior, "repeatCount");
        string? first = Attr(effect, "autoRev"), second = Attr(behavior, "autoRev");
        if (effectRepeat is not null && behaviorRepeat is not null || first is not null && second is not null) return false;
        if ((effectRepeat ?? behaviorRepeat) is { } text)
        {
            if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint units) || units % 1000 != 0) return false;
            count = units / 1000;
        }
        reverse = (first ?? second) is "1" or "true";
        return (first ?? second) is null or "0" or "false" or "1" or "true";
    }

    private static XElement? WriteSlideAnimations(Slide slide, int slideIndex, PackageWriter package)
    {
        var objects = SlideObjectTree.All(slide.Objects).Select((item, index) => (item, Number: index + 2)).ToArray();
        var media = objects.Select(entry => (entry.item.Media, Shape: entry.Number))
            .Where(item => item.Media is { } medium && (medium.EmbeddedAssetId is not null || medium.LinkedSource is not null)).ToArray();
        if (slide.Animations.IsEmpty && media.Length == 0) return null;
        var shapes = objects.ToDictionary(entry => entry.item.Id);
        int id = 2, ordinal = 0;
        var builds = AnimationBuilds(slide.Animations).ToArray();
        var buildIds = builds.SelectMany(build => build.Effects.Select(effect => (effect.Id, build.BuildId)))
            .ToDictionary(item => item.Id, item => item.BuildId);
        var sequences = SlideAnimations.Sequences(slide.Animations).Select(Sequence).ToArray();
        var affected = builds.Select(build =>
        {
            var entry = shapes[build.ObjectId];
            return WriteAnimationBuild(entry.item, entry.Number, build.BuildId, build.Effects);
        }).OfType<XElement>().ToArray();
        return new XElement(P + "timing", new XElement(P + "tnLst", Parallel(new XElement(P + "cTn",
            new XAttribute("id", 1), new XAttribute("dur", "indefinite"), new XAttribute("restart", "never"),
            new XAttribute("nodeType", "tmRoot"), new XElement(P + "childTnLst", sequences,
                media.Select(item => WriteSlideMediaTiming(item.Media!, item.Shape, ++id)))))),
            affected.Length == 0 ? null : new XElement(P + "bldLst", affected));

        XElement Sequence(SlideAnimationSequence sequence)
        {
            bool interactive = sequence.TriggerObjectId.HasValue;
            int sequenceId = interactive ? ++id : 2;
            var groups = sequence.Steps.GroupBy(step => step.ClickGroup)
                .Select(group => Group(group, interactive && group.Key == 1)).ToArray();
            if (sequence.TriggerObjectId is { } trigger)
                return WriteObjectAnimationSequence(sequenceId, shapes[trigger].Number, groups);
            return new XElement(P + "seq", new XAttribute("concurrent", 1), new XAttribute("nextAc", "seek"),
                new XElement(P + "cTn", new XAttribute("id", sequenceId), new XAttribute("dur", "indefinite"),
                    new XAttribute("nodeType", "mainSeq"), new XElement(P + "childTnLst", groups)),
                Navigate("prevCondLst", "onPrev"), Navigate("nextCondLst", "onNext"));
        }

        XElement Group(IGrouping<int, SlideAnimationStep> group, bool onTrigger)
        {
            int groupId = ++id;
            var layers = new List<XElement>();
            XElement? layerRows = null;
            long layerStart = 0;
            foreach (var step in group)
            {
                var effect = step.Effect;
                if (layerRows is null || effect.Trigger == SlideAnimationTrigger.AfterPrevious)
                {
                    layerStart = step.Start - effect.DelayMilliseconds;
                    layerRows = new XElement(P + "childTnLst");
                    layers.Add(Parallel(new XElement(P + "cTn", new XAttribute("id", ++id),
                        new XAttribute("fill", "hold"), Condition(layerStart), layerRows)));
                }
                package.Identity($"slide:{slideIndex}:animation:{ordinal++}", effect.Id);
                layerRows.Add(Effect(step, step.Start - layerStart));
            }
            return Parallel(new XElement(P + "cTn", new XAttribute("id", groupId), new XAttribute("fill", "hold"),
                onTrigger ? Condition(0) : WriteAnimationGroupStart(group.Key == 0),
                new XElement(P + "childTnLst", layers)));
        }

        XElement Effect(SlideAnimationStep step, long delay)
        {
            int effectId = ++id;
            var animation = step.Effect;
            int shape = shapes[animation.ObjectId].Number;
            bool fade = SlideAnimations.IsFade(animation.Kind), entrance = SlideAnimations.IsEntrance(animation.Kind);
            bool timed = SlideAnimations.IsTimed(animation.Kind), exit = SlideAnimations.IsExit(animation.Kind);
            var behaviors = new XElement(P + "childTnLst");
            if (entrance || !timed) behaviors.Add(Visibility(shape, animation.Part, entrance, 0));
            if (timed)
            {
                behaviors.Add(WriteAnimationBehavior(animation, shape, ref id));
                if ((entrance || exit) && entrance == animation.AutoReverse)
                    behaviors.Add(Visibility(shape, animation.Part, false, SlideAnimations.TotalDuration(animation) - 1));
            }
            string trigger = animation.Trigger switch
            {
                SlideAnimationTrigger.WithPrevious => "withEffect", SlideAnimationTrigger.AfterPrevious => "afterEffect", _ => "clickEffect"
            };
            var (category, preset, subtype) = AnimationPreset(animation);
            bool repeatOnEffect = timed && !fade && !SlideAnimations.IsFly(animation.Kind);
            return Parallel(new XElement(P + "cTn", new XAttribute("id", effectId), new XAttribute("presetID", preset),
                new XAttribute("presetClass", category), new XAttribute("presetSubtype", subtype),
                animation.Easing is { } ease ? new XAttribute("accel", AnimationPercentage(ease.Accelerate)) : null,
                animation.Easing is { } easeOut ? new XAttribute("decel", AnimationPercentage(easeOut.Decelerate)) : null,
                repeatOnEffect && animation.RepeatCount > 1 ? new XAttribute("repeatCount", animation.RepeatCount * 1000) : null,
                repeatOnEffect && animation.AutoReverse ? new XAttribute("autoRev", 1) : null,
                new XAttribute("fill", "hold"), new XAttribute("grpId", buildIds[animation.Id]),
                new XAttribute("nodeType", trigger), Condition(delay), behaviors));
        }

        XElement Visibility(int shape, SlideAnimationPart? part, bool visible, long delay) =>
            new(P + "set", new XElement(P + "cBhvr", new XElement(P + "cTn", new XAttribute("id", ++id),
                new XAttribute("dur", 1), new XAttribute("fill", "hold"), Condition(delay)), WriteAnimationTarget(shape, part),
                new XElement(P + "attrNameLst", new XElement(P + "attrName", "style.visibility"))),
                new XElement(P + "to", new XElement(P + "strVal", new XAttribute("val", visible ? "visible" : "hidden"))));

        static XElement Parallel(XElement node) => new(P + "par", node);
        static XElement Condition(long delay) => new(P + "stCondLst", new XElement(P + "cond", new XAttribute("delay", delay)));
        static XElement Navigate(string list, string trigger) => new(P + list, new XElement(P + "cond", new XAttribute("evt", trigger),
            new XAttribute("delay", 0), new XElement(P + "tgtEl", new XElement(P + "sldTgt"))));
    }
}
