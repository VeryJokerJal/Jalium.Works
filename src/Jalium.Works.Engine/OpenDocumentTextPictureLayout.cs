using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private static readonly XNamespace Lo = "urn:org:documentfoundation:names:experimental:office:xmlns:loext:1.0";

    private sealed partial class Reader
    {
        private bool ReadPagePicture(XElement frame)
        {
            var graphic = _styles.Get("graphic", Attr(frame, Draw + "style-name"));
            if ((Attr(frame, Text + "anchor-type") ?? graphic[Text + "anchor-type"]) != "page")
                return false;
            if (!int.TryParse(Attr(frame, Text + "anchor-page-number"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int number) || !TextPagePicture.ValidPage(number))
            {
                Loss("ODT-PICTURE-PAGE", "图片", "固定页锚点的页码无效或超出分页预算，可随原件保留。");
                return true;
            }

            if (ReadPicture(frame, allowFloating: true, fixedPage: true) is { Anchor: not null } picture)
                _pagePictures.Add(new(number, picture));
            return true;
        }

        private TextPicture ReadPictureLayout(XElement frame, TextPicture picture, RasterAsset? asset, bool allowFloating, bool fixedPage)
        {
            var graphic = _styles.Get("graphic", Attr(frame, Draw + "style-name"));
            string kind = Attr(frame, Text + "anchor-type") ?? graphic[Text + "anchor-type"] ?? "paragraph";
            double x = Length(Attr(frame, Svg + "x"), 0), y = Length(Attr(frame, Svg + "y"), 0);
            bool approximation = false;
            if (Attr(frame, Draw + "transform") is { } transform)
            {
                if (OpenDocumentTransform.Read(transform, TransformLength) is { } matrix && RigidRotation(matrix))
                {
                    var (cx, cy) = matrix.At(x + picture.Width / 2, y + picture.Height / 2);
                    x = cx - picture.Width / 2;
                    y = cy - picture.Height / 2;
                    picture = picture with { Rotation = Math.Atan2(matrix.B, matrix.A) * 180 / Math.PI };
                }
                else approximation = true;
            }

            if (graphic[Fo + "clip"] is not (null or "auto") and var clip)
            {
                if (!TryReadClip(clip, out var crop))
                    Loss("ODT-PICTURE-CROP", "图片", "无法将部分图片裁剪区域映射到原图边缘。");
                else if (crop is not null)
                {
                    if (asset is null && picture.Svg is null) picture = picture with { SourceCrop = crop };
                    else
                    {
                        try
                        {
                            picture = picture with
                            {
                                Crop = picture.Svg is { } svg ? ResolvePictureCrop(crop, svg) : ResolvePictureCrop(crop, asset!)
                            };
                        }
                        catch (InvalidDataException error) { Loss("ODT-PICTURE-CROP", "图片", error.Message); }
                    }
                }
            }

            if (graphic[Draw + "image-opacity"] is { } alpha)
            {
                if (alpha.EndsWith('%') && double.TryParse(alpha.AsSpan(0, alpha.Length - 1), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double percent) && percent is >= 0 and <= 100)
                    picture = picture with { Opacity = percent < 100 ? percent / 100 : null };
                else Loss("ODT-PICTURE-OPACITY", "图片", "无法识别图片的不透明度。");
            }

            string? colorMode = graphic[Draw + "color-mode"];
            var color = new PictureColorAdjustments(ReadColorPercent(graphic[Draw + "luminance"]),
                ReadColorPercent(graphic[Draw + "contrast"]), colorMode == "greyscale");
            if (color.IsValid && !color.IsIdentity) picture = picture with { ColorAdjustments = color };
            if (!color.IsValid || colorMode is not (null or "standard" or "greyscale") ||
                graphic[Draw + "color-inversion"] is "true" or "1")
                Loss("ODT-PICTURE-COLOR", "图片", "部分图片色彩效果在编辑副本中使用近似呈现。");

            if (kind != "as-char")
            {
                if (!allowFloating || kind is not ("paragraph" or "char" or "page") ||
                    kind == "page" && !fixedPage && Attr(frame, Text + "anchor-page-number") is not null)
                    Loss("ODT-PICTURE-ANCHOR", "图片", "段落内的固定物理页锚点及文本框或表格内的浮动图按行内图片显示。");
                else
                {
                    var anchor = ReadAnchor(frame, graphic, kind, x, y, fixedPage, ref approximation);
                    if (anchor.IsValid) picture = picture with { Anchor = anchor };
                    else approximation = true;
                }
            }

            if (approximation)
                Loss("ODT-PICTURE-POSITION", "图片", "部分定位、复杂环绕、边界或图片变换使用近似排版。");
            return picture;

            static double ReadColorPercent(string? value) => value is null ? 0 :
                value.EndsWith('%') ? Real(value[..^1], double.NaN) / 100 : double.NaN;
        }

        private static TextPictureAnchor ReadAnchor(XElement frame, Properties graphic, string kind,
            double x, double y, bool fixedPage, ref bool approximation)
        {
            string? horizontalReference = graphic[Style + "horizontal-rel"], verticalReference = graphic[Style + "vertical-rel"];
            string? wrap = graphic[Style + "wrap"], protection = graphic[Style + "protect"];
            string? horizontalPosition = graphic[Style + "horizontal-pos"], verticalPosition = graphic[Style + "vertical-pos"];
            double margin = Length(graphic[Fo + "margin"], 0);
            approximation |= horizontalReference is not (null or "paragraph" or "paragraph-content" or "page" or "page-content" or "char") ||
                verticalReference is not (null or "paragraph" or "paragraph-content" or "page" or "page-content" or "line") ||
                horizontalPosition is not (null or "from-left" or "left" or "center" or "right") ||
                verticalPosition is not (null or "from-top" or "top" or "middle" or "bottom") ||
                wrap is not (null or "none" or "parallel" or "left" or "right" or "biggest" or "run-through") ||
                graphic[Style + "wrap-contour-mode"] is not (null or "outside" or "full") ||
                graphic[Style + "number-wrapped-paragraphs"] is not (null or "no-limit") ||
                graphic[Style + "rel-width"] is not (null or "scale") || graphic[Style + "rel-height"] is not (null or "scale") ||
                protection is not (null or "none" or "position");
            var element = frame.Element(Draw + "contour-polygon") ?? frame.Element(Draw + "contour-path");
            var contour = element is null ? null : ReadPictureContour(element);
            bool usesContour = graphic[Style + "wrap-contour"] is "true" or "1";
            approximation |= (usesContour || element is not null) && contour is null;
            var horizontal = horizontalReference switch
            {
                "page" => TextPictureHorizontalReference.Page,
                "page-content" => TextPictureHorizontalReference.Margin,
                "char" => TextPictureHorizontalReference.Character,
                "paragraph-content" => TextPictureHorizontalReference.ParagraphContent,
                null when kind == "page" => TextPictureHorizontalReference.Page,
                _ => TextPictureHorizontalReference.Column
            };
            var vertical = verticalReference switch
            {
                "page" => TextPictureVerticalReference.Page,
                "page-content" => TextPictureVerticalReference.Margin,
                "line" or "char" or "text" => TextPictureVerticalReference.Line,
                null when kind == "page" => TextPictureVerticalReference.Page,
                _ => TextPictureVerticalReference.Paragraph
            };
            if (fixedPage)
            {
                if (horizontal is not (TextPictureHorizontalReference.Page or TextPictureHorizontalReference.Margin))
                {
                    horizontal = TextPictureHorizontalReference.Page;
                    approximation = true;
                }
                if (vertical is not (TextPictureVerticalReference.Page or TextPictureVerticalReference.Margin))
                {
                    vertical = TextPictureVerticalReference.Page;
                    approximation = true;
                }
            }
            var mode = wrap switch
            {
                "none" => TextPictureWrap.TopAndBottom,
                "run-through" when graphic[Style + "run-through"] == "background" => TextPictureWrap.BehindText,
                "run-through" => TextPictureWrap.InFrontOfText,
                _ when usesContour && contour is not null => graphic[Style + "wrap-contour-mode"] == "full"
                    ? TextPictureWrap.Through : TextPictureWrap.Tight,
                _ => TextPictureWrap.Square
            };
            var side = wrap switch
            {
                "left" => TextPictureWrapSide.Left,
                "right" => TextPictureWrapSide.Right,
                "biggest" or "dynamic" => TextPictureWrapSide.Largest,
                _ => TextPictureWrapSide.Both
            };
            var hAlign = PictureAlignment(horizontalPosition);
            var vAlign = PictureAlignment(verticalPosition);
            uint.TryParse(Attr(frame, Draw + "z-index"), NumberStyles.None, CultureInfo.InvariantCulture, out uint layer);
            return new(horizontal, vertical, hAlign == TextPictureAlignment.Offset ? x : 0, vAlign == TextPictureAlignment.Offset ? y : 0,
                hAlign, vAlign, mode, side, Distance("left"), Distance("top"), Distance("right"), Distance("bottom"),
                Locked: protection?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("position") == true,
                AllowOverlap: graphic[Lo + "allow-overlap"] is not ("false" or "0"),
                LayoutInCell: graphic[Style + "flow-with-text"] is not ("false" or "0"), ZOrder: layer)
            {
                Contour = contour,
                AnchorToCharacter = !fixedPage && (kind is "char" or "page") &&
                    horizontal != TextPictureHorizontalReference.Character && vertical != TextPictureVerticalReference.Line
            };

            double Distance(string side) => Length(graphic[Fo + ("margin-" + side)], margin);
        }

        private static TextPictureContour? ReadPictureContour(XElement element)
        {
            const int extent = TextPictureContour.CoordinateSize;
            string? viewBox = Attr(element, Svg + "viewBox");
            var view = viewBox is null ? null : ContourNumbers(viewBox, 4);
            if (view is not [_, _, > 0, > 0]) return null;
            var transform = Matrix3x2.CreateTranslation(-view[0], -view[1]) *
                Matrix3x2.CreateScale(extent / view[2], extent / view[3]);

            FixedPathSegment[]? path;
            if (element.Name == Draw + "contour-polygon")
            {
                var data = Attr(element, Draw + "points");
                var coordinates = data is null ? null : ContourNumbers(data, TextPictureContour.MaximumSegments * 2);
                if (coordinates is not { Length: >= 6 } || coordinates.Length % 2 != 0) return null;
                var points = new Vector2[coordinates.Length / 2];
                for (int i = 0; i < points.Length; i++) points[i] = new(coordinates[i * 2], coordinates[i * 2 + 1]);
                path = TextPictureContour.Polygon(points).ToArray();
            }
            else path = Attr(element, Svg + "d") is { Length: > 0 and <= TextPictureContour.MaximumDataLength } data ? FixedSvgPath.Parse(data) : null;
            return path is null ? null : TextPictureContour.FromDrawingPath(path, transform,
                edited: Attr(element, Draw + "recreate-on-edit") is not ("true" or "1"));
        }

        private static float[]? ContourNumbers(string data, int maximum)
        {
            var tokens = data.Split([',', ' ', '\t', '\r', '\n'], maximum + 1, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > maximum) return null;
            var values = new float[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
                if (!float.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                    !float.IsFinite(values[i])) return null;
            return values;
        }

        private static bool RigidRotation(OpenDocumentTransform matrix) =>
            Math.Abs(matrix.A * matrix.A + matrix.B * matrix.B - 1) <= .00001 &&
            Math.Abs(matrix.A - matrix.D) <= .00001 && Math.Abs(matrix.B + matrix.C) <= .00001;

        private static double TransformLength(string? value, double fallback) => Length(value, Real(value, fallback));

        private static TextPictureAlignment PictureAlignment(string? value) => value switch
        {
            "left" or "top" => TextPictureAlignment.Start,
            "center" or "middle" => TextPictureAlignment.Center,
            "right" or "bottom" => TextPictureAlignment.End,
            _ => TextPictureAlignment.Offset
        };
    }

    private sealed partial class Writer
    {
        private XElement PictureLayout(TextPicture picture, XElement frame, RasterAsset? asset, int? pageNumber)
        {
            var properties = new XElement(Style + "graphic-properties");
            if (picture.Anchor is { } anchor)
            {
                string kind = pageNumber.HasValue ? "page" :
                    anchor.AnchorToCharacter || anchor.Horizontal == TextPictureHorizontalReference.Character ||
                    anchor.Vertical == TextPictureVerticalReference.Line ? "char" : "paragraph";
                frame.SetAttributeValue(Text + "anchor-type", kind);
                if (pageNumber is { } number) frame.SetAttributeValue(Text + "anchor-page-number", number);
                frame.SetAttributeValue(Draw + "z-index", anchor.ZOrder);
                properties.Add(WriteAnchor(anchor));
                if ((anchor.Contour ?? (anchor.UsesContour ? TextPictureContour.Rectangle : null)) is { } contour)
                    frame.Add(WritePictureContour(contour, picture.Width, picture.Height));
            }
            if (picture.Crop is { } crop)
            {
                if (picture.Svg is { } svg)
                    properties.Add(Attribute(Fo + "clip", WriteClip(crop, svg.Width * .75, svg.Height * .75)));
                else if (asset is not null)
                {
                    var (width, height) = OriginalPictureSize(asset);
                    properties.Add(Attribute(Fo + "clip", WriteClip(crop, width, height)));
                }
            }
            else if (picture.SourceCrop is { } margins)
                properties.Add(Attribute(Fo + "clip", WriteClip(margins)));
            if (picture.Opacity is { } opacity)
                properties.Add(Attribute(Draw + "image-opacity", Percent(opacity * 100)));
            if (picture.ColorAdjustments is { } color)
            {
                if (color.Grayscale) properties.Add(Attribute(Draw + "color-mode", "greyscale"));
                if (color.Brightness != 0) properties.Add(Attribute(Draw + "luminance", Percent(color.Brightness * 100)));
                if (color.Contrast != 0) properties.Add(Attribute(Draw + "contrast", Percent(color.Contrast * 100)));
            }

            double x = picture.Anchor?.X ?? 0, y = picture.Anchor?.Y ?? 0;
            if (picture.Anchor is not null)
            {
                frame.SetAttributeValue(Svg + "x", Point(x));
                frame.SetAttributeValue(Svg + "y", Point(y));
            }
            if (picture.Rotation % 360 != 0)
            {
                double cx = x + picture.Width / 2, cy = y + picture.Height / 2;
                string rotation = (-(picture.Rotation % 360) * Math.PI / 180).ToString("0.##########", CultureInfo.InvariantCulture);
                // Writer reads the frame offsets separately from the transform of its image.
                frame.SetAttributeValue(Draw + "transform",
                    $"translate({Point(-cx)} {Point(-cy)}) rotate({rotation}) translate({Point(cx)} {Point(cy)})");
            }
            // A named graphic parent keeps the frame editable as a Writer image.
            frame.SetAttributeValue(Draw + "style-name", _bodyStyles.Register("graphic", PictureStyleName,
                properties.HasAttributes ? properties : null));
            return frame;
        }

        private static XElement WritePictureContour(TextPictureContour contour, double width, double height)
        {
            var extent = TextPictureContour.CoordinateSize;
            var path = contour.DrawingPath()!;
            bool polygon = path.Count(item => item.Verb == FixedPathVerb.Move) == 1 &&
                path.Count(item => item.Verb == FixedPathVerb.Line) >= 2 && path.All(item => item.Verb != FixedPathVerb.Cubic);
            return new XElement(Draw + (polygon ? "contour-polygon" : "contour-path"),
                LengthAttribute(Svg + "width", width), LengthAttribute(Svg + "height", height),
                Attribute(Svg + "viewBox", FormattableString.Invariant($"0 0 {extent} {extent}")),
                Attribute(Draw + "recreate-on-edit", !contour.Edited),
                polygon ? Attribute(Draw + "points", string.Join(" ", path.Where(item => item.Verb != FixedPathVerb.Close)
                    .Select(item => FormattableString.Invariant($"{item.End.X:0.######},{item.End.Y:0.######}")))) :
                    Attribute(Svg + "d", contour.PathData));
        }

        private static IEnumerable<XAttribute?> WriteAnchor(TextPictureAnchor anchor)
        {
            string horizontal = anchor.Horizontal switch
            {
                TextPictureHorizontalReference.Page => "page",
                TextPictureHorizontalReference.Margin => "page-content",
                TextPictureHorizontalReference.Character => "char",
                TextPictureHorizontalReference.ParagraphContent => "paragraph-content",
                _ => "paragraph"
            };
            string vertical = anchor.Vertical switch
            {
                TextPictureVerticalReference.Page => "page",
                TextPictureVerticalReference.Margin => "page-content",
                TextPictureVerticalReference.Line => "line",
                _ => "paragraph"
            };
            string wrap = anchor.Wrap switch
            {
                TextPictureWrap.TopAndBottom => "none",
                TextPictureWrap.Square or TextPictureWrap.Tight or TextPictureWrap.Through => anchor.WrapSide switch
                {
                    TextPictureWrapSide.Left => "left",
                    TextPictureWrapSide.Right => "right",
                    TextPictureWrapSide.Largest => "biggest",
                    _ => "parallel"
                },
                _ => "run-through"
            };
            yield return Attribute(Style + "horizontal-rel", horizontal);
            yield return Attribute(Style + "horizontal-pos", AlignmentValue(anchor.HorizontalAlignment, "from-left", "left", "center", "right"));
            yield return Attribute(Style + "vertical-rel", vertical);
            yield return Attribute(Style + "vertical-pos", AlignmentValue(anchor.VerticalAlignment, "from-top", "top", "middle", "bottom"));
            yield return Attribute(Style + "wrap", wrap);
            if (anchor.UsesContour)
            {
                yield return Attribute(Style + "wrap-contour", true);
                yield return Attribute(Style + "wrap-contour-mode", anchor.Wrap == TextPictureWrap.Through ? "full" : "outside");
            }
            if (wrap == "run-through")
                yield return Attribute(Style + "run-through", anchor.Wrap == TextPictureWrap.BehindText ? "background" : "foreground");
            yield return LengthAttribute(Fo + "margin-left", anchor.DistanceLeft);
            yield return LengthAttribute(Fo + "margin-top", anchor.DistanceTop);
            yield return LengthAttribute(Fo + "margin-right", anchor.DistanceRight);
            yield return LengthAttribute(Fo + "margin-bottom", anchor.DistanceBottom);
            if (anchor.Locked) yield return Attribute(Style + "protect", "position");
            yield return Attribute(Style + "flow-with-text", anchor.LayoutInCell);
            if (!anchor.AllowOverlap) yield return Attribute(Lo + "allow-overlap", false);

            static string AlignmentValue(TextPictureAlignment value, string offset, string start, string center, string end) => value switch
            {
                TextPictureAlignment.Start => start,
                TextPictureAlignment.Center => center,
                TextPictureAlignment.End => end,
                _ => offset
            };
        }
    }
}
