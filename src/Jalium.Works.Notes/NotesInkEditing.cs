using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Notes;

public enum NotesInkRecognitionKind { Text, Mathematics }

public readonly record struct NotesStrokeReference(Guid ObjectId, Guid StrokeId);

public sealed record NotesInkSample(NotesStrokeReference Reference, NotesStroke Stroke);

/// <summary>Samples use page coordinates. A recognition result belongs to the captured revision.</summary>
public sealed record NotesInkRecognitionRequest(Guid WorkspaceId, Guid PageId, long Revision,
    string Language, NotesInkRecognitionKind Kind, ImmutableArray<NotesInkSample> Samples);

public interface INotesInkRecognizer
{
    ValueTask<string?> RecognizeAsync(NotesInkRecognitionRequest request, CancellationToken cancellationToken);
}

public sealed record NotesInkRecognition(NotesInkRecognitionRequest Request, string? Value);

/// <summary>Creates a spatial ink object from a stroke expressed in page coordinates.</summary>
public sealed record AddNotesInkStroke(Guid ObjectId, Guid PageId, NotesStroke Stroke) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        if (snapshot.Objects.Any(item => item.Id == ObjectId))
            throw new InvalidOperationException("墨迹对象标识已存在。");
        var item = new NotesObject(ObjectId, PageId, default, new NotesInk([]));
        return new SetNotesObject(NotesInkGeometry.Localize(item, [Stroke])).Apply(snapshot);
    }
}

/// <summary>Replaces the geometry of existing strokes. New points are in page coordinates.</summary>
public sealed record TransformNotesStrokes(Guid ObjectId, ImmutableArray<NotesStroke> Geometry) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        if (item.Content is not NotesInk ink || Geometry.IsDefault || Geometry.Length > ink.Strokes.Length)
            throw new InvalidOperationException("目标不是有效墨迹。");
        if (Geometry.IsEmpty) return snapshot;
        var changes = new Dictionary<Guid, NotesStroke>();
        foreach (var geometry in Geometry)
            if (geometry is null || !changes.TryAdd(geometry.Id, geometry))
                throw new ArgumentException("笔画变换包含重复标识。", nameof(Geometry));

        var strokes = ImmutableArray.CreateBuilder<NotesStroke>(ink.Strokes.Length);
        foreach (var stroke in ink.Strokes)
        {
            if (changes.Remove(stroke.Id, out var replacement))
                strokes.Add(stroke with { Width = replacement.Width, Points = replacement.Points });
            else
                strokes.Add(NotesInkGeometry.OnPage(item.Bounds, stroke));
        }
        if (changes.Count != 0) throw new ArgumentException("需要变换的笔画不存在。", nameof(Geometry));

        return new SetNotesObject(NotesInkGeometry.Localize(item, strokes.MoveToImmutable())).Apply(snapshot);
    }
}

public static partial class NotesSdk
{
    /// <summary>Passes only the selected strokes from a fixed revision to the host recognizer.</summary>
    public static async ValueTask<NotesInkRecognition> RecognizeInkAsync(NotesSnapshot snapshot, Guid pageId,
        ImmutableArray<NotesStrokeReference> selection, NotesInkRecognitionKind kind, string language,
        INotesInkRecognizer recognizer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (selection.IsDefaultOrEmpty || selection.Length > 4096 || selection.Distinct().Count() != selection.Length)
            throw new ArgumentException("识别范围需要包含互不重复的笔画。", nameof(selection));
        cancellationToken.ThrowIfCancellationRequested();
        var objects = snapshot.Objects.Where(item => item.PageId == pageId && item.Content is NotesInk)
            .ToDictionary(item => item.Id);
        var samples = ImmutableArray.CreateBuilder<NotesInkSample>(selection.Length);
        foreach (var reference in selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!objects.TryGetValue(reference.ObjectId, out var item) ||
                ((NotesInk)item.Content).Strokes.FirstOrDefault(stroke => stroke.Id == reference.StrokeId) is not { } stroke)
                throw new ArgumentException("识别范围内的笔画不在指定页面或修订中。", nameof(selection));
            samples.Add(new(reference, NotesInkGeometry.OnPage(item.Bounds, stroke)));
        }
        var request = new NotesInkRecognitionRequest(snapshot.Id, pageId, snapshot.Revision,
            CultureInfo.GetCultureInfo(language).Name, kind, samples.MoveToImmutable());
        string? value = await recognizer.RecognizeAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (value?.Length > 60_000) throw new InvalidDataException("识别结果超过文本块容量。");
        return new(request, value);
    }
}

internal static class NotesInkGeometry
{
    internal static NotesStroke OnPage(NotesBounds bounds, NotesStroke stroke) => Offset(stroke, bounds.X, bounds.Y);

    private static NotesStroke Offset(NotesStroke stroke, double x, double y) => stroke with
    {
        Points = [.. stroke.Points.Select(point => point with { X = point.X + x, Y = point.Y + y })]
    };

    internal static NotesObject Localize(NotesObject item, ImmutableArray<NotesStroke> strokes)
    {
        double left = NotesValidation.CoordinateLimit;
        double top = left;
        double right = 0;
        double bottom = 0;
        foreach (var stroke in strokes)
        {
            if (stroke is null || stroke.Points.IsDefaultOrEmpty || stroke.Points.Length > 4096 ||
                !double.IsFinite(stroke.Width) || stroke.Width is < .1 or > 256) NotesValidation.Invalid();
            double padding = Math.Ceiling(stroke.Width / 2) + 1;
            foreach (var point in stroke.Points)
            {
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !float.IsFinite(point.Pressure) ||
                    point.X is < 0 or > NotesValidation.CoordinateLimit || point.Y is < 0 or > NotesValidation.CoordinateLimit ||
                    point.Pressure is < 0 or > 1) NotesValidation.Invalid();
                left = Math.Min(left, Math.Floor(point.X - padding));
                top = Math.Min(top, Math.Floor(point.Y - padding));
                right = Math.Max(right, Math.Ceiling(point.X + padding));
                bottom = Math.Max(bottom, Math.Ceiling(point.Y + padding));
            }
        }
        left = Math.Max(0, left);
        top = Math.Max(0, top);
        right = Math.Min(NotesValidation.CoordinateLimit, right);
        bottom = Math.Min(NotesValidation.CoordinateLimit, bottom);
        var bounds = new NotesBounds(left, top, right - left, bottom - top);
        var local = strokes.Select(stroke => Offset(stroke, -left, -top));
        return item with { Bounds = bounds, Content = new NotesInk([.. local]) };
    }
}
