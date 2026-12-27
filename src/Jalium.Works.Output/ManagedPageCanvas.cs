using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed class RasterPageCanvas(ManagedPageRaster raster, PresentationPrintColorConversion? printColors = null) : FixedPageCanvas
        {
            internal override void Save() => raster.Save();
            internal override void Restore() => raster.Restore();
            internal override void Transform(Matrix3x2 value) => raster.Transform(value);
            internal override void ClipRect(FixedPageRect bounds) => raster.Clip(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            internal override void ClipEllipse(FixedPageRect bounds) => raster.ClipEllipse(bounds);
            internal override void ClipOutline(FixedPathSegment[] outline) => raster.ClipOutline(outline);

            internal override void DrawPath(FixedPathSegment[] path, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false)
            {
                fill = printColors?.Ink(fill) ?? fill;
                stroke = printColors?.Stroke(stroke) ?? stroke;
                if (stroke is { Width: 0 } hairline)
                    stroke = hairline with { Width = 1 / Math.Max(raster.DeviceScale, 0.0001f) };
                raster.Path(path, Matrix3x2.Identity, fill, stroke, evenOdd);
            }

            internal override void DrawImage(DecodedRaster image, FixedPageRect bounds, byte opacity)
            {
                opacity = printColors?.Opacity(opacity) ?? opacity;
                if (opacity != 0)
                    raster.Image(printColors?.Image(image) ?? image, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), opacity);
            }

            internal override void DrawPicturePaths(GraphicsSlidePath[] paths, FixedPageRect bounds, byte opacity)
            {
                opacity = printColors?.Opacity(opacity) ?? opacity;
                if (opacity != 0) raster.PicturePaths(printColors?.Paths(paths) ?? paths, opacity);
            }

            internal override void DrawGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, string? actualText, float baseline) =>
                raster.DrawPositionedGlyphs(font, glyphs, color, nominal: actualText is null, printColors: printColors);
        }

        private sealed class PdfPageCanvas(NativePdfWriter writer, NativePdfPage page, int number,
            Dictionary<ManagedOpenTypeFace, NativePdfFont> fonts, Dictionary<DecodedRaster, NativePdfImage> images,
            bool requireSubsets, PresentationPrintColorConversion? printColors = null) : FixedPageCanvas
        {
            private readonly Stack<(Matrix3x2 Transform, RasterClip Clip)> _states = [];
            private Matrix3x2 _transform = Matrix3x2.Identity;
            private RasterClip _clip = RasterClip.Rectangle(0, 0, page.Width, page.Height, Matrix3x2.Identity);
            private int? _tagStart;
            private int _artifactDepth;
            private PdfArtifactGlyphs? _artifactGlyphs;

            internal override void Save()
            {
                page.Save();
                _states.Push((_transform, _clip));
            }

            internal override void Restore()
            {
                page.Restore();
                (_transform, _clip) = _states.Pop();
            }

            internal override void Transform(Matrix3x2 value)
            {
                _transform = value * _transform;
                page.Transform(value);
            }

            internal override void ClipRect(FixedPageRect bounds)
            {
                if (!_clip.IsEmpty)
                    _clip = _clip.Intersect(RasterClip.Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height, _transform));
                // An empty clip suppresses drawing until the current state is restored.
                if (!_clip.IsEmpty) page.Clip(NativePdfPath.FromSegments(FixedPageShapes.Rectangle(bounds)));
            }

            internal override void ClipEllipse(FixedPageRect bounds)
            {
                _clip = _clip.Intersect(RasterClip.Ellipse(bounds.Left, bounds.Top, bounds.Width, bounds.Height, _transform));
                if (!_clip.IsEmpty)
                    page.Clip(NativePdfPath.FromSegments(GraphicsSlideReader.Ellipse(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)));
            }

            internal override void ClipOutline(FixedPathSegment[] outline)
            {
                _clip = _clip.Intersect(RasterClip.Outline(outline, _transform));
                if (!_clip.IsEmpty) page.Clip(NativePdfPath.FromSegments(outline));
            }

            internal override void DrawPath(FixedPathSegment[] path, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false)
            {
                if (_clip.IsEmpty || path.Length == 0) return;
                fill = printColors?.Ink(fill) ?? fill;
                stroke = printColors?.Stroke(stroke) ?? stroke;
                var outline = NativePdfPath.FromSegments(path);
                if (fill is { } color && color >> 24 != 0)
                    page.Fill(outline, FixedPageColor.Pdf(color), evenOdd);
                if (stroke is { } line && line.Argb >> 24 != 0)
                    page.Stroke(outline, FixedPageColor.Pdf(line.Argb), line.Width, (int)line.Cap, (int)line.Join, line.Miter);
            }

            internal override void DrawImage(DecodedRaster image, FixedPageRect bounds, byte opacity)
            {
                opacity = printColors?.Opacity(opacity) ?? opacity;
                if (_clip.IsEmpty || opacity == 0) return;
                if (!images.TryGetValue(image, out var encoded))
                {
                    var printable = printColors?.Image(image) ?? image;
                    images.Add(image, encoded = new(printable.Width, printable.Height, printable.Pixels));
                }
                writer.Press?.ObserveImage(number, encoded, bounds, _transform);
                page.DrawImage(encoded, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), opacity);
            }

            internal override void DrawPicturePaths(GraphicsSlidePath[] paths, FixedPageRect bounds, byte opacity)
            {
                opacity = printColors?.Opacity(opacity) ?? opacity;
                if (!_clip.IsEmpty && opacity != 0)
                    GraphicsSlidePdf.DrawPaths(page, printColors?.Paths(paths) ?? paths,
                        new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), opacity);
            }

            internal override void DrawGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, string? actualText, float baseline)
            {
                color = printColors?.Ink(color) ?? color;
                if (_clip.IsEmpty || color >> 24 == 0 || glyphs.Length == 0) return;
                var visible = glyphs;
                if (!glyphs.All(IsVisible))
                {
                    if (actualText is null) visible = Array.FindAll(glyphs, IsVisible);
                    else if (!glyphs.Any(IsVisible)) return;
                }
                if (visible.Length == 0) return;
                if (_artifactDepth != 0)
                {
                    (_artifactGlyphs ??= new()).Draw(page, font, visible, color);
                    return;
                }
                if (!fonts.TryGetValue(font.Face, out var embedded))
                {
                    embedded = new(font.Face, requireSubsets && (font.Face.EmbeddingFlags & 0x100) == 0);
                    fonts.Add(font.Face, embedded);
                }
                if (!DrawColorGlyphs(font, embedded, visible, color, actualText, baseline))
                    page.DrawGlyphRun(embedded, font.Points, visible, FixedPageColor.Pdf(color), actualText, baseline);

                bool IsVisible(NativePdfGlyph glyph)
                {
                    double scale = (double)font.Points / font.Face.UnitsPerEm;
                    if (font.Face.GetGlyphBounds(glyph.Id) is { } ink && ink.XMin < ink.XMax && ink.YMin < ink.YMax)
                        return !_clip.Intersect(RasterClip.Rectangle(glyph.X + ink.XMin * scale, glyph.Y - ink.YMax * scale,
                            (ink.XMax - ink.XMin) * scale, (ink.YMax - ink.YMin) * scale, _transform)).IsEmpty;
                    return !_clip.Intersect(RasterClip.Rectangle(glyph.X, glyph.Y - font.Points / 2,
                        Math.Max(.01, font.Face.GetAdvance(glyph.Id) * scale), font.Points / 2, _transform)).IsEmpty;
                }
            }

            private bool DrawColorGlyphs(ManagedOpenTypeFont font, NativePdfFont embedded, NativePdfGlyph[] glyphs,
                uint foreground, string? actualText, float baseline)
            {
                if (font.Face.GetTable(0x434F4C52).IsEmpty) return false;
                var layers = glyphs.Select(glyph => font.Face.ReadColorLayers(glyph.Id, foreground)).ToArray();
                if (layers.All(layer => layer is null)) return false;
                var ink = FixedPageColor.Pdf(foreground);
                int firstPlain = 0;
                for (int index = 0; index < glyphs.Length; index++)
                {
                    var colorLayers = layers[index];
                    if (colorLayers is null && actualText is null) continue;
                    if (actualText is null)
                        page.DrawGlyphRun(embedded, font.Points, glyphs.AsSpan(firstPlain, index - firstPlain), ink, baseline: baseline);
                    var glyph = glyphs[index];
                    page.Save();
                    page.Transform(font.PlaceOutline(glyph.Id, (float)glyph.X, (float)glyph.Y));
                    if (colorLayers is not null)
                        foreach (var layer in colorLayers) DrawOutline(layer.Id, layer.Color);
                    else DrawOutline(glyph.Id, foreground);
                    page.Restore();
                    if (actualText is null)
                    {
                        page.DrawGlyphRun(embedded, font.Points, glyphs.AsSpan(index, 1), ink, glyph.LogicalText, baseline, invisible: true);
                        firstPlain = index + 1;
                    }
                }
                if (actualText is null)
                    page.DrawGlyphRun(embedded, font.Points, glyphs.AsSpan(firstPlain), ink, baseline: baseline);
                else
                    page.DrawGlyphRun(embedded, font.Points, glyphs, ink, actualText, baseline, invisible: true);
                return true;

                void DrawOutline(ushort id, uint color)
                {
                    color = printColors?.Ink(color) ?? color;
                    if (!WordGlyphPath.TryCreate(font.Face, id, 16_384, out var path))
                        throw new InvalidDataException("无法读取固定版式字体的彩色字形轮廓。");
                    if (path.Length > 0 && color >> 24 != 0)
                        page.Fill(NativePdfPath.FromSegments(path), FixedPageColor.Pdf(color));
                }
            }

            internal override void NamedDestination(Vector2 point, string name)
            {
                if (_artifactDepth != 0) return;
                var at = Vector2.Transform(point, _transform);
                writer.AddFirstDestination(name, number, Math.Clamp(at.X, 0, page.Width), Math.Clamp(at.Y, 0, page.Height));
            }

            internal override void LinkToDestination(FixedPageRect bounds, string name)
            {
                if (_artifactDepth != 0) return;
                var area = RasterClip.Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height, _transform).Intersect(_clip);
                if (area.IsEmpty) return;
                var visible = area.Bounds;
                page.AddNamedLink(new(visible.Left, visible.Top, visible.Right - visible.Left, visible.Bottom - visible.Top), name);
            }

            internal override void BeginTag()
            {
                if (_tagStart is not null) throw new InvalidOperationException("固定版式结构标签不能嵌套。");
                _tagStart = page.CommandOffset;
            }

            internal override void EndTag()
            {
                page.FinishTaggedContent(_tagStart ?? throw new InvalidOperationException("固定版式结构标签尚未开始。"));
                _tagStart = null;
            }

            internal override void BeginArtifact() => _artifactDepth++;
            internal override void EndArtifact() => _artifactDepth--;
        }
    }
}
