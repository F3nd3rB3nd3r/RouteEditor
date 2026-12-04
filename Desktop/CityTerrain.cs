using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Media3D;

namespace DsfRouteEditor;

using static PcChunks;

internal sealed class CityTerrain : IDisposable
{
    private readonly FileStream file;
    private readonly PcMeshes meshes;
    private readonly HashSet<ulong> groundMaterials;
    private readonly GroundPart[] parts;
    private readonly Dictionary<ulong, List<Point3D>> sampled = new();

    private sealed record GroundPart(ulong Model, Point3D Offset, Rect Bounds);

    internal CityTerrain(string path)
    {
        file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            var global = Require(file, new Chunk("root", 0, file.Length), "GEGR");
            groundMaterials = GroundMaterials(global);
            meshes = new PcMeshes(file, global);
            parts = ReadParts(global).ToArray();
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private HashSet<ulong> GroundMaterials(Chunk global)
    {
        var result = new HashSet<ulong>();
        foreach (var group in Children(file, Require(file, global, "MDXN")).Where(group => group.Tag == "DRSP"))
        foreach (var material in Children(file, group).Where(entry => entry.Tag == "MACO"))
        {
            var entries = Children(file, material);
            var name = entries.Find(entry => entry.Tag == "MATX");
            var header = entries.Find(entry => entry.Tag == "MAHE");
            if (name.Length == 0 || header.Length < 8) continue;
            var text = Encoding.ASCII.GetString(Read(file, name, 0, (int)Math.Min(name.Length, 1024)));
            if (text.Contains(@"Terrain\VertColourLowPolyTerrrain.matxml", StringComparison.OrdinalIgnoreCase))
                result.Add(BinaryPrimitives.ReadUInt64LittleEndian(Read(file, header, 0, 8)));
        }
        if (result.Count == 0) throw new InvalidDataException("This archive has no recognized terrain material.");
        return result;
    }

    private IEnumerable<GroundPart> ReadParts(Chunk global)
    {
        var placements = Require(file, Require(file, global, "NONR"), "GEBI");
        var header = Read(file, placements, 0, 0x24);
        int count = U16(header, 12), models = U16(header, 30);
        var instances = Read(file, placements, Word(header, 4), count * 20);
        var uids = Read(file, placements, Word(header, 32), models * 8);
        for (int i = 0; i < instances.Length; i += 20)
        {
            uint packedX = U32(instances, i + 4), packedZ = U32(instances, i + 12);
            uint rotation = U32(instances, i), scale = U32(instances, i + 16);
            int index = U16(instances, i + 10);
            // Stock global terrain pieces are translated, unscaled, and unrotated.
            if (((packedX >> 20) & 0x19) != 1 || (packedX & 0x80000000) == 0 ||
                rotation != 0xfffe7fff || scale != 0x55555554 || index >= models) continue;

            ulong uid = BinaryPrimitives.ReadUInt64LittleEndian(uids.AsSpan(index * 8));
            if (meshes.PlanBounds(uid) is not { } bounds) continue;
            var offset = new Point3D(((packedX & 0xfffff) - 0x5a000L) / 64.0, (U16(instances, i + 8) - 0x3200) / 128.0,
                ((packedZ & 0xfffff) - 0x5a000L) / 64.0);
            bounds.Offset(offset.X, offset.Z);
            bounds.Inflate(0.1, 0.1);
            yield return new GroundPart(uid, offset, bounds);
        }
    }

    internal double? HeightAt(Point world)
    {
        double? height = null;
        foreach (var part in parts)
        {
            if (!part.Bounds.Contains(world)) continue;
            if (!sampled.TryGetValue(part.Model, out var geometry))
            {
                geometry = meshes.ReadModel(part.Model, groundMaterials.Contains) ?? [];
                sampled.Add(part.Model, geometry);
            }

            var local = new Point(world.X - part.Offset.X, world.Y - part.Offset.Z);
            for (int i = 0; i < geometry.Count; i += 3)
            {
                if (TriangleHeight(local, geometry[i], geometry[i + 1], geometry[i + 2]) is not { } sample)
                    continue;
                sample += part.Offset.Y;
                if (height is null || sample > height) height = sample;
            }
        }
        return height;
    }

    private static double? TriangleHeight(Point p, Point3D a, Point3D b, Point3D c)
    {
        var offset = new Vector(p.X - a.X, p.Y - a.Z);
        var ab = new Vector(b.X - a.X, b.Z - a.Z);
        var ac = new Vector(c.X - a.X, c.Z - a.Z);
        double total = Vector.CrossProduct(ab, ac);
        if (Math.Abs(total) < 1e-8) return null;
        double u = Vector.CrossProduct(offset, ac) / total;
        double v = Vector.CrossProduct(ab, offset) / total;
        return u >= -1e-6 && v >= -1e-6 && u + v <= 1.000001
            ? a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y) : null;
    }

    private static int U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    public void Dispose() => file.Dispose();
}
