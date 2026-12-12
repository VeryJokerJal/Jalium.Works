using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct FixedPagePaint(uint Color, float? StrokeWidth = null,
    SlideSvgLineCap Cap = SlideSvgLineCap.Butt, SlideSvgLineJoin Join = SlideSvgLineJoin.Miter, float Miter = 4)
{
    internal SlideSvgStroke Stroke(float width) => new(Color, width, Cap, Join, Miter);
}

/// <summary>Page drawing in points, with the origin at the top left and positive Y going down.</summary>
internal abstract class FixedPageCanvas
{
    internal abstract void Save();
    internal abstract void Restore();
    internal abstract void Transform(Matrix3x2 value);
    internal abstract void ClipRect(FixedPageRect bounds);
    internal abstract void ClipEllipse(FixedPageRect bounds);
    internal abstract void ClipOutline(FixedPathSegment[] outline);
    internal abstract void DrawPath(FixedPathSegment[] path, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false);
    internal abstract void DrawImage(DecodedRaster image, FixedPageRect bounds, byte opacity);
    internal abstract void DrawGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, string? actualText, float baseline);
    internal virtual void DrawPicturePaths(GraphicsSlidePath[] paths, FixedPageRect bounds, byte opacity) => throw new NotSupportedException();
    internal virtual void NamedDestination(Vector2 point, string name) { }
    internal virtual void LinkToDestination(FixedPageRect bounds, string name) { }
    internal virtual void BeginTag() { }
    internal virtual void EndTag() { }
    internal virtual void BeginArtifact() { }
    internal virtual void EndArtifact() { }

    internal void Translate(float x, float y) => Transform(Matrix3x2.CreateTranslation(x, y));
    internal void Scale(float x, float y) => Transform(Matrix3x2.CreateScale(x, y));
    internal void Scale(float x, float y, float centerX, float centerY) => Transform(Matrix3x2.CreateScale(x, y, new(centerX, centerY)));
    internal void Scale(float factor) => Scale(factor, factor);
    internal void Rotate(float degrees, float x, float y) =>
        Transform(Matrix3x2.CreateRotation(degrees * (MathF.PI / 180), new(x, y)));

    internal void DrawRect(FixedPageRect bounds, FixedPagePaint paint)
    {
        if (bounds.Width > 0 && bounds.Height > 0) DrawPath(FixedPageShapes.Rectangle(bounds), paint);
    }

    internal void DrawRoundRect(FixedPageRect bounds, float rx, float ry, FixedPagePaint paint)
    {
        if (bounds.Width > 0 && bounds.Height > 0) DrawPath(FixedPageShapes.RoundedRectangle(bounds, rx, ry), paint);
    }

    internal void DrawOval(FixedPageRect bounds, FixedPagePaint paint)
    {
        if (bounds.Width > 0 && bounds.Height > 0)
            DrawPath(GraphicsSlideReader.Ellipse(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom), paint);
    }

    internal void DrawOval(float x, float y, float rx, float ry, FixedPagePaint paint) =>
        DrawOval(new(x - rx, y - ry, x + rx, y + ry), paint);

    internal void DrawLine(Vector2 first, Vector2 last, FixedPagePaint paint) =>
        DrawPath([new(FixedPathVerb.Move, first), new(FixedPathVerb.Line, last)], null, paint.Stroke(paint.StrokeWidth ?? 0));

    internal void DrawLine(float x1, float y1, float x2, float y2, FixedPagePaint paint) =>
        DrawLine(new(x1, y1), new(x2, y2), paint);

    internal void DrawPath(FixedPathSegment[] path, FixedPagePaint paint) =>
        DrawPath(path, paint.StrokeWidth is null ? paint.Color : null,
            paint.StrokeWidth is { } width ? paint.Stroke(width) : null);

    internal void DrawText(string text, PageTextFont font, float x, float baseline, uint color)
    {
        if (text.Length == 0 || color >> 24 == 0) return;
        if (font.Managed is not { } managed || !managed.TryPlace(text, out var run))
            throw new ManagedWordFontUnavailableException();
        var glyphs = new NativePdfGlyph[run.Glyphs.Length];
        for (int index = 0; index < glyphs.Length; index++)
        {
            var glyph = run.Glyphs[index];
            glyphs[index] = new(glyph.Id, x + glyph.X, baseline, text.Substring(glyph.OffsetUtf16, glyph.LengthUtf16));
        }
        DrawGlyphs(managed, glyphs, color, null, baseline);
    }

    internal void DrawCroppedImage(DecodedRaster image, FixedPageRect bounds, ImageCrop? crop, byte opacity)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || opacity == 0) return;
        if (crop is null)
        {
            DrawImage(image, bounds, opacity);
            return;
        }
        double horizontal = 1 - crop.Left - crop.Right, vertical = 1 - crop.Top - crop.Bottom;
        if (horizontal <= 0 || vertical <= 0) throw new InvalidDataException("固定页面的图片裁剪范围无效。");
        float width = (float)(bounds.Width / horizontal), height = (float)(bounds.Height / vertical);
        Save();
        ClipRect(bounds);
        DrawImage(image, FixedPageRect.Create(bounds.Left - (float)(crop.Left * width),
            bounds.Top - (float)(crop.Top * height), width, height), opacity);
        Restore();
    }
}

/// <summary>A reusable record of a page's drawing, including graphics state and destinations.</summary>
internal sealed class FixedPageRecording(CancellationToken token) : FixedPageCanvas
{
    private const int MaximumBytes = 48 * 1024 * 1024;
    private readonly List<Action<FixedPageCanvas>> _commands = [];
    private readonly HashSet<ReadOnlyMemory<byte>> _fontSources = [];
    private HashSet<DecodedRaster>? _imageSources;
    private int _depth;

    private int _drawingBytes;
    internal long EstimatedCommandBytes => _drawingBytes;
    internal long EstimatedBytes => _drawingBytes + _fontSources.Sum(source => (long)source.Length);
    internal long ImageBytes => _imageSources?.Sum(image => (long)image.Pixels.Length) ?? 0;

    internal void Replay(FixedPageCanvas target, CancellationToken cancellation)
    {
        VerifyState();
        foreach (var command in _commands)
        {
            cancellation.ThrowIfCancellationRequested();
            command(target);
        }
    }

    internal void VerifyState()
    {
        if (_depth != 0) throw new InvalidOperationException("固定页面的绘图状态未恢复。");
    }

    internal override void Save()
    {
        _depth++;
        Add(static target => target.Save());
    }

    internal override void Restore()
    {
        if (_depth <= 0) throw new InvalidOperationException("固定页面没有可恢复的绘图状态。");
        _depth--;
        Add(static target => target.Restore());
    }

    internal override void Transform(Matrix3x2 value) => Add(target => target.Transform(value));
    internal override void ClipRect(FixedPageRect bounds) => Add(target => target.ClipRect(bounds));
    internal override void ClipEllipse(FixedPageRect bounds) => Add(target => target.ClipEllipse(bounds));
    internal override void ClipOutline(FixedPathSegment[] outline) =>
        Add(target => target.ClipOutline(outline), outline.Length * 32L);
    internal override void DrawPath(FixedPathSegment[] path, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false) =>
        Add(target => target.DrawPath(path, fill, stroke, evenOdd), path.Length * 32L);

    internal override void DrawImage(DecodedRaster image, FixedPageRect bounds, byte opacity)
    {
        (_imageSources ??= new(ReferenceEqualityComparer.Instance)).Add(image);
        Add(target => target.DrawImage(image, bounds, opacity));
    }
    internal override void DrawPicturePaths(GraphicsSlidePath[] paths, FixedPageRect bounds, byte opacity) =>
        Add(target => target.DrawPicturePaths(paths, bounds, opacity), paths.Sum(path => 96L + path.Segments.Length * 32L));

    internal override void DrawGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, string? actualText, float baseline)
    {
        _fontSources.Add(font.Face.SourceData);
        Add(target => target.DrawGlyphs(font, glyphs, color, actualText, baseline),
            glyphs.Length * 64L + 2L * (actualText?.Length ?? 0));
    }

    internal override void NamedDestination(Vector2 point, string name) => Add(target => target.NamedDestination(point, name));
    internal override void LinkToDestination(FixedPageRect bounds, string name) => Add(target => target.LinkToDestination(bounds, name));
    internal override void BeginTag() => Add(static target => target.BeginTag());
    internal override void EndTag() => Add(static target => target.EndTag());
    internal override void BeginArtifact() => Add(static target => target.BeginArtifact());
    internal override void EndArtifact() => Add(static target => target.EndArtifact());

    private void Add(Action<FixedPageCanvas> command, long bytes = 0)
    {
        token.ThrowIfCancellationRequested();
        long size = _drawingBytes + bytes + 96;
        if (size > MaximumBytes) throw new InvalidDataException("单个页面超出固定版式绘图预算。");
        _drawingBytes = (int)size;
        _commands.Add(command);
    }
}
