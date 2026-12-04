using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DsfRouteEditor;

internal sealed class MapRasterLayer
{
    private const int CellSize = 512;
    private const int Padding = 2;

    private sealed record Cell(Rect Bounds, BitmapSource Image);
    private readonly List<Cell> cells;

    private MapRasterLayer(List<Cell> cells) => this.cells = cells;

    internal static Task<T> BuildAsync<T>(Func<T> build, string name, CancellationToken cancellation)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // WPF's off-screen renderer needs an STA thread. Only frozen images are returned to the UI.
        var worker = new Thread(() =>
        {
            try { result.SetResult(build()); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                result.SetCanceled(cancellation);
            }
            catch (Exception exception) { result.SetException(exception); }
        }) { IsBackground = true, Name = name };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    internal static MapRasterLayer Build<T>(IReadOnlyList<T> items, Func<T, Rect> boundsOf,
        Action<DrawingContext, IReadOnlyList<T>, double> draw, double pixelsPerMeter, CancellationToken cancellation)
    {
        double border = Padding / pixelsPerMeter;
        int cellPixels = (int)(CellSize * pixelsPerMeter);
        var batches = new Dictionary<(int X, int Z), List<T>>();
        foreach (var item in items)
        {
            cancellation.ThrowIfCancellationRequested();
            Rect bounds = boundsOf(item);
            if (bounds.IsEmpty) continue;
            bounds.Inflate(border, border);
            int minX = (int)Math.Floor(bounds.Left / CellSize), maxX = (int)Math.Floor(bounds.Right / CellSize);
            int minZ = (int)Math.Floor(bounds.Top / CellSize), maxZ = (int)Math.Floor(bounds.Bottom / CellSize);
            for (int z = minZ; z <= maxZ; z++)
            for (int x = minX; x <= maxX; x++)
            {
                if (!batches.TryGetValue((x, z), out var batch))
                {
                    batch = [];
                    batches.Add((x, z), batch);
                }
                batch.Add(item);
            }
        }

        // Draw strokes past cell edges, then crop on an aligned pixel grid to keep paths continuous.
        var cells = new List<Cell>(batches.Count);
        foreach (var ((x, z), batch) in batches)
        {
            cancellation.ThrowIfCancellationRequested();
            var bounds = new Rect((double)x * CellSize, (double)z * CellSize, CellSize, CellSize);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushTransform(new MatrixTransform(pixelsPerMeter, 0, 0, pixelsPerMeter,
                    Padding - bounds.X * pixelsPerMeter, Padding - bounds.Y * pixelsPerMeter));
                draw(dc, batch, pixelsPerMeter);
                dc.Pop();
            }

            var target = new RenderTargetBitmap(cellPixels + Padding * 2, cellPixels + Padding * 2,
                96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            target.Freeze();
            var image = new CroppedBitmap(target, new Int32Rect(Padding, Padding, cellPixels, cellPixels));
            image.Freeze();
            cells.Add(new Cell(bounds, image));
        }
        return new MapRasterLayer(cells);
    }

    internal void Draw(DrawingContext dc, Rect viewport)
    {
        var drawing = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(drawing, BitmapScalingMode.HighQuality);
        using (var images = drawing.Open())
        {
            foreach (var cell in cells)
                if (cell.Bounds.IntersectsWith(viewport)) images.DrawImage(cell.Image, cell.Bounds);
        }
        dc.DrawDrawing(drawing);
    }

    internal static Brush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
