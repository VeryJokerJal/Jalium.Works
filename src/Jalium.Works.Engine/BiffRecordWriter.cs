using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal sealed class BiffRecordWriter : IDisposable
{
    private readonly MemoryStream _stream = new();
    private readonly MemoryStream _record = new(PayloadLimit);
    private readonly BinaryWriter _writer;

    internal BiffRecordWriter() => _writer = new(_record, Encoding.Unicode, leaveOpen: true);
    internal int Position => (int)_stream.Position;
    internal ReadOnlyMemory<byte> Bytes => _stream.GetBuffer().AsMemory(0, Position);

    internal void Record(ushort type, Action<BinaryWriter>? payload = null)
    {
        _record.SetLength(0);
        _record.Position = 0;
        payload?.Invoke(_writer);
        Record(type, _record.GetBuffer().AsSpan(0, (int)_record.Length));
    }

    internal void Record(ushort type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > PayloadLimit || Position + 4 + payload.Length > DocumentStore.MaximumFileBytes)
            throw Invalid("写入记录长度");
        Span<byte> header = stackalloc byte[4];
        WriteUInt16LittleEndian(header, type);
        WriteUInt16LittleEndian(header[2..], (ushort)payload.Length);
        _stream.Write(header);
        _stream.Write(payload);
    }

    internal void PatchPosition(int offset, int position) =>
        WriteInt32LittleEndian(_stream.GetBuffer().AsSpan(offset, 4), position);

    internal void Word(ushort type, int value) => Record(type, writer => writer.Write((ushort)value));

    internal void Begin(int substream) => Record(Bof, writer =>
    {
        writer.Write((ushort)0x0600);
        writer.Write((ushort)substream);
        writer.Write((ushort)0x0dbb);
        writer.Write((ushort)1997);
        writer.Write(0x00000041U);
        writer.Write(0x00000600U);
    });

    internal static void Characters(BinaryWriter writer, string text, bool wide)
    {
        foreach (char character in text)
        {
            if (wide) writer.Write((ushort)character);
            else writer.Write((byte)character);
        }
    }

    internal static void ShortString(BinaryWriter writer, string text)
    {
        bool wide = IsWide(text);
        writer.Write(checked((byte)text.Length));
        writer.Write(wide ? (byte)1 : (byte)0);
        Characters(writer, text, wide);
    }

    internal static bool IsWide(string text) => text.Any(character => character > 255);

    public void Dispose()
    {
        _writer.Dispose();
        _record.Dispose();
        _stream.Dispose();
    }
}
