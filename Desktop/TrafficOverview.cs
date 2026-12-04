using System.Windows.Media;

namespace DsfRouteEditor;

internal static class TrafficOverview
{
    private static readonly Brush WithLaneBrush = MapRasterLayer.Brush("#8040D9C3");
    private static readonly Brush AgainstLaneBrush = MapRasterLayer.Brush("#809879EE");
    private static readonly Brush JunctionPathBrush = MapRasterLayer.Brush("#E6F3C583");
    private static readonly Brush LaneCenterBrush = MapRasterLayer.Brush("#BFEEF5FF");

    internal static Task<MapRasterLayer> BuildAsync(TrafficLanes traffic, CancellationToken cancellation) =>
        MapRasterLayer.BuildAsync(() => MapRasterLayer.Build(traffic.Tiles, tile => tile.Bounds, DrawGeometry, 0.5, cancellation),
            "Traffic overview", cancellation);

    internal static void DrawGeometry(DrawingContext dc, IReadOnlyList<TrafficLanes.Tile> visible, double scale)
    {
        var centerPen = new Pen(LaneCenterBrush, 0.8 / scale);
        var junctionPen = new Pen(JunctionPathBrush, 1.15 / scale);
        foreach (var tile in visible) dc.DrawGeometry(WithLaneBrush, null, tile.With);
        foreach (var tile in visible) dc.DrawGeometry(AgainstLaneBrush, null, tile.Against);
        foreach (var tile in visible) dc.DrawGeometry(null, centerPen, tile.Centers);
        foreach (var tile in visible) dc.DrawGeometry(null, junctionPen, tile.Junctions);
    }
}
