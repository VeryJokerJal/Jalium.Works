using System.Text;

namespace Jalium.Works.Engine;

internal static class OfficeEncryptionStorage
{
    private const string DataSpace = "StrongEncryptionDataSpace";
    private const string Transform = "StrongEncryptionTransform";
    private const string TransformId = "{FF9A3F03-56EF-4613-BDD5-5A41C1D07246}";
    private const string Storage = "\u0006DataSpaces/";

    internal static byte[] Write(byte[] encryptionInfo, byte[] package, CancellationToken token) =>
        CompoundFileWriter.Write(
        [
            new("EncryptionInfo", encryptionInfo),
            new("EncryptedPackage", package),
            new(Storage + "Version", Metadata(writer =>
            {
                Unicode(writer, "Microsoft.Container.DataSpaces");
                Versions(writer);
            })),
            new(Storage + "DataSpaceMap", Metadata(writer =>
            {
                writer.Write(8); // Header size
                writer.Write(1); // One entry
                writer.Write(12 + StringSize("EncryptedPackage") + StringSize(DataSpace));
                writer.Write(1); // One reference component
                writer.Write(0); // Stream reference
                Unicode(writer, "EncryptedPackage");
                Unicode(writer, DataSpace);
            })),
            new(Storage + "DataSpaceInfo/" + DataSpace, Metadata(writer =>
            {
                writer.Write(8);
                writer.Write(1);
                Unicode(writer, Transform);
            })),
            new(Storage + "TransformInfo/" + Transform + "/\u0006Primary", Metadata(writer =>
            {
                writer.Write(8 + StringSize(TransformId)); // TransformInfoHeader length
                writer.Write(1);
                Unicode(writer, TransformId);
                Unicode(writer, "Microsoft.Container.EncryptionTransform");
                Versions(writer);
                writer.Write(0); // Empty extensibility data
                writer.Write(0); // Agile EncryptionName
                writer.Write(0); // Ignored EncryptionBlockSize
                writer.Write(4); // Office Agile transform flags
            }))
        ], token);

    private static byte[] Metadata(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private static int StringSize(string value) => 4 + ((value.Length * 2 + 3) & ~3);

    private static void Unicode(BinaryWriter writer, string value)
    {
        writer.Write(value.Length * 2);
        writer.Write(Encoding.Unicode.GetBytes(value));
        if ((value.Length & 1) != 0) writer.Write((ushort)0);
    }

    private static void Versions(BinaryWriter writer)
    {
        for (int i = 0; i < 3; i++) writer.Write(1); // Version 1.0, two little-endian words
    }
}
