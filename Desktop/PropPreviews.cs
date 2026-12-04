using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace DsfRouteEditor;

using static PcChunks;

internal sealed record PropChoice(string Name, ulong Model);

internal sealed class PropPreviews : IDisposable
{
    private readonly string? path;
    private FileStream? file;
    private PcMeshes? meshes;
    private bool triedArchive;
    private readonly Dictionary<ulong, DrawingImage?> images = new();
    private readonly Dictionary<ulong, bool> availability = new();

    internal PropPreviews(string? path) => this.path = path;

    internal static IReadOnlyList<PropChoice> Choices { get; } = ReadNames();

    private static IReadOnlyList<PropChoice> ReadNames()
    {
        using var stream = typeof(PropPreviews).Assembly.GetManifestResourceStream("PropNames.txt")!;
        using var reader = new StreamReader(stream);
        var choices = new List<PropChoice>();
        while (reader.ReadLine() is { } line)
        {
            int split = line.IndexOf(' ');
            choices.Add(new PropChoice(line[..split], ulong.Parse(line[(split + 1)..], NumberStyles.HexNumber)));
        }
        return choices;
    }

    private void OpenArchive()
    {
        if (!triedArchive && path is not null)
        {
            triedArchive = true;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                meshes = new PcMeshes(file, Require(file, new Chunk("root", 0, file.Length), "GEGR"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                file?.Dispose();
            }
        }
    }

    private List<Point3D>? ReadMesh(ulong model)
    {
        OpenArchive();
        try { return meshes?.ReadModel(model); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException) { return null; }
    }

    internal bool ArchiveAvailable
    {
        get
        {
            OpenArchive();
            return meshes is not null;
        }
    }

    internal bool HasMesh(ulong model)
    {
        if (images.TryGetValue(model, out var image)) return image is not null;
        if (!availability.TryGetValue(model, out bool available))
            availability[model] = available = ReadMesh(model) is not null;
        return available;
    }

    internal DrawingImage? Image(ulong model)
    {
        if (images.TryGetValue(model, out var cached)) return cached;
        if (availability.TryGetValue(model, out bool available) && !available) return null;

        DrawingImage? image = null;
        try
        {
            if (ReadMesh(model) is { } triangles) image = Render(triangles);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException) { }
        images[model] = image;
        return image;
    }

    private static DrawingImage Render(List<Point3D> points)
    {
        const double width = 270, height = 190;
        static Point Project(Point3D p) => new(0.82 * p.X - 0.57 * p.Z, -0.85 * p.Y + 0.30 * p.X + 0.43 * p.Z);
        static double Depth(Point3D p) => 0.48 * p.X + 0.52 * p.Y + 0.70 * p.Z;
        var projected = points.Select(Project).ToArray();
        double minX = projected.Min(p => p.X), maxX = projected.Max(p => p.X);
        double minY = projected.Min(p => p.Y), maxY = projected.Max(p => p.Y);
        double scale = Math.Min((width - 34) / Math.Max(0.001, maxX - minX), (height - 34) / Math.Max(0.001, maxY - minY));
        Point Screen(Point p) => new(width / 2 + scale * (p.X - (minX + maxX) / 2),
            height / 2 + scale * (p.Y - (minY + maxY) / 2));

        var order = Enumerable.Range(0, points.Count / 3).Select(i => i * 3)
            .OrderBy(i => Depth(points[i]) + Depth(points[i + 1]) + Depth(points[i + 2]));
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(16, 29, 46)), null, new Rect(0, 0, width, height));
            var palette = Enumerable.Range(0, 32).Select(value =>
            {
                var brush = new SolidColorBrush(Color.FromRgb((byte)(70 + value * 4),
                    (byte)(100 + value * 4), (byte)(124 + value * 4)));
                brush.Freeze();
                return brush;
            }).ToArray();

            foreach (int i in order)
            {
                var normal = Vector3D.CrossProduct(points[i + 1] - points[i], points[i + 2] - points[i]);
                if (normal.LengthSquared < 0.0000001) continue;
                normal.Normalize();
                int shade = (int)Math.Clamp(12 + 19 * Math.Abs(Vector3D.DotProduct(normal, new Vector3D(0.24, 0.91, -0.33))), 0, 31);
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(Screen(projected[i]), true, true);
                    context.PolyLineTo([Screen(projected[i + 1]), Screen(projected[i + 2])], true, false);
                }
                geometry.Freeze();
                dc.DrawGeometry(palette[shade], null, geometry);
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    public void Dispose() => file?.Dispose();
}
