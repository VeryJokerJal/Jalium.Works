using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private readonly Dictionary<int, TextPicture?> _pictures = [];
        private long _pictureBytes;

        private TextPicture? TryReadPicture(int cp, int offset)
        {
            if (_pictures.TryGetValue(offset, out var cached))
                return cached is not null ? cached with { Id = Id("picture", cp) } : null;
            if (_pictures.Count >= TextPictures.MaximumPictures) throw Invalid("图片数量");
            TextPicture? picture = null;
            try
            {
                var header = Slice(_data, offset, 68, "图片头").Span;
                int length = BoundedLength(U32(header, 0), RasterAsset.MaximumImageBytes + 65_536, "图片大小");
                if (length <= 68 || U16(header, 4) != 68 || U16(header, 6) != 0x64)
                    throw new NotSupportedException("仅映射含有本地图像的 DOC 内嵌图片。");
                var inline = Slice(_data, offset + 68, length - 68, "图片记录");
                var shape = PptRecord.Read(inline, 0);
                if (shape.Type != 0xf004) throw Invalid("内嵌图形");
                var options = ReadPictureOptions(shape);
                var image = PptRecord.ReadSequence(inline[(PptRecord.HeaderSize + shape.Data.Length)..])
                    .Take(64).FirstOrDefault(record => record.Type is 0xf007 or 0xf01d or 0xf01e or 0xf02a);
                if (image.Type == 0xf007)
                {
                    int embedded = 36 + image.Byte(33);
                    if (embedded > image.Data.Length) throw Invalid("图片数据位置");
                    image = embedded < image.Data.Length ? PptRecord.Read(image.Data, embedded) :
                        PptRecord.Read(_word, image.Int32(28));
                }
                var asset = OfficeArtRaster.Read(image);
                if (!_assets.ContainsKey(asset.Id))
                {
                    if (_pictureBytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes) throw Invalid("图片总大小");
                    _pictureBytes += asset.Bytes.Length;
                    _assets.Add(asset.Id, asset);
                }
                double width = PictureSize(I16(header, 28), U16(header, 32), asset.PixelWidth);
                double height = PictureSize(I16(header, 30), U16(header, 34), asset.PixelHeight);
                var crop = new ImageCrop(options.Left, options.Top, options.Right, options.Bottom);
                if (!crop.IsValid) Loss("DOC-PICTURE-CROP", "正文图片", "超出图片边缘的裁剪随 DOC 原件保留。");
                picture = new(Id("picture", cp), asset.Id, width, height,
                    crop.IsValid && crop != new ImageCrop(0, 0, 0, 0) ? crop : null,
                    AlternateText: options.Description, Rotation: options.Rotation % 360);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                Loss("DOC-PICTURE", "正文图片", "缺失、外链或无法转换的旧式图片随 DOC 原件保留。");
            }
            _pictures.Add(offset, picture);
            return picture;

            static double PictureSize(int twips, int scale, int pixels) =>
                Math.Clamp((twips > 0 ? twips / 20d : pixels * .75) * (scale > 0 ? scale / 1000d : 1), .05, 14_400);
        }

        private static PictureOptions ReadPictureOptions(PptRecord shape)
        {
            var result = new PictureOptions();
            foreach (var options in shape.Children.Where(record => record.Type is 0xf00b or 0xf121 or 0xf122))
            {
                int offset = options.Instance * 6;
                var bytes = options.Data.Span;
                if (offset > bytes.Length) throw Invalid("绘图属性目录");
                for (int slot = 0; slot < options.Instance; slot++)
                {
                    ushort key = U16(bytes, slot * 6);
                    uint value = U32(bytes, slot * 6 + 2);
                    int id = key & 0x3fff;
                    if ((key & 0x8000) == 0)
                    {
                        double amount = unchecked((int)value) / 65_536d;
                        result = id switch
                        {
                            4 => result with { Rotation = amount }, 0x100 => result with { Top = amount },
                            0x101 => result with { Bottom = amount }, 0x102 => result with { Left = amount },
                            0x103 => result with { Right = amount }, _ => result
                        };
                        continue;
                    }
                    int length = BoundedLength(value, bytes.Length - offset, "绘图属性长度");
                    if (id == 0x381 && length is > 0 and <= 8194 && (length & 1) == 0)
                    {
                        string description = Encoding.Unicode.GetString(bytes.Slice(offset, length)).TrimEnd('\0');
                        result = result with { Description = string.Concat(description.Where(character => !char.IsControl(character) &&
                            character is not ('\ufffe' or '\uffff'))) };
                    }
                    offset += length;
                }
            }
            return result;
        }

        private sealed record PictureOptions(double Left = 0, double Top = 0, double Right = 0, double Bottom = 0,
            double Rotation = 0, string Description = "");
    }
}
