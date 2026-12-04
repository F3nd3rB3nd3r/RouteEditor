using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DsfRouteEditor;

using static PcChunks;

// The PC world archive stores overhead BC1 textures by region. SCND provides
// their X/Z cell origins. Neighboring images share about 77.44 texels, so
// the 528 px images cover 600 m around cells that are spaced 512 m apart.
internal sealed class CityBackdrop : IDisposable
{
    private const int TextureSize = 528;
    private const int CellSize = 512;
    private const int TextureCoverage = 600;
    private const int Border = (TextureCoverage - CellSize) / 2;
    private const int CacheLimit = 48 * 1024 * 1024;
    private readonly FileStream archive;
    private readonly IReadOnlyList<Tile> tiles;
    private readonly Dictionary<(Tile Tile, int Size), LinkedListNode<CachedTile>> cache = new();
    private readonly LinkedList<CachedTile> cacheOrder = new();
    private long cacheBytes;

    private sealed record Tile(Rect Bounds, long Texture, int MipCount);
    private sealed record CachedTile((Tile Tile, int Size) Key, DrawingGroup Drawing);

    private CityBackdrop(FileStream archive, IReadOnlyList<Tile> tiles)
    {
        this.archive = archive;
        this.tiles = tiles;
    }

    internal int Count => tiles.Count;

    internal static CityBackdrop Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            var tiles = new List<Tile>();
            var seen = new HashSet<Point>();
            var root = new Chunk("root", 0, file.Length);
            foreach (var region in Children(file, root).Where(chunk => chunk.Tag == "GEIR"))
            {
                var parts = Children(file, region);
                var nonRender = parts.Find(chunk => chunk.Tag == "NONR");
                var models = parts.Find(chunk => chunk.Tag == "MDXN");
                if (nonRender.Length == 0 || models.Length == 0) continue;
                var scene = Children(file, nonRender).Find(chunk => chunk.Tag == "SCND");
                if (scene.Length < 32) continue;

                var coordinates = Read(file, scene.Offset + 20, 12);
                float size = BinaryPrimitives.ReadSingleLittleEndian(coordinates);
                float x = BinaryPrimitives.ReadSingleLittleEndian(coordinates.AsSpan(4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(coordinates.AsSpan(8));
                if (size != CellSize || !float.IsFinite(x) || !float.IsFinite(z)) continue;

                var texture = FindOverheadTexture(file, models, new Rect(x, z, size, size));
                if (texture is not null && seen.Add(new Point(x, z))) tiles.Add(texture);
            }
            if (tiles.Count == 0) throw new InvalidDataException("No overhead city tiles were found in this PC archive.");
            return new CityBackdrop(file, tiles);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static Tile? FindOverheadTexture(FileStream file, Chunk models, Rect bounds)
    {
        foreach (var group in Children(file, models).Where(chunk => chunk.Tag == "DRSP"))
        foreach (var texture in Children(file, group).Where(chunk => chunk.Tag == "TEXC"))
        {
            var data = Children(file, texture).Find(chunk => chunk.Tag == "DXTC");
            if (data.Length < 128) continue;
            var header = Read(file, data.Offset, 128);
            if (!header.AsSpan(0, 4).SequenceEqual("DDS "u8) || Word(header, 4) != 124 ||
                Word(header, 12) != TextureSize || Word(header, 16) != TextureSize ||
                !header.AsSpan(84, 4).SequenceEqual("DXT1"u8)) continue;

            int mipCount = Word(header, 28);
            if (mipCount is < 1 or > 10) continue;
            int bytesRequired = 128;
            for (int level = 0, size = TextureSize; level < mipCount; level++, size = Math.Max(1, size / 2))
                bytesRequired += CompressedSize(size);
            if (bytesRequired > data.Length) continue;
            return new Tile(bounds, data.Offset + 128, mipCount);
        }
        return null;
    }

    private static int CompressedSize(int size)
    {
        int blocks = (size + 3) / 4;
        return blocks * blocks * 8;
    }

    internal void Draw(DrawingContext dc, Rect viewport, double pixelsPerMeter)
    {
        double neededPixels = TextureCoverage * pixelsPerMeter;
        foreach (var tile in tiles)
            if (tile.Bounds.IntersectsWith(viewport)) dc.DrawDrawing(Drawing(tile, neededPixels));
    }

    private DrawingGroup Drawing(Tile tile, double neededPixels)
    {
        long offset = tile.Texture;
        int size = TextureSize;
        // Use the nearest authored mip. This avoids decoding the larger image merely to shrink it again.
        const double mipTransition = 1.4142135623730951;
        for (int level = 1; level < tile.MipCount && size / mipTransition >= neededPixels; level++)
        {
            offset += CompressedSize(size);
            size /= 2;
        }
        var key = (tile, size);
        if (cache.TryGetValue(key, out var cached))
        {
            cacheOrder.Remove(cached);
            cacheOrder.AddLast(cached);
            return cached.Value.Drawing;
        }

        int bytes = size * size * 4;
        while (cacheBytes + bytes > CacheLimit && cacheOrder.First is { } oldest)
        {
            cacheOrder.RemoveFirst();
            cache.Remove(oldest.Value.Key);
            int oldSize = oldest.Value.Key.Size;
            cacheBytes -= oldSize * oldSize * 4;
        }
        var pixels = DecodeBc1(Read(archive, offset, CompressedSize(size)), size);
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgr32, null, pixels, size * 4);
        var bounds = tile.Bounds;
        bounds.Inflate(Border, Border);
        var drawing = new DrawingGroup { ClipGeometry = new RectangleGeometry(tile.Bounds) };
        drawing.Children.Add(new ImageDrawing(bitmap, bounds));
        drawing.Freeze();
        cache.Add(key, cacheOrder.AddLast(new CachedTile(key, drawing)));
        cacheBytes += bytes;
        return drawing;
    }

    private static uint[] DecodeBc1(byte[] data, int size)
    {
        var pixels = new uint[size * size];
        Span<uint> palette = stackalloc uint[4];
        int offset = 0;
        for (int by = 0; by < size; by += 4)
        for (int bx = 0; bx < size; bx += 4)
        {
            int a = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
            int b = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 2));
            uint indices = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
            offset += 8;
            int ar = (a >> 11) * 255 / 31, ag = ((a >> 5) & 63) * 255 / 63;
            int br = (b >> 11) * 255 / 31, bg = ((b >> 5) & 63) * 255 / 63;
            palette[0] = Shade(ar, ag);
            palette[1] = Shade(br, bg);
            palette[2] = a > b ? Shade((2 * ar + br) / 3, (2 * ag + bg) / 3) : Shade((ar + br) / 2, (ag + bg) / 2);
            palette[3] = a > b ? Shade((ar + 2 * br) / 3, (ag + 2 * bg) / 3) : Shade(0, 0);
            for (int y = 0; y < 4 && by + y < size; y++)
            for (int x = 0; x < 4 && bx + x < size; x++)
                pixels[(by + y) * size + bx + x] = palette[(int)((indices >> (2 * (y * 4 + x))) & 3)];
        }
        return pixels;
    }

    private static uint Shade(int red, int green)
    {
        // The source is a baked lighting texture. Use a neutral palette behind route colors.
        int gray = 31 + (107 * Math.Min(red, green) + 18 * Math.Max(red, green)) / 255;
        return (uint)(((gray * 88 / 100 + 2) << 16) | ((gray * 96 / 100 + 4) << 8) | (gray + 12));
    }

    public void Dispose() => archive.Dispose();
}
