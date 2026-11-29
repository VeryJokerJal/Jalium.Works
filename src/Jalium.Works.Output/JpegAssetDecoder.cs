using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal static partial class RasterAssetDecoder
{
    private static DecodedRaster DecodeJpeg(ReadOnlySpan<byte> bytes, int expectedWidth, int expectedHeight) =>
        new JpegReader(bytes, expectedWidth, expectedHeight).Decode();

    // The marker stream is defined in ITU-T T.81. APP0 and APP14 identify common color transforms.
    internal static ReadOnlySpan<byte> JpegZigZag =>
    [
         0,  1,  8, 16,  9,  2,  3, 10, 17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];
    private static readonly float[] JpegBasis = BuildJpegBasis();
    internal static ReadOnlySpan<float> JpegTransformBasis => JpegBasis;

    private ref struct JpegReader(ReadOnlySpan<byte> data, int expectedWidth, int expectedHeight)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly ushort[]?[] _quantizers = new ushort[4][];
        private readonly JpegHuffman?[] _huffman = new JpegHuffman[8];
        private JpegComponent[] _components = [];
        private int _position;
        private int _width, _height, _maxH, _maxV, _unitColumns, _unitRows;
        private int _restarts, _scans, _adobe = -1;
        private bool _progressive, _jfif;

        internal DecodedRaster Decode()
        {
            if (_data.Length < 4 || _data[0] != 255 || _data[1] != 216)
                throw new InvalidDataException("JPEG 文件签名无效。");
            _position = 2;
            while (_position < _data.Length)
            {
                int marker = NextMarker();
                if (marker == 0xd9)
                {
                    if (_scans == 0 || _components.Any(component => component.Bits[0] < 0))
                        throw new InvalidDataException("JPEG 缺少必要的像素扫描。");
                    return Render();
                }
                if (marker is 0xd8 or >= 0xd0 and <= 0xd7)
                    throw new InvalidDataException("JPEG 标记顺序无效。");
                if (marker == 1) continue;
                var body = Segment();
                switch (marker)
                {
                    case 0xc0 or 0xc1 or 0xc2: ReadFrame(body, marker == 0xc2); break;
                    case 0xc4: ReadHuffman(body); break;
                    case 0xdb: ReadQuantizers(body); break;
                    case 0xdd:
                        if (body.Length != 2) throw new InvalidDataException("JPEG 重启间隔无效。");
                        _restarts = BinaryPrimitives.ReadUInt16BigEndian(body);
                        break;
                    case 0xda: ReadScan(body); break;
                    case 0xe0: _jfif |= body.StartsWith("JFIF\0"u8); break;
                    case 0xee:
                        if (body.Length >= 12 && body.StartsWith("Adobe"u8)) _adobe = body[11];
                        break;
                    case >= 0xc0 and <= 0xcf:
                    case 0xdc:
                        throw new NotSupportedException("固定页面支持 8 位 Huffman 顺序和渐进 JPEG。");
                }
            }
            throw new InvalidDataException("JPEG 缺少结束标记。");
        }

        private int NextMarker()
        {
            if (_position >= _data.Length || _data[_position++] != 255)
                throw new InvalidDataException("JPEG 标记无效或截断。");
            while (_position < _data.Length && _data[_position] == 255) _position++;
            if (_position >= _data.Length || _data[_position] == 0)
                throw new InvalidDataException("JPEG 标记无效或截断。");
            return _data[_position++];
        }

        private ReadOnlySpan<byte> Segment()
        {
            if (_data.Length - _position < 2) throw new InvalidDataException("JPEG 数据段被截断。");
            int length = BinaryPrimitives.ReadUInt16BigEndian(_data[_position..]);
            if (length < 2 || length > _data.Length - _position) throw new InvalidDataException("JPEG 数据段长度无效。");
            var result = _data.Slice(_position + 2, length - 2);
            _position += length;
            return result;
        }

        private void ReadFrame(ReadOnlySpan<byte> body, bool progressive)
        {
            if (!_components.AsSpan().IsEmpty || body.Length < 6)
                throw new InvalidDataException("JPEG 图像帧无效或重复。");
            if (body[0] != 8) throw new NotSupportedException("固定页面支持 8 位 JPEG 样本。");
            _height = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
            _width = BinaryPrimitives.ReadUInt16BigEndian(body[3..]);
            EnsureDimensions(_width, _height);
            if (_width != expectedWidth || _height != expectedHeight)
                throw new InvalidDataException("JPEG 实际尺寸与图片资源记录不符。");
            int count = body[5];
            if (count is not (1 or 3 or 4) || body.Length != 6 + 3 * count)
                throw new NotSupportedException("JPEG 通道数或帧布局不受支持。");
            _progressive = progressive;
            _components = new JpegComponent[count];
            var ids = new HashSet<byte>();
            for (int index = 0; index < count; index++)
            {
                int from = 6 + index * 3;
                byte id = body[from];
                int horizontal = body[from + 1] >> 4, vertical = body[from + 1] & 15;
                int table = body[from + 2];
                if (!ids.Add(id) || horizontal is < 1 or > 4 || vertical is < 1 or > 4 || table > 3)
                    throw new InvalidDataException("JPEG 通道索引、采样率或量化表号无效。");
                _maxH = Math.Max(horizontal, _maxH); _maxV = Math.Max(vertical, _maxV);
                _components[index] = new(id, horizontal, vertical, table);
            }
            _unitColumns = DivideRoundUp(_width, _maxH * 8);
            _unitRows = DivideRoundUp(_height, _maxV * 8);
            long storedSamples = 0;
            foreach (var component in _components)
            {
                component.Width = DivideRoundUp(_width * component.H, _maxH);
                component.Height = DivideRoundUp(_height * component.V, _maxV);
                component.StrideBlocks = _unitColumns * component.H;
                component.RowBlocks = _unitRows * component.V;
                storedSamples += (long)component.StrideBlocks * component.RowBlocks * 64;
            }
            if (storedSamples > 85_000_000)
                throw new InvalidDataException("JPEG 通道缓冲区超出解码预算。");
        }

        private void ReadQuantizers(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int precision = bytes[0] >> 4, id = bytes[0] & 15;
                int length = 1 + (precision + 1) * 64;
                if (id > 3 || precision > 1 || bytes.Length < length)
                    throw new InvalidDataException("JPEG 量化表无效或不完整。");
                var quantizer = new ushort[64];
                for (int index = 0; index < 64; index++)
                {
                    int value = precision == 0 ? bytes[index + 1] : BinaryPrimitives.ReadUInt16BigEndian(bytes[(index * 2 + 1)..]);
                    if (value == 0) throw new InvalidDataException("JPEG 量化表包含零值。");
                    quantizer[JpegZigZag[index]] = (ushort)value;
                }
                _quantizers[id] = quantizer;
                bytes = bytes[length..];
            }
        }

        private void ReadHuffman(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                if (bytes.Length < 17) throw new InvalidDataException("JPEG Huffman 表不完整。");
                int kind = bytes[0] >> 4, id = bytes[0] & 15, size = 0;
                for (int index = 1; index <= 16; index++) size += bytes[index];
                if (kind > 1 || id > 3 || size is 0 or > 256 || bytes.Length < 17 + size)
                    throw new InvalidDataException("JPEG Huffman 表无效。");
                _huffman[kind * 4 + id] = new JpegHuffman(bytes.Slice(1, 16), bytes.Slice(17, size));
                bytes = bytes[(17 + size)..];
            }
        }

        private void ReadScan(ReadOnlySpan<byte> body)
        {
            if (_components.Length == 0 || body.IsEmpty || ++_scans > 96)
                throw new InvalidDataException("JPEG 扫描数量超出预算或缺少帧定义。");
            int count = body[0];
            if (count == 0 || count > _components.Length || body.Length != 4 + 2 * count)
                throw new InvalidDataException("JPEG 扫描头无效。");
            int first = body[^3], last = body[^2], high = body[^1] >> 4, low = body[^1] & 15;
            if (!_progressive && (first != 0 || last != 63 || high != 0 || low != 0) ||
                _progressive && (first > last || last > 63 || first == 0 && last != 0 || first > 0 && count != 1 ||
                    high > 13 || low > 13 || high != 0 && high != low + 1))
                throw new InvalidDataException("JPEG 光谱选择或逐次逼近参数无效。");
            var scan = new JpegScanComponent[count];
            var ids = new HashSet<byte>();
            for (int index = 0; index < count; index++)
            {
                byte id = body[1 + index * 2];
                var component = _components.FirstOrDefault(item => item.Id == id);
                int table = body[2 + index * 2], dc = table >> 4, ac = table & 15;
                if (component is null || !ids.Add(id) || dc > 3 || ac > 3)
                    throw new InvalidDataException("JPEG 扫描引用了无效通道或 Huffman 表。");
                var dcTable = _huffman[dc];
                var acTable = _huffman[4 + ac];
                if ((first == 0 && high == 0 && dcTable is null) || (last > 0 && acTable is null))
                    throw new InvalidDataException("JPEG 扫描缺少所需的 Huffman 表。");
                component.Quantizer ??= _quantizers[component.QuantizerIndex] ??
                    throw new InvalidDataException("JPEG 扫描缺少量化表。");
                for (int coefficient = first; coefficient <= last; coefficient++)
                {
                    if (component.Bits[coefficient] != (high == 0 ? -1 : high))
                        throw new InvalidDataException("JPEG 扫描重复或逐次逼近次序无效。");
                    component.Bits[coefficient] = high == 0 && !_progressive ? 0 : low;
                }
                scan[index] = new(component, dcTable, acTable);
                if (_progressive) component.EnsureCoefficients(); else component.EnsurePlane();
            }

            bool interleaved = count > 1;
            if (interleaved && scan.Sum(part => part.Component.H * part.Component.V) > 10)
                throw new InvalidDataException("JPEG MCU 的采样块数超出规范预算。");
            int columns = interleaved ? _unitColumns : DivideRoundUp(scan[0].Component.Width, 8);
            int rows = interleaved ? _unitRows : DivideRoundUp(scan[0].Component.Height, 8);
            var bits = new JpegBits(_data, _position);
            Span<short> block = stackalloc short[64];
            int units = 0, nextRestart = 0, endOfBand = 0;
            for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++, units++)
            {
                if (_restarts != 0 && units > 0 && units % _restarts == 0)
                {
                    if (endOfBand != 0) throw new InvalidDataException("JPEG 渐进数据跨越重启边界。");
                    bits.Restart(nextRestart++ & 7);
                    foreach (var component in scan) component.Dc = 0;
                }
                foreach (var member in scan)
                {
                    var component = member.Component;
                    int blocksX = interleaved ? component.H : 1, blocksY = interleaved ? component.V : 1;
                    for (int y = 0; y < blocksY; y++)
                    for (int x = 0; x < blocksX; x++)
                    {
                        int blockX = column * blocksX + x, blockY = row * blocksY + y;
                        if (_progressive)
                            ReadProgressiveBlock(ref bits, member, component.Block(blockX, blockY), first, last, high, low, ref endOfBand);
                        else
                        {
                            ReadSequentialBlock(ref bits, member, block);
                            PutJpegBlock(component, blockX, blockY, block);
                        }
                    }
                }
            }
            if (endOfBand != 0) throw new InvalidDataException("JPEG 渐进数据超出声明尺寸。");
            _position = bits.Position;
        }

        private DecodedRaster Render()
        {
            if (_progressive)
            {
                foreach (var component in _components)
                {
                    component.EnsurePlane();
                    for (int y = 0; y < DivideRoundUp(component.Height, 8); y++)
                    for (int x = 0; x < DivideRoundUp(component.Width, 8); x++)
                        PutJpegBlock(component, x, y, component.Block(x, y));
                    component.Coefficients = null;
                }
            }
            bool rgb = _components.Length == 3 && (_adobe == 0 || _adobe < 0 && !_jfif &&
                _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B');
            if (_components.Length == 3 && _adobe is > 1 || _components.Length == 4 && _adobe is 1 or > 2)
                throw new NotSupportedException("JPEG 颜色变换不受支持。");
            var samplers = new JpegSampler[_components.Length];
            for (int channel = 0; channel < samplers.Length; channel++)
                samplers[channel] = new(_components[channel], _width, _height, _maxH, _maxV);
            var pixels = GC.AllocateUninitializedArray<byte>(_width * _height * 4);
            int offset = 0;
            for (int y = 0; y < _height; y++)
            for (int x = 0; x < _width; x++, offset += 4)
            {
                int red = samplers[0].Sample(x, y), green = red, blue = red;
                if (_components.Length > 1)
                {
                    green = samplers[1].Sample(x, y);
                    blue = samplers[2].Sample(x, y);
                    if (_components.Length == 3 && !rgb || _adobe == 2)
                        (red, green, blue) = ConvertYCbCr(red, green, blue);
                    if (_components.Length == 4)
                    {
                        int key = samplers[3].Sample(x, y);
                        if (_adobe == 2) (red, green, blue) = (255 - red, 255 - green, 255 - blue);
                        if (_adobe < 0) (red, green, blue, key) = (255 - red, 255 - green, 255 - blue, 255 - key);
                        (red, green, blue) = ((red * key + 127) / 255, (green * key + 127) / 255, (blue * key + 127) / 255);
                    }
                }
                pixels[offset] = (byte)red; pixels[offset + 1] = (byte)green; pixels[offset + 2] = (byte)blue; pixels[offset + 3] = 255;
            }
            return new(_width, _height, pixels, false);
        }
    }

    private static int DivideRoundUp(int value, int factor) => (value + factor - 1) / factor;

    private sealed class JpegComponent(byte id, int horizontal, int vertical, int quantizer)
    {
        internal byte Id { get; } = id;
        internal int H { get; } = horizontal;
        internal int V { get; } = vertical;
        internal int QuantizerIndex { get; } = quantizer;
        internal int Width, Height, StrideBlocks, RowBlocks;
        internal int[] Bits { get; } = Enumerable.Repeat(-1, 64).ToArray();
        internal ushort[]? Quantizer;
        internal byte[]? Plane;
        internal short[]? Coefficients;

        internal void EnsurePlane() => Plane ??= GC.AllocateUninitializedArray<byte>(StrideBlocks * RowBlocks * 64);
        internal void EnsureCoefficients() => Coefficients ??= new short[StrideBlocks * RowBlocks * 64];
        internal Span<short> Block(int column, int row) => Coefficients.AsSpan((row * StrideBlocks + column) * 64, 64);
    }

    private sealed class JpegScanComponent(JpegComponent component, JpegHuffman? dc, JpegHuffman? ac)
    {
        internal JpegComponent Component { get; } = component;
        internal JpegHuffman? DcTable { get; } = dc;
        internal JpegHuffman? AcTable { get; } = ac;
        internal int Dc;
    }

    private sealed class JpegHuffman
    {
        private readonly int[] _limit = new int[16];
        private readonly int[] _base = new int[16];
        private readonly byte[] _values;

        internal JpegHuffman(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
        {
            _values = values.ToArray();
            int code = 0, offset = 0;
            for (int length = 0; length < _limit.Length; length++)
            {
                int count = counts[length];
                if (code + count >= 1 << (length + 1)) throw new InvalidDataException("JPEG Huffman 树超出编码空间。");
                _base[length] = offset - code;
                _limit[length] = count == 0 ? -1 : code + count - 1;
                code = (code + count) << 1;
                offset += count;
            }
        }

        internal int Symbol(ref JpegBits bits)
        {
            int code = 0;
            for (int length = 0; length < _limit.Length; length++)
            {
                code = (code << 1) | bits.ReadBit();
                if (code <= _limit[length]) return _values[code + _base[length]];
            }
            throw new InvalidDataException("JPEG 像素数据含未知 Huffman 编码。");
        }
    }

    private ref struct JpegBits(ReadOnlySpan<byte> bytes, int position)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _available, _value;
        internal int Position { get; private set; } = position;

        internal int ReadBit()
        {
            if (_available == 0)
            {
                if (Position >= _bytes.Length) throw new InvalidDataException("JPEG 像素数据被截断。");
                _value = _bytes[Position++];
                if (_value == 255)
                {
                    if (Position >= _bytes.Length || _bytes[Position++] != 0)
                        throw new InvalidDataException("JPEG 扫描在声明尺寸前结束。");
                }
                _available = 8;
            }
            return (_value >> --_available) & 1;
        }

        internal int Read(int count)
        {
            int result = 0;
            for (int bit = 0; bit < count; bit++) result = (result << 1) | ReadBit();
            return result;
        }

        internal int Signed(int count)
        {
            if (count == 0) return 0;
            int raw = Read(count);
            return raw >= 1 << (count - 1) ? raw : raw - ((1 << count) - 1);
        }

        internal void Restart(int index)
        {
            _available = 0;
            if (Position >= _bytes.Length || _bytes[Position++] != 255)
                throw new InvalidDataException("JPEG 缺少重启标记。");
            while (Position < _bytes.Length && _bytes[Position] == 255) Position++;
            if (Position >= _bytes.Length || _bytes[Position++] != 0xd0 + index)
                throw new InvalidDataException("JPEG 重启标记次序无效。");
        }
    }
}
