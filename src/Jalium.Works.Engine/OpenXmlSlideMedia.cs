using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Media2010 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace MediaOptions = "urn:jalium:works:presentation:media:1";
    private const string MediaUri = "{DAA4B4D4-6D71-4841-9C94-3DE7FCFB9230}";
    private const string MediaOptionsUri = "{C6D05523-33A4-473A-B413-A861D420CCC8}";
    private const string MediaRelation = "http://schemas.microsoft.com/office/2007/relationships/media";

    private sealed class PresentationMediaReader(PackageReader package, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly ImmutableDictionary<Guid, SlideMediaAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, SlideMediaAsset>();
        private readonly Dictionary<string, SlideMediaAsset> _byPart = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;

        internal ImmutableDictionary<Guid, SlideMediaAsset> Assets => _assets.ToImmutable();

        internal SlideMedia? Read(XElement picture, string slidePart, IReadOnlyDictionary<string, XElement> timing)
        {
            var properties = SlideNonVisualProperties(picture);
            var nv = Child(Child(picture, "nvPicPr"), "nvPr");
            var native = nv?.Elements().FirstOrDefault(item => item.Name.LocalName is "videoFile" or "audioFile" or "wavAudioFile" or "quickTimeFile");
            var extension = Items(Child(nv, "extLst"), "ext").FirstOrDefault(item => Attr(item, "uri") == MediaUri)?.Element(Media2010 + "media");
            var options = Items(Child(nv, "extLst"), "ext").FirstOrDefault(item => Attr(item, "uri") == MediaOptionsUri)?.Element(MediaOptions + "options");
            if (native is null && extension is null && options is null) return null;

            var kind = native?.Name.LocalName is "audioFile" or "wavAudioFile" || Attr(options, "kind") == "audio"
                ? SlideMediaKind.Audio : SlideMediaKind.Video;
            string category = kind == SlideMediaKind.Audio ? "audio" : "video";
            string? linked = Attr(extension, "link") is { } extensionLink ? External(extensionLink, MediaRelation) : null;
            string? fallbackKey = Attr(native, "link") ?? Attr(native, "embed");
            string? fallbackLink = fallbackKey is not null ? External(fallbackKey, category) : null;
            linked ??= fallbackLink;
            string? path = null;
            if (linked is null)
            {
                path = EmbedId(extension) is { } embed ? package.Related(slidePart, MediaRelation, embed) : null;
                path ??= fallbackKey is not null ? package.Related(slidePart, category, fallbackKey) : null;
            }

            string name = new string((Attr(options, "name") ?? Attr(properties, "name") ?? (kind == SlideMediaKind.Audio ? "音频" : "视频"))
                .Where(character => !char.IsControl(character)).Take(255).ToArray()).Trim();
            if (name.Length == 0) name = kind == SlideMediaKind.Audio ? "音频" : "视频";
            Guid? assetId = null;
            if (path is not null)
            {
                try
                {
                    if (!_byPart.TryGetValue(path, out var asset))
                    {
                        asset = SlideMediaAsset.Create(package.ReadEmbeddedPart(path, SlideMediaAsset.MaximumFileBytes), path);
                        if (!_assets.ContainsKey(asset.Id))
                        {
                            if (_assets.Count >= SlideMediaAsset.MaximumAssets || _bytes + asset.Bytes.Length > SlideMediaAsset.MaximumDocumentBytes)
                                throw new InvalidDataException("嵌入媒体超出演示文稿的资源预算。");
                            _bytes += asset.Bytes.Length;
                            _assets.Add(asset.Id, asset);
                        }
                        _byPart.Add(path, asset);
                    }
                    if (native is null && options is null) kind = asset.Kind;
                    if (kind != asset.Kind) throw new InvalidDataException("媒体类型与文件格式不一致。");
                    assetId = asset.Id;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException)
                {
                    notices.Add(Loss("PPT-MEDIA-SOURCE", path, error.Message));
                }
            }
            else if (linked is null && Attr(options, "missing") is not ("1" or "true"))
                notices.Add(Loss("PPT-MEDIA-SOURCE", slidePart, "媒体的来源丢失或超出可识别范围。可重新链接至本机文件。"));

            var trim = extension?.Element(Media2010 + "trim");
            double start = Number(Attr(trim, "st") ?? Attr(options, "trimStart"));
            double end = Number(Attr(trim, "end") ?? Attr(options, "trimEnd"));
            if (!SlideMedia.ValidTrim(start) || !SlideMedia.ValidTrim(end) || extension?.Elements().Any(item => item != trim) == true)
                notices.Add(Loss("PPT-MEDIA-OPTIONS", slidePart, "部分媒体裁剪、淡入淡出、书签或外部字幕设置仅随原件保留。"));
            timing.TryGetValue(Attr(properties, "id") ?? "", out var mediaTiming);
            double volume = Attr(mediaTiming, "mute") is "1" or "true" ? 0 :
                Number(Attr(mediaTiming, "vol"), 100_000) / 100_000;
            if (mediaTiming is null) volume = Number(Attr(options, "volume"), 1);
            return new(kind, name, assetId, linked, SlideMedia.ValidTrim(start) ? start : 0, SlideMedia.ValidTrim(end) ? end : 0,
                double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 1,
                Attr(Child(mediaTiming, "cTn"), "repeatCount") == "indefinite" || Attr(options, "loop") is "1" or "true",
                Attr(options, "captions") is "1" or "true");

            string? External(string key, string type)
            {
                if (package.ExternalRelationship(slidePart, key, type) is not { } link || !SlideMedia.IsValidLink(link)) return null;
                package.PreserveExternal(slidePart, key);
                return link;
            }
        }
    }

    private static IReadOnlyDictionary<string, XElement> ReadSlideMediaTiming(XElement slide) =>
        ChildrenDeep(Child(slide, "timing"), "cMediaNode").Where(item => item.Parent?.Name.LocalName is "audio" or "video")
            .Select(item => (Key: Attr(Child(Child(item, "tgtEl"), "spTgt"), "spid"), Item: item))
            .Where(entry => entry.Key is not null).GroupBy(entry => entry.Key!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Item, StringComparer.Ordinal);

    private sealed class PresentationMediaWriter(PresentationDocument document)
    {
        private readonly HashSet<Guid> _written = [];

        internal XElement Write(PackageWriter package, SlideObject item, SlideMedia media, int id, XElement? action,
            List<(string Id, string Type, string Target)> local, List<(string Id, string Type, string Target)> external)
        {
            string? poster = null;
            if (item.AssetId is { } posterId)
            {
                poster = $"rIdImage{id - 1}";
                local.Add((poster, "image", "../media/" + package.Raster("ppt/media", document.Assets[posterId])));
            }
            string kind = media.Kind == SlideMediaKind.Audio ? "audio" : "video";
            string nativeId = $"rIdPlayable{id}";
            string extensionId = $"rIdMedia{id}";
            bool missing = media.EmbeddedAssetId is null && media.LinkedSource is null;
            if (media.EmbeddedAssetId is { } mediaId)
            {
                var asset = document.MediaAssets[mediaId];
                string file = $"{asset.Id:N}{asset.Extension}";
                if (_written.Add(asset.Id)) package.AddEmbeddedPart("ppt/media/" + file, asset.Bytes.AsSpan(), asset.ContentType);
                local.Add((nativeId, kind, "../media/" + file));
                local.Add((extensionId, MediaRelation, "../media/" + file));
            }
            else if (media.LinkedSource is { } link)
            {
                external.Add((nativeId, kind, link));
                external.Add((extensionId, MediaRelation, link));
            }
            var trim = media.TrimStartMilliseconds != 0 || media.TrimEndMilliseconds != 0
                ? new XElement(Media2010 + "trim", new XAttribute("st", media.TrimStartMilliseconds), new XAttribute("end", media.TrimEndMilliseconds)) : null;
            var extensions = new XElement(P + "extLst",
                !missing ? new XElement(P + "ext", new XAttribute("uri", MediaUri), new XElement(Media2010 + "media",
                    new XAttribute(XNamespace.Xmlns + "p14", Media2010), new XAttribute(R + (media.LinkedSource is null ? "embed" : "link"), extensionId), trim)) : null,
                missing || media.ShowCaptions || item.MorphKey is not null ? new XElement(P + "ext", new XAttribute("uri", MediaOptionsUri), new XElement(MediaOptions + "options",
                    new XAttribute("kind", kind), media.ShowCaptions ? new XAttribute("captions", 1) : null,
                    item.MorphKey is null ? null : new XAttribute("name", media.Name),
                    missing ? new[] { new XAttribute("missing", 1), new XAttribute("trimStart", media.TrimStartMilliseconds),
                        new XAttribute("trimEnd", media.TrimEndMilliseconds), new XAttribute("volume", media.Volume),
                        new XAttribute("loop", media.Loop ? 1 : 0) } : null)) : null);
            var picture = WritePicture(item, poster, id, action ?? (!missing
                ? new XElement(A + "hlinkClick", new XAttribute(R + "id", ""), new XAttribute("action", "ppaction://media")) : null));
            var nonVisual = picture.Element(P + "nvPicPr")!;
            nonVisual.Element(P + "cNvPr")!.SetAttributeValue("name", media.Name);
            nonVisual.Element(P + "nvPr")!.Add(!missing ? new XElement(A + (kind + "File"), new XAttribute(R + "link", nativeId)) : null, extensions);
            return picture;
        }
    }

    private static XElement WriteSlideMediaTiming(SlideMedia media, int shape, int node) =>
        new(P + (media.Kind == SlideMediaKind.Audio ? "audio" : "video"),
            new XElement(P + "cMediaNode", new XAttribute("vol", Math.Round(media.Volume * 100_000)),
                new XElement(P + "cTn", new XAttribute("id", node), new XAttribute("dur", "media"),
                    media.Loop ? new XAttribute("repeatCount", "indefinite") : null,
                    new XElement(P + "stCondLst", new XElement(P + "cond", new XAttribute("delay", "indefinite")))),
                new XElement(P + "tgtEl", new XElement(P + "spTgt", new XAttribute("spid", shape)))));
}
