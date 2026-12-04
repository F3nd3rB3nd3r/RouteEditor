using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media.Media3D;

namespace DsfRouteEditor;

using static PcChunks;

internal sealed class PcMeshes
{
    private readonly FileStream file;
    private readonly Chunk model;
    private readonly byte[] parts;
    private readonly Dictionary<ulong, int> modelOffsets = new();
    private readonly Dictionary<ulong, Chunk> submodels;
    private readonly Dictionary<ulong, Chunk> vertices;
    private readonly Dictionary<ulong, Chunk> indices;

    internal PcMeshes(FileStream file, Chunk package)
    {
        this.file = file;
        model = Require(file, Require(file, package, "NONR"), "MODL");
        int partCount = Word(Read(file, model, 0, 4), 0);
        if (partCount < 1 || 16 + partCount * 96L > model.Length)
            throw new InvalidDataException("Invalid model table.");
        parts = Read(file, model, 16, partCount * 96);
        for (int i = 0; i < parts.Length; i += 96)
            modelOffsets.TryAdd(Uid(parts, i + 64), i);

        var groups = Children(file, Require(file, package, "MDXN")).Where(group => group.Tag == "DRSP");
        var resources = groups.SelectMany(group => Children(file, group)).ToArray();
        submodels = PartsByUid(resources, "SBMC", "SBBH");
        vertices = PartsByUid(resources, "VXCK", "VXHD");
        indices = PartsByUid(resources, "IXCK", "IXHD");
    }

    internal Rect? PlanBounds(ulong uid)
    {
        if (!modelOffsets.TryGetValue(uid, out int index)) return null;
        float Coord(int byteOffset) => BinaryPrimitives.ReadSingleLittleEndian(parts.AsSpan(index + byteOffset));
        double x = Coord(0), z = Coord(8);
        var bounds = Rect.Empty;
        for (int i = 0; i < 8; i++)
        {
            double px = x, pz = z;
            for (int bit = 0; bit < 3; bit++)
            {
                if ((i & (1 << bit)) == 0) continue;
                px += Coord(16 + bit * 16);
                pz += Coord(24 + bit * 16);
            }
            if (!double.IsFinite(px + pz)) return null;
            bounds.Union(new Point(px, pz));
        }
        return bounds;
    }

    internal List<Point3D>? ReadModel(ulong uid, Func<ulong, bool>? materialFilter = null)
    {
        if (!modelOffsets.TryGetValue(uid, out int index) || Word(parts, index + 72) < 1) return null;
        var lod = Read(file, model, Word(parts, index + 76), 16);
        int subCount = Word(lod, 4);
        if (subCount < 1 || subCount > 64) return null;
        var partUids = Read(file, model, Word(lod, 8), subCount * 8);
        var triangles = new List<Point3D>();
        for (int j = 0; j < subCount; j++)
        {
            var chunk = Get(submodels, Uid(partUids, 8 * j));
            var buffer = Read(file, Require(file, chunk, "SBBH"), 0, 64);
            if (materialFilter is not null && !materialFilter(Uid(buffer, 8))) continue;
            var vertex = Get(vertices, Uid(buffer, 16));
            var meshIndices = Get(indices, Uid(buffer, 48));
            int baseVertex = Word(buffer, 32), firstIndex = Word(buffer, 56), indexCount = Word(buffer, 60);
            ReadTriangles(vertex, meshIndices, baseVertex, firstIndex, indexCount, triangles);
        }
        return triangles.Count == 0 ? null : triangles;
    }

    private Dictionary<ulong, Chunk> PartsByUid(IEnumerable<Chunk> resources, string tag, string header) =>
        resources.Where(entry => entry.Tag == tag).ToDictionary(entry => Uid(Read(file, Require(file, entry, header), 0, 8), 0));

    private static Chunk Get(Dictionary<ulong, Chunk> resources, ulong key) =>
        resources.TryGetValue(key, out var chunk) ? chunk : throw new InvalidDataException("Missing mesh resource.");

    private static ulong Uid(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));

    private void ReadTriangles(Chunk vertex, Chunk index, int baseVertex, int firstIndex, int indexCount,
        List<Point3D> triangles)
    {
        if (baseVertex < 0 || firstIndex < 0 || indexCount < 3 || indexCount % 3 != 0 || indexCount > 300000)
            throw new InvalidDataException("Invalid mesh indices.");
        var vertexHeader = Read(file, Require(file, vertex, "VXHD"), 0, 16);
        int stride = Word(vertexHeader, 12);
        var layout = Read(file, Require(file, vertex, "VDCL"), 0, 16);
        int components = Word(layout, 8), type = Word(layout, 12);
        int coordSize = type == 9 ? 4 : 2;
        if (stride < components * coordSize || Word(layout, 4) != 0 ||
            (type is 1 or 8 ? components != 4 : type != 9 || components != 3))
            throw new InvalidDataException("Unsupported vertex layout.");

        var indexHeader = Read(file, Require(file, index, "IXHD"), 0, 16);
        if (Word(indexHeader, 12) != 2) throw new InvalidDataException("Unsupported index size.");
        var indexData = Read(file, Require(file, index, "IXDT"), 2L * firstIndex, indexCount * 2);
        var vertexData = Require(file, vertex, "VXDT");
        var usedVertices = new Dictionary<int, Point3D>();
        for (int i = 0; i < indexCount; i++)
        {
            int vertexIndex = BinaryPrimitives.ReadUInt16LittleEndian(indexData.AsSpan(i * 2));
            if (!usedVertices.TryGetValue(vertexIndex, out var point))
            {
                var position = Read(file, vertexData, (baseVertex + (long)vertexIndex) * stride, 3 * coordSize);
                double Coordinate(int component)
                {
                    var bytes = position.AsSpan(component * coordSize);
                    return type switch
                    {
                        1 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 64.0,
                        8 => (double)BinaryPrimitives.ReadHalfLittleEndian(bytes),
                        _ => BinaryPrimitives.ReadSingleLittleEndian(bytes)
                    };
                }
                point = new Point3D(Coordinate(0), Coordinate(1), Coordinate(2));
                if (!double.IsFinite(point.X + point.Y + point.Z)) throw new InvalidDataException("Invalid mesh vertex.");
                usedVertices.Add(vertexIndex, point);
            }
            triangles.Add(point);
        }
    }
}
