namespace Jalium.Works.Output;

internal static partial class RasterAssetDecoder
{
    private static void ReadSequentialBlock(scoped ref JpegBits bits, JpegScanComponent member, scoped Span<short> block)
    {
        block.Clear();
        block[0] = ReadJpegDc(ref bits, member, 0);
        for (int index = 1; index < 64;)
        {
            int symbol = member.AcTable!.Symbol(ref bits);
            int run = symbol >> 4, size = symbol & 15;
            if (size == 0)
            {
                if (run == 0) return;
                if (run != 15 || index + 16 > 64) throw new InvalidDataException("JPEG 顺序扫描有无效的零系数游程。");
                index += 16;
                continue;
            }
            index += run;
            if (size > 10 || index >= 64) throw new InvalidDataException("JPEG 顺序扫描的交流系数无效。");
            block[JpegZigZag[index++]] = (short)bits.Signed(size);
        }
    }

    private static short ReadJpegDc(scoped ref JpegBits bits, JpegScanComponent member, int low)
    {
        int size = member.DcTable!.Symbol(ref bits);
        if (size > 11) throw new InvalidDataException("JPEG 直流系数位数无效。");
        member.Dc += bits.Signed(size);
        if (member.Dc is < short.MinValue or > short.MaxValue) throw new InvalidDataException("JPEG 直流系数超出预算。");
        return JpegCoefficient(member.Dc << low);
    }

    private static void ReadProgressiveBlock(scoped ref JpegBits bits, JpegScanComponent member, scoped Span<short> block,
        int first, int last, int high, int low, ref int endOfBand)
    {
        if (first == 0)
        {
            if (high == 0) block[0] = ReadJpegDc(ref bits, member, low);
            else block[0] = unchecked((short)((ushort)block[0] | (bits.ReadBit() << low)));
            return;
        }
        if (high == 0)
            ReadInitialAc(ref bits, member.AcTable!, block, first, last, low, ref endOfBand);
        else
            RefineAc(ref bits, member.AcTable!, block, first, last, 1 << low, ref endOfBand);
    }

    private static void ReadInitialAc(scoped ref JpegBits bits, JpegHuffman table, scoped Span<short> block, int first, int last,
        int low, ref int endOfBand)
    {
        if (endOfBand > 0) { endOfBand--; return; }
        for (int index = first; index <= last;)
        {
            int symbol = table.Symbol(ref bits);
            int run = symbol >> 4, size = symbol & 15;
            if (size == 0)
            {
                if (run < 15)
                {
                    endOfBand = (1 << run) + bits.Read(run) - 1;
                    return;
                }
                index += 16;
                if (index > last + 1) throw new InvalidDataException("JPEG 渐进扫描有无效的零系数游程。");
                continue;
            }
            index += run;
            if (size > 10 || index > last) throw new InvalidDataException("JPEG 渐进扫描的交流系数无效。");
            block[JpegZigZag[index++]] = JpegCoefficient(bits.Signed(size) << low);
        }
    }

    private static void RefineAc(scoped ref JpegBits bits, JpegHuffman table, scoped Span<short> block, int first, int last,
        int bit, ref int endOfBand)
    {
        int index = first;
        if (endOfBand == 0)
        {
            while (index <= last)
            {
                int symbol = table.Symbol(ref bits);
                int run = symbol >> 4, size = symbol & 15;
                if (size > 1) throw new InvalidDataException("JPEG 逐次逼近的交流系数位数无效。");
                if (size == 0 && run < 15)
                {
                    endOfBand = (1 << run) + bits.Read(run);
                    break;
                }
                int added = size == 0 ? 0 : bits.ReadBit() == 1 ? bit : -bit;
                int zeros = size == 0 ? 16 : run;
                while (index <= last)
                {
                    int slot = JpegZigZag[index];
                    if (block[slot] != 0)
                    {
                        RefineCoefficient(ref bits, ref block[slot], bit);
                        index++;
                    }
                    else if (zeros != 0)
                    {
                        zeros--;
                        index++;
                        if (added == 0 && zeros == 0) break;
                    }
                    else break;
                }
                if (zeros != 0 || added != 0 && index > last)
                    throw new InvalidDataException("JPEG 逐次逼近的系数游程超出频段。");
                if (added != 0) block[JpegZigZag[index++]] = (short)added;
            }
        }
        if (endOfBand != 0)
        {
            for (; index <= last; index++)
            {
                int slot = JpegZigZag[index];
                if (block[slot] != 0) RefineCoefficient(ref bits, ref block[slot], bit);
            }
            endOfBand--;
        }
    }

    private static void RefineCoefficient(scoped ref JpegBits bits, ref short value, int bit)
    {
        if (bits.ReadBit() == 1 && (Math.Abs((int)value) & bit) == 0)
            value = JpegCoefficient(value + (value > 0 ? bit : -bit));
    }

    private static short JpegCoefficient(int value)
    {
        if (value is < short.MinValue or > short.MaxValue) throw new InvalidDataException("JPEG 系数超出解码预算。");
        return (short)value;
    }
}
