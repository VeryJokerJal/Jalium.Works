using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private const ushort SoundCollection = 2020, Sound = 2022, SoundData = 2023, ExternalObjectReference = 3009,
        ExternalMediaAtom = 4100, EmbeddedWave = 4111, EmbeddedWaveAtom = 4115;

    private sealed partial class Reader
    {
        private readonly Dictionary<uint, (uint Sound, ushort Flags)> _waveReferences = [];
        private readonly Dictionary<uint, PptRecord> _sounds = [];
        private readonly Dictionary<uint, SlideMediaAsset?> _waveAssets = [];
        private readonly ImmutableDictionary<Guid, SlideMediaAsset>.Builder _media = ImmutableDictionary.CreateBuilder<Guid, SlideMediaAsset>();
        private long _mediaBytes;

        private void ReadMediaCatalog()
        {
            foreach (var entry in _document.Child(ExternalObjects).Children.Where(item => item.Type == EmbeddedWave))
            {
                _token.ThrowIfCancellationRequested();
                var media = entry.Child(ExternalMediaAtom);
                var wave = entry.Child(EmbeddedWaveAtom);
                if (media.Data.Length != 8 || wave.Data.Length != 8 || _waveReferences.Count == 4_096 ||
                    !_waveReferences.TryAdd(media.UInt32(0), (wave.UInt32(0), media.UInt16(4))))
                    Loss("PPT-BINARY-MEDIA", "嵌入音频", "部分音频引用无效或超出转换容量。");
            }

            if (_waveReferences.Count == 0) return;
            foreach (var sound in _document.Child(SoundCollection).Children.Where(item => item.Type == Sound))
            {
                _token.ThrowIfCancellationRequested();
                var identifier = sound.Children.FirstOrDefault(item => item.Type == CString && item.Instance == 2);
                if (identifier.Data.Length is > 0 and <= 22 && identifier.Data.Length % 2 == 0 &&
                    uint.TryParse(Unicode(identifier.Data), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) &&
                    id != 0 && _sounds.Count < 4_096)
                    _sounds.TryAdd(id, sound);
            }
        }

        private SlideMedia? ReadEmbeddedWave(PptRecord reference, string name, string location)
        {
            if (reference.Data.Length != 4 || !_waveReferences.TryGetValue(reference.UInt32(0), out var wave)) return null;
            var sound = _sounds.GetValueOrDefault(wave.Sound);
            if (!_waveAssets.TryGetValue(wave.Sound, out var asset))
            {
                var payload = sound.Child(SoundData).Data;
                if (payload.Length is >= 44 and <= SlideMediaAsset.MaximumFileBytes && payload.Span.StartsWith("RIFF"u8) &&
                    payload.Span[8..12].SequenceEqual("WAVE"u8))
                {
                    var candidate = SlideMediaAsset.Read(payload.Span, ".wav");
                    if (!_media.TryGetValue(candidate.Id, out asset) && _media.Count < SlideMediaAsset.MaximumAssets &&
                        _mediaBytes + candidate.Bytes.Length <= SlideMediaAsset.MaximumDocumentBytes)
                    {
                        _media.Add(candidate.Id, asset = candidate);
                        _mediaBytes += candidate.Bytes.Length;
                    }
                }
                _waveAssets.Add(wave.Sound, asset);
            }
            if (asset is null) return null;
            if ((wave.Flags & 6) != 0)
                Loss("PPT-BINARY-MEDIA-CONTROL", location, "嵌入音频已保留，旧版的旁白和播放后回卷设置需要重新调整。");

            if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl))
                name = "嵌入音频.wav";
            return new(SlideMediaKind.Audio, name, asset.Id, Loop: (wave.Flags & 1) != 0);
        }
    }
}
