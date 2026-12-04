using System.Windows;
using System.Windows.Media;

namespace DsfRouteEditor;

internal sealed class CityRoadLayer
{
    private static readonly Brush BaseRoad = MapRasterLayer.Brush("#496078");
    private static readonly Brush BackdropRoad = MapRasterLayer.Brush("#79ABCA");
    private static readonly Brush BackdropRoadOutline = MapRasterLayer.Brush("#1D3042");

    private sealed record Tile(Rect Bounds, StreamGeometry Geometry);
    internal sealed record Overview(MapRasterLayer City, MapRasterLayer CityOnBackdrop,
        MapRasterLayer District, MapRasterLayer DistrictOnBackdrop);

    private readonly List<Tile> tiles;
    private readonly List<Tile> visible = [];
    internal Overview? CachedOverview { get; set; }

    internal CityRoadLayer(RoadCatalog catalog)
    {
        const double tileSize = 256;
        tiles = [];
        foreach (var group in catalog.Roads.GroupBy(road =>
            (Math.Floor((road.Bounds.X + road.Bounds.Width / 2) / tileSize),
             Math.Floor((road.Bounds.Y + road.Bounds.Height / 2) / tileSize))))
        {
            var geometry = new StreamGeometry();
            Rect bounds = Rect.Empty;
            using (var context = geometry.Open())
            {
                foreach (var road in group)
                {
                    bounds.Union(road.Bounds);
                    context.BeginFigure(road.Points[0].Plan, isFilled: false, isClosed: false);
                    context.PolyLineTo(road.Points.Skip(1).Select(point => point.Plan).ToArray(),
                        isStroked: true, isSmoothJoin: true);
                }
            }
            geometry.Freeze();
            tiles.Add(new Tile(bounds, geometry));
        }
    }

    internal Task<Overview> BuildOverviewAsync(CancellationToken cancellation) =>
        MapRasterLayer.BuildAsync(() =>
        {
            MapRasterLayer Build(double density, bool onBackdrop) =>
                MapRasterLayer.Build(tiles, tile => tile.Bounds,
                    (dc, batch, scale) => DrawGeometry(dc, batch, scale, onBackdrop), density, cancellation);

            return new Overview(Build(0.09375, false), Build(0.09375, true),
                Build(0.3125, false), Build(0.3125, true));
        }, "City road overview", cancellation);

    internal void Draw(DrawingContext dc, Rect viewport, double scale, bool onBackdrop)
    {
        if (CachedOverview is { } overview && scale < 0.43)
        {
            var layer = scale < 0.17
                ? (onBackdrop ? overview.CityOnBackdrop : overview.City)
                : (onBackdrop ? overview.DistrictOnBackdrop : overview.District);
            layer.Draw(dc, viewport);
            return;
        }

        viewport.Inflate(2.5 / scale, 2.5 / scale);
        foreach (var tile in tiles)
            if (tile.Bounds.IntersectsWith(viewport)) visible.Add(tile);
        DrawGeometry(dc, visible, scale, onBackdrop);
        visible.Clear();
    }

    private static void DrawGeometry(DrawingContext dc, IReadOnlyList<Tile> tiles, double scale, bool onBackdrop)
    {
        if (onBackdrop)
        {
            var outline = new Pen(BackdropRoadOutline, 2.5 / scale);
            foreach (var tile in tiles) dc.DrawGeometry(null, outline, tile.Geometry);
        }
        var road = new Pen(onBackdrop ? BackdropRoad : BaseRoad, 1.15 / scale);
        foreach (var tile in tiles) dc.DrawGeometry(null, road, tile.Geometry);
    }
}
