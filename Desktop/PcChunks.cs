using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace DsfRouteEditor;

internal static class PcChunks
{
    internal readonly record struct Chunk(string Tag, long Offset, long Length);

    internal static Chunk Require(FileStream file, Chunk parent, string tag)
    {
        var entry = Children(file, parent).Find(chunk => chunk.Tag == tag);
        return entry.Length != 0 ? entry : throw new InvalidDataException($"Missing {tag} chunk.");
    }

    internal static List<Chunk> Children(FileStream file, Chunk parent)
    {
        if (parent.Length < 16) throw new InvalidDataException("Incomplete archive chunk.");
        var header = Read(file, parent.Offset, 16);
        if (!header.AsSpan(0, 4).SequenceEqual("CHNK"u8))
            throw new InvalidDataException("Invalid archive chunk header.");
        int count = Word(header, 8);
        if (count < 0 || count > ushort.MaxValue || 16 + 16L * count > parent.Length)
            throw new InvalidDataException("Invalid archive directory.");

        var data = Read(file, parent.Offset + 16, 16 * count);
        var entries = new List<Chunk>(count);
        for (int i = 0; i < data.Length; i += 16)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 4));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 12));
            if (offset > parent.Length || length > parent.Length - offset)
                throw new InvalidDataException("Archive entry is outside its container.");
            entries.Add(new Chunk(Encoding.ASCII.GetString(data, i, 4), parent.Offset + offset, length));
        }
        return entries;
    }

    internal static byte[] Read(FileStream file, Chunk chunk, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > chunk.Length || count > chunk.Length - offset)
            throw new InvalidDataException($"Invalid range in {chunk.Tag}.");
        return Read(file, chunk.Offset + offset, count);
    }

    internal static int Word(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));

    internal static byte[] Read(FileStream file, long offset, int count)
    {
        var result = new byte[count];
        file.Position = offset;
        file.ReadExactly(result);
        return result;
    }
}
