using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace DsfRouteEditor;

using static PcChunks;

internal sealed record ArrowModel(int Id, string Name, int Count, bool Horizontal = false)
{
    internal static IReadOnlyList<ArrowModel> Models { get; } =
    [
        new(78, "Short \u00b7 3 arrows", 3),
        new(169, "Short \u00b7 horizontal", 3, true),
        new(219, "Long \u00b7 6 arrows", 6),
        new(220, "Very long \u00b7 9 arrows", 9)
    ];

    internal static string Label(int id) =>
        Models.FirstOrDefault(model => model.Id == id) is { } model ? $"{model.Name} ({id})" : $"Model {id}";
}

public sealed record ArrowChoice(int Id, string Name, DrawingImage Preview);

internal static class ArrowPreviews
{
    // Match the same projection and scale for all four models.
    private const double Width = 120;
    private const double Height = 27;
    private static readonly Brush Gold = Solid(Color.FromRgb(255, 202, 102));
    private static readonly Brush Background = Solid(Color.FromRgb(22, 38, 58));

    internal static IReadOnlyList<ArrowChoice> Load(string? path)
    {
        Dictionary<int, Geometry> models = [];
        if (path is not null)
        {
            try { models = ReadModels(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }
        return ArrowModel.Models.Select(model => new ArrowChoice(model.Id, model.Name,
            Thumbnail(models.GetValueOrDefault(model.Id) ?? Schematic(model)))).ToArray();
    }

    private static DrawingImage Thumbnail(Geometry geometry)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRoundedRectangle(Background, null, new Rect(0, 0, Width, Height), 4, 4);
            dc.DrawGeometry(Gold, null, geometry);
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static Geometry Schematic(ArrowModel model)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var dc = geometry.Open())
        {
            for (int i = 0; i < model.Count; i++)
            {
                double x = Width / 2 + (i - (model.Count - 1) / 2.0) * 11;
                double y = model.Horizontal ? Height / 2 - i * 2 + 2 : Height / 2;
                dc.BeginFigure(new Point(x - 4, y - 6), true, true);
                dc.PolyLineTo([
                    new Point(x - 1, y - 6), new Point(x + 5, y), new Point(x - 1, y + 6),
                    new Point(x - 4, y + 6), new Point(x + 2, y)
                ], true, false);
            }
        }
        return geometry;
    }

    private static Dictionary<int, Geometry> ReadModels(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var package = Require(file, new Chunk("root", 0, file.Length), "PCKG");
        var nonRender = Require(file, package, "NONR");
        var registry = Require(file, nonRender, "NCGT");
        int count = Word(Read(file, registry, 0, 4), 0);
        if (count < 1 || 12 + count * 10L > registry.Length)
            throw new InvalidDataException("Invalid PC gadget table.");
        var ids = Read(file, registry, 12, count * 2);
        var uids = Read(file, registry, 12 + count * 2, count * 8);
        var wanted = ArrowModel.Models.Select(model => model.Id).ToHashSet();
        var modelIds = new Dictionary<ulong, int>();
        for (int i = 0; i < count; i++)
        {
            int id = BinaryPrimitives.ReadUInt16LittleEndian(ids.AsSpan(i * 2));
            if (wanted.Contains(id)) modelIds[Uid(uids, i * 8)] = id;
        }

        var library = new PcMeshes(file, package);
        var result = new Dictionary<int, Geometry>();
        foreach (var (uid, id) in modelIds)
            if (library.ReadModel(uid) is { } triangles)
                result[id] = Project(triangles.Select(p => new Point(p.X, -0.85 * p.Y + 0.53 * p.Z)).ToList());
        return result;
    }

    private static ulong Uid(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));

    private static Geometry Project(List<Point> points)
    {
        double centerX = (points.Min(p => p.X) + points.Max(p => p.X)) / 2;
        double centerY = (points.Min(p => p.Y) + points.Max(p => p.Y)) / 2;
        Point Screen(Point p) => new(Width / 2 + (p.X - centerX) * 4.1, Height / 2 + (p.Y - centerY) * 4.1);

        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var dc = geometry.Open())
        {
            for (int i = 0; i < points.Count; i += 3)
            {
                var a = Screen(points[i]);
                var b = Screen(points[i + 1]);
                var c = Screen(points[i + 2]);
                if (Vector.CrossProduct(b - a, c - a) < 0) (b, c) = (c, b);
                dc.BeginFigure(a, true, true);
                dc.PolyLineTo([b, c], true, false);
            }
        }
        return geometry;
    }

    private static Brush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
