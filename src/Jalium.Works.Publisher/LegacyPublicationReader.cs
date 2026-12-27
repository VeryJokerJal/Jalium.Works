using Jalium.Works.Engine;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader(CancellationToken token)
{
    private const int MaxObjects = 4096, MaxPages = 128, MaxStories = 1024;
    private readonly List<PublicationImportIssue> _issues = [];
    private readonly Dictionary<int, string> _stories = [];
    private readonly Dictionary<int, PptRecord> _pictures = [];
    private readonly Dictionary<int, ArtShape> _shapes = [];
    private PublicationImportFormat _format;
    private RasterAsset? _thumbnail;

    internal PublicationMigration ReadOwned(byte[] source)
    {
        token.ThrowIfCancellationRequested();
        if (!CompoundFileReader.Matches(source)) return Block("PUB-SIGNATURE", "文件缺少 Office 复合文档头。");
        try
        {
            var file = new CompoundFileReader(source, token, includeChildren: true);
            if (file.Contains("EncryptedPackage") || file.Contains("EncryptionInfo"))
                return Block("PUB-PROTECTED", "不能导入受保护的文件。");
            var contents = file.Stream("Contents", 32 * 1024 * 1024);
            if (contents is not { Length: >= 12 } || U16(contents, 0) != 0xace8)
                return Block("PUB-CONTENTS", "无法识别 Publisher 主数据流。");
            _format = U16(contents, 2) switch
            {
                0x2c => PublicationImportFormat.OfficeArt2C,
                0x22 => PublicationImportFormat.Legacy22,
                _ => PublicationImportFormat.Unrecognized
            };
            ReadPart("PUB-PREVIEW", "原文件缩略图", "缩略图缺失或格式不受支持。", () =>
                _thumbnail = ReadThumbnail(file.Stream("\u0005SummaryInformation", 8 * 1024 * 1024)));
            if (_format == PublicationImportFormat.Unrecognized)
                return Block("PUB-VERSION", "此 PUB 版本仅能检查缩略图。");
            if (U32(contents, 8) != contents.Length)
                return Block("PUB-SIZE", "主数据流长度与文件头不一致，未生成副本。");
            int index = 0;
            foreach (string storage in file.Storages)
            {
                if (!file.HasChildren(storage) || storage.Equals("Escher", StringComparison.OrdinalIgnoreCase) ||
                    storage.Equals("Quill", StringComparison.OrdinalIgnoreCase) ||
                    storage.Equals("Quill/QuillSub", StringComparison.OrdinalIgnoreCase)) continue;
                Loss("PUB-STORAGE", $"附属存储 {++index}", "未读取嵌入数据或可执行内容。");
                if (index >= MaxObjects) return Block("PUB-LIMIT", "附属存储数量超限。");
            }
            ReadPart("PUB-QUILL", "正文", "文字流不完整，未导入正文。", () =>
                ReadStories(file.Stream("Quill/QuillSub/CONTENTS", 16 * 1024 * 1024)));
            ReadPart("PUB-PICTURES", "图片库", "部分图片记录无效或超限。", () =>
                ReadPictures(file.Stream("Escher/EscherDelayStm", 48 * 1024 * 1024)));
            if (_format == PublicationImportFormat.OfficeArt2C)
                ReadPart("PUB-LAYOUT", "版面", "未能解析固定版面，改用顺序重排。", () =>
                    ReadLayout(contents, file.Stream("Escher/EscherStm", 16 * 1024 * 1024)));
            else
                Loss("PUB-LEGACY", "旧版 0x22", "保留文字段落，原有几何位置、插图与绘图不能恢复。");

            var result = BuildCopy();
            if (result is null) return Block("PUB-EMPTY", "没有可确认的正文或图片。不会用原文件缩略图代替重建页。");
            DocumentValidation.Validate(result);
            return new(_format, _thumbnail, result, _issues);
        }
        catch (Exception error) when (InvalidPart(error))
        {
            return Block("PUB-DAMAGED", "文件结构无效、重建超限或版本不支持。");
        }
    }

    private static bool InvalidPart(Exception error) => error is InvalidDataException or NotSupportedException
        or ArgumentException or OverflowException or EndOfStreamException;

    private void ReadPart(string code, string location, string reason, Action parse)
    {
        token.ThrowIfCancellationRequested();
        try { parse(); }
        catch (Exception error) when (InvalidPart(error)) { Loss(code, location, reason); }
    }

    private PublicationMigration Block(string code, string reason)
    {
        _issues.Add(new(PublicationImportSeverity.Blocked, code, "文件", reason));
        return new(_format, _thumbnail, null, _issues);
    }

    private void Loss(string code, string location, string reason, int? page = null) =>
        _issues.Add(new(PublicationImportSeverity.Loss, code, location, reason, page));

    private static int U16(ReadOnlySpan<byte> buffer, int at) => ReadUInt16LittleEndian(buffer[at..]);
    private static int U32(ReadOnlySpan<byte> buffer, int at) => checked((int)ReadUInt32LittleEndian(buffer[at..]));
    private static int I32(ReadOnlySpan<byte> buffer, int at) => ReadInt32LittleEndian(buffer[at..]);
    private static InvalidDataException Bad() => new("PUB 数据超出处理范围。");
}
