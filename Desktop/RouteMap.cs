using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DsfRouteEditor;

public sealed class RouteMap : FrameworkElement
{
    private const double MoveHandleRadius = 9;
    private const double RingRadius = 25;
    private static readonly Brush MapBackground = Fill("#111C2B");
    private static readonly Pen Grid = Stroke("#203145", 1);
    private static readonly Pen CoveredRoad = Stroke("#FFBB6D", 2.8);
    private static readonly Pen SelectedRoad = Stroke("#73D8CB", 3);
    private static readonly Pen SelectedOutline = Stroke("#F1F6FC", 1.6);
    private static readonly Pen TravelArrow = Stroke("#F1F6FC", 2);
    private static readonly Pen TravelHalo = Stroke("#111C2B", 5);
    private static readonly Pen GridHeadingPen = Stroke("#FFE19D", 2);
    private static readonly Brush CheckpointBrush = Fill("#80DCAA");
    private static readonly Brush ArrowBrush = Fill("#8AB6FF");
    private static readonly Brush ScriptedBrush = Fill("#FFC887");
    private static readonly Brush PropBrush = Fill("#DAAAF1");
    private static readonly Brush LabelBrush = Fill("#102034");

    private RoadCatalog catalog = RoadCatalog.Empty;
    private CityRoadLayer? cityRoads;
    private CancellationTokenSource? cityRoadOverviewWork;
    private CityBackdrop? backdrop;
    private TrafficLanes? lanes;
    private MapRasterLayer? trafficOverview;
    private bool preparingTrafficOverview;
    private readonly List<TrafficLanes.Tile> visibleTrafficTiles = [];

    internal void SetTrafficOverview(MapRasterLayer? value, bool preparing = false)
    {
        trafficOverview = value;
        preparingTrafficOverview = preparing;
        InvalidateVisual();
    }

    internal Func<Point, double?>? PlacementHeight { get; set; }
    internal void SetTrafficLanes(TrafficLanes? value)
    {
        lanes = value;
        visibleTrafficTiles.Clear();
        InvalidateVisual();
    }
    private bool backdropVisible;
    private RouteDocument route = new();
    private double scale = 1;
    private Point center;
    private Point dragOrigin;
    private Point dragCenter;
    private bool dragging;
    private bool snapCheckpointDrag;
    private GizmoDrag? gizmoDrag;

    private sealed record GizmoDrag(RouteEntry Original, RouteEntry Preview, bool Rotating);

    internal event Action<Point, double, bool>? MapClicked;
    internal event Action<RouteEntry, RouteEntry>? GizmoCommitted;

    internal void SetCheckpointDragSnap(bool enabled) => snapCheckpointDrag = enabled;

    internal event Action<string>? BackdropFailed;

    internal void SetBackdrop(CityBackdrop? value)
    {
        backdrop?.Dispose();
        backdrop = value;
        InvalidateVisual();
    }

    internal void ShowBackdrop(bool show)
    {
        backdropVisible = show;
        InvalidateVisual();
    }

    internal void SetCatalog(RoadCatalog value)
    {
        StopRoadOverview();
        catalog = value;
        cityRoads = new CityRoadLayer(value);
        PrepareRoadOverview(cityRoads);
        Fit(value.Bounds);
    }

    internal void StopRoadOverview()
    {
        cityRoadOverviewWork?.Cancel();
        cityRoadOverviewWork = null;
    }

    private async void PrepareRoadOverview(CityRoadLayer layer)
    {
        using var work = new CancellationTokenSource();
        cityRoadOverviewWork = work;
        CityRoadLayer.Overview? overview = null;
        try { overview = await layer.BuildOverviewAsync(work.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or
                                          System.Runtime.InteropServices.COMException or OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(cityRoadOverviewWork, work)) return;
                cityRoadOverviewWork = null;
                layer.CachedOverview = overview;
                InvalidateVisual();
            }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
    }

    private EntryKind activeKind;
    private int selected;
    private RoadPick? activePick;
    private Point? clickPoint;
    private bool? pickAgainst;

    internal void UpdateRoute(RouteDocument value, EntryKind kind, int index, RoadPick? pick, Point? position, bool? against)
    {
        route = value;
        activeKind = kind;
        selected = index;
        activePick = pick;
        clickPoint = position;
        pickAgainst = against;
        if (gizmoDrag is { } drag && !ReferenceEquals(GizmoEntry(), drag.Original))
        {
            FinishGizmo(commit: false);
            ReleaseMouseCapture();
        }
        InvalidateVisual();
    }

    private IReadOnlyList<GamePose> gridSlots = [];

    internal void UpdateGrid(IReadOnlyList<GamePose> slots)
    {
        gridSlots = slots;
        if (slots.Count == 0) { InvalidateVisual(); return; }
        Rect bounds = Rect.Empty;
        foreach (var slot in slots) bounds.Union(slot.Position.Plan);
        bounds.Inflate(14, 14);
        Fit(bounds);
    }

    private void DrawGrid(DrawingContext dc)
    {
        for (int i = 0; i < gridSlots.Count; i++)
        {
            var slot = gridSlots[i];
            var point = Screen(slot.Position.Plan);
            var forward = new Vector(Math.Sin(slot.Heading), Math.Cos(slot.Heading));
            var right = new Vector(-forward.Y, forward.X);
            var nose = forward * Math.Clamp(scale * 2.4, 5, 23);
            var side = right * Math.Clamp(scale * 1.15, 2.5, 12);
            var outline = new StreamGeometry();
            using (var context = outline.Open())
            {
                context.BeginFigure(point + nose + side, isFilled: true, isClosed: true);
                context.PolyLineTo([point + nose - side, point - nose - side, point - nose + side], true, false);
            }
            dc.DrawGeometry(LabelBrush, GridHeadingPen, outline);
            DrawChevron(dc, point + nose, forward, GridHeadingPen);
            DrawTravelEnd(dc, point - nose, (i + 1).ToString(CultureInfo.InvariantCulture));
        }
    }

    internal void FitCity() => Fit(catalog.Bounds);

    internal void FitRoute()
    {
        Rect bounds = Rect.Empty;
        foreach (var road in route.Entries<RouteRoad>(EntryKind.Roads))
            if (catalog.Get(road.Name) is { } path) bounds.Union(path.Bounds);
        foreach (var kind in new[] { EntryKind.Checkpoints, EntryKind.Arrows, EntryKind.Props, EntryKind.Scripted })
            foreach (var entry in route[kind])
                if (Position(entry) is { } point) bounds.Union(point.Plan);
        if (!bounds.IsEmpty) bounds.Inflate(35, 35);
        Fit(bounds.IsEmpty ? catalog.Bounds : bounds);
    }

    private void Fit(Rect bounds)
    {
        if (bounds.IsEmpty || RenderSize.Width < 1 || RenderSize.Height < 1) return;
        center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        scale = Math.Clamp(Math.Min((ActualWidth - 54) / Math.Max(1, bounds.Width),
            (ActualHeight - 54) / Math.Max(1, bounds.Height)), 0.025, 12);
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (sizeInfo.PreviousSize.Width < 1 || sizeInfo.PreviousSize.Height < 1) FitCity();
    }

    internal int EntryAt(Point world, double radius, EntryKind kind)
    {
        int result = -1;
        double distance = radius * radius;
        var entries = route[kind];
        for (int i = 0; i < entries.Count; i++)
        {
            if (Position(entries[i]) is not { } entry) continue;
            double candidate = (entry.Plan - world).LengthSquared;
            if (candidate > distance) continue;
            result = i;
            distance = candidate;
        }
        return result;
    }

    private static WorldPoint? Position(RouteEntry entry) => entry switch
    {
        Checkpoint checkpoint => checkpoint.Position, RouteArrow arrow => arrow.Position,
        MatrixPlacement placement => placement.Position, _ => null
    };

    internal void Zoom(double factor) => Zoom(factor, new Point(ActualWidth / 2, ActualHeight / 2));

    private void Zoom(double factor, Point anchor)
    {
        var world = World(anchor);
        scale = Math.Clamp(scale * factor, 0.025, 12);
        center += world - World(anchor);
        InvalidateVisual();
    }

    private Point World(Point screen) => center + new Vector(
        (screen.X - ActualWidth / 2) / scale, (screen.Y - ActualHeight / 2) / scale);

    private Point Screen(Point world) => new(ActualWidth / 2 + (world.X - center.X) * scale,
        ActualHeight / 2 + (world.Y - center.Y) * scale);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (gizmoDrag is null) Zoom(Math.Pow(1.2, e.Delta / 120.0), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        dragOrigin = e.GetPosition(this);
        dragCenter = center;
        dragging = false;
        Focus();
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) BeginGizmo(dragOrigin);
        if (!CaptureMouse()) FinishGizmo(commit: false);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(this) - dragOrigin;
        if (!dragging && delta.Length < 3) return;
        dragging = true;
        if (gizmoDrag is not null)
        {
            MoveGizmo(e.GetPosition(this));
            return;
        }
        Cursor = Cursors.ScrollAll;
        center = dragCenter - delta / scale;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        bool hadGizmo = gizmoDrag is not null;
        if (hadGizmo && dragging) MoveGizmo(e.GetPosition(this));
        FinishGizmo(commit: hadGizmo && dragging);
        ReleaseMouseCapture();
        if (!hadGizmo && !dragging) MapClicked?.Invoke(World(e.GetPosition(this)), 9 / scale,
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        FinishGizmo(commit: false);
        Cursor = Cursors.Cross;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && gizmoDrag is not null)
        {
            FinishGizmo(commit: false);
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private RouteEntry? GizmoEntry() =>
        activeKind != EntryKind.Roads && selected >= 0 && selected < route[activeKind].Count
            ? route[activeKind][selected] : null;

    private static double? GizmoHeading(RouteEntry entry) => entry switch
    {
        RouteArrow arrow => arrow.Heading,
        MatrixPlacement placement => placement.Heading,
        _ => null
    };

    private bool BeginGizmo(Point pointer)
    {
        var entry = GizmoEntry();
        if (entry is null || Position(entry) is not { } position) return false;
        double radius = (pointer - Screen(position.Plan)).Length;
        bool rotate = GizmoHeading(entry).HasValue && Math.Abs(radius - RingRadius) <= 5;
        if (!rotate && radius > MoveHandleRadius) return false;
        dragOrigin = pointer;
        gizmoDrag = new GizmoDrag(entry, entry, rotate);
        Cursor = rotate ? Cursors.Hand : Cursors.SizeAll;
        return true;
    }

    private void MoveGizmo(Point pointer)
    {
        if (gizmoDrag is not { } drag || Position(drag.Original) is not { } origin) return;
        RouteEntry next;
        if (drag.Rotating)
        {
            var pivot = Screen(origin.Plan);
            var from = dragOrigin - pivot;
            var to = pointer - pivot;
            if (to.LengthSquared < 4) return;
            double change = Math.Atan2(to.X, to.Y) - Math.Atan2(from.X, from.Y);
            change = WrapAngle(change);
            next = drag.Original switch
            {
                RouteArrow arrow => arrow with { Heading = WrapAngle(arrow.Heading + change) },
                MatrixPlacement placement => placement.WithPose(origin, change),
                _ => drag.Original
            };
        }
        else
        {
            Point plan = origin.Plan + (pointer - dragOrigin) / scale;
            double elevation = origin.Y;
            if (drag.Original is MatrixPlacement && PlacementHeight is { } calculate)
            {
                if (calculate(plan) is not { } sample) return;
                elevation = sample;
            }
            var position = new WorldPoint(plan.X, elevation, plan.Y);
            if (drag.Original is Checkpoint checkpoint)
            {
                if (snapCheckpointDrag)
                {
                    var previous = ((Checkpoint)drag.Preview).Position;
                    // Elevation helps choose the same deck where roads cross in plan view.
                    var pick = catalog.Pick(plan, Math.Clamp(15 / scale, 2, 28))
                        .MinBy(candidate => candidate.DistanceSquared + Math.Pow(candidate.Position.Y - previous.Y, 2));
                    if (pick is null) return;
                    next = checkpoint with { Position = pick.Position, RoadName = pick.Road.Name };
                }
                else next = checkpoint with { Position = position, RoadName = "" };
            }
            else next = drag.Original switch
            {
                RouteArrow arrow => arrow with { Position = position },
                MatrixPlacement placement => placement.WithPose(position, 0),
                _ => drag.Original
            };
        }

        if (next == drag.Preview) return;
        gizmoDrag = drag with { Preview = next };
        InvalidateVisual();
    }

    private static double WrapAngle(double angle) => Math.Atan2(Math.Sin(angle), Math.Cos(angle));

    private void FinishGizmo(bool commit)
    {
        if (gizmoDrag is not { } drag) return;
        gizmoDrag = null;
        Cursor = Cursors.Cross;
        InvalidateVisual();
        if (commit && drag.Original != drag.Preview) GizmoCommitted?.Invoke(drag.Original, drag.Preview);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var screen = new Rect(RenderSize);
        dc.DrawRectangle(MapBackground, null, screen);
        if (catalog.Bounds.IsEmpty || screen.Width < 1 || screen.Height < 1) return;
        dc.PushClip(new RectangleGeometry(screen));
        var viewport = new Rect(World(screen.TopLeft), World(screen.BottomRight));
        var cityTransform = new MatrixTransform(scale, 0, 0, scale,
            screen.Width / 2 - center.X * scale, screen.Height / 2 - center.Y * scale);
        if (backdropVisible && backdrop is not null)
        {
            dc.PushTransform(cityTransform);
            try { backdrop.Draw(dc, viewport, scale * VisualTreeHelper.GetDpi(this).DpiScaleX); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                backdrop.Dispose();
                backdrop = null;
                backdropVisible = false;
                Dispatcher.BeginInvoke(() => BackdropFailed?.Invoke(exception.Message));
            }
            finally { dc.Pop(); }
            if (backdrop is null) dc.DrawRectangle(MapBackground, null, screen);
        }
        if (!backdropVisible || backdrop is null)
        {
            double step = scale < 0.16 ? 1000 : scale < 0.5 ? 500 : scale < 1.5 ? 100 : 50;
            for (double x = Math.Ceiling(viewport.Left / step) * step; x < viewport.Right; x += step)
                dc.DrawLine(Grid, Screen(new Point(x, viewport.Top)), Screen(new Point(x, viewport.Bottom)));
            for (double z = Math.Ceiling(viewport.Top / step) * step; z < viewport.Bottom; z += step)
                dc.DrawLine(Grid, Screen(new Point(viewport.Left, z)), Screen(new Point(viewport.Right, z)));
        }

        dc.PushTransform(cityTransform);
        cityRoads?.Draw(dc, viewport, scale, backdropVisible && backdrop is not null);
        if (lanes is { } traffic && scale >= 0.26)
            DrawTraffic(dc, viewport, traffic);
        dc.Pop();

        foreach (var entry in route.Entries<RouteRoad>(EntryKind.Roads))
        {
            if (catalog.Get(entry.Name) is not { } road || !road.Bounds.IntersectsWith(viewport)) continue;
            DrawPath(dc, road, CoveredRoad);
            DrawDirection(dc, road, entry.Against, CoveredRoad);
        }
        if (activeKind == EntryKind.Roads && selected >= 0 && selected < route[EntryKind.Roads].Count)
        {
            var entry = (RouteRoad)route[EntryKind.Roads][selected];
            if (catalog.Get(entry.Name) is { } road)
            {
                DrawPath(dc, road, SelectedRoad);
                DrawDirection(dc, road, entry.Against, SelectedRoad);
                if (activePick is null) DrawTravelEnds(dc, road, entry.Against);
            }
        }
        if (activePick is { } pick)
        {
            DrawPath(dc, pick.Road, SelectedRoad);
            var position = Screen(pick.Position.Plan);
            if (pickAgainst is { } against)
            {
                var heading = pick.Heading + (against ? Math.PI : 0);
                var direction = new Vector(Math.Sin(heading), Math.Cos(heading));
                DrawTravelArrow(dc, position, direction, TravelHalo);
                DrawTravelArrow(dc, position, direction, TravelArrow);
                DrawTravelEnds(dc, pick.Road, against);
            }
            else dc.DrawEllipse(MapBackground, SelectedRoad, position, 4, 4);
        }

        if (activePick is null && clickPoint is { } exact)
        {
            var point = Screen(exact);
            dc.DrawLine(SelectedRoad, point - new Vector(5, 0), point + new Vector(5, 0));
            dc.DrawLine(SelectedRoad, point - new Vector(0, 5), point + new Vector(0, 5));
        }

        DrawMarkers(dc, EntryKind.Checkpoints, CheckpointBrush);
        DrawMarkers(dc, EntryKind.Arrows, ArrowBrush);
        DrawMarkers(dc, EntryKind.Props, PropBrush);
        DrawMarkers(dc, EntryKind.Scripted, ScriptedBrush);
        DrawGrid(dc);
        if ((gizmoDrag?.Preview ?? GizmoEntry()) is { } gizmo) DrawGizmo(dc, gizmo);
        dc.Pop();
    }

    private void DrawTraffic(DrawingContext dc, Rect viewport, TrafficLanes traffic)
    {
        // A wide window can cover a district even when zoomed in far enough to read lane markings.
        bool wideView = scale < 0.7 || (viewport.Width * viewport.Height >= 2_000_000 && scale < 1.25);
        if (wideView)
        {
            if (trafficOverview is { } overview)
            {
                overview.Draw(dc, viewport);
                return;
            }
            if (preparingTrafficOverview) return;
        }

        // Leave room for the strokes and antialiasing at the edge of the viewport.
        viewport.Inflate(2 / scale, 2 / scale);
        foreach (var tile in traffic.Tiles)
            if (tile.Bounds.IntersectsWith(viewport)) visibleTrafficTiles.Add(tile);

        TrafficOverview.DrawGeometry(dc, visibleTrafficTiles, scale);
        visibleTrafficTiles.Clear();
    }

    private void DrawPath(DrawingContext dc, CityRoad road, Pen pen)
    {
        var points = road.Points;
        for (int i = 1; i < points.Length; i++)
            dc.DrawLine(pen, Screen(points[i - 1].Plan), Screen(points[i].Plan));
    }

    private void DrawDirection(DrawingContext dc, CityRoad road, bool against, Pen pen)
    {
        int middle = road.Points.Length / 2;
        Point from = Screen(road.Points[middle - 1].Plan);
        Point to = Screen(road.Points[middle].Plan);
        var direction = to - from;
        if (direction.Length < 4) return;
        if (against) direction = -direction;
        direction.Normalize();
        DrawChevron(dc, from + (to - from) / 2, direction, pen);
    }

    private static void DrawTravelArrow(DrawingContext dc, Point point, Vector direction, Pen pen)
    {
        var tip = point + direction * 11;
        dc.DrawLine(pen, point - direction * 11, tip);
        DrawChevron(dc, tip, direction, pen);
    }

    private void DrawTravelEnds(DrawingContext dc, CityRoad road, bool against)
    {
        var start = Screen(road.Entry(against: false).Plan);
        var end = Screen(road.Exit(against: false).Plan);
        if ((start - end).Length < 56) return;
        DrawTravelEnd(dc, start, against ? "A / OUT" : "A / IN");
        DrawTravelEnd(dc, end, against ? "B / IN" : "B / OUT");
    }

    private void DrawTravelEnd(DrawingContext dc, Point point, string label)
    {
        dc.DrawEllipse(MapBackground, SelectedRoad, point, 3.5, 3.5);
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI Semibold"), 10, TravelArrow.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var labelPosition = point + new Vector(7, -text.Height / 2);
        dc.DrawRoundedRectangle(LabelBrush, null,
            new Rect(labelPosition - new Vector(2, 1), new Size(text.Width + 4, text.Height + 2)), 2, 2);
        dc.DrawText(text, labelPosition);
    }

    private static void DrawChevron(DrawingContext dc, Point point, Vector direction, Pen pen)
    {
        var back = point - direction * 7;
        var across = new Vector(-direction.Y, direction.X) * 4.5;
        dc.DrawLine(pen, back + across, point);
        dc.DrawLine(pen, back - across, point);
    }

    private void DrawMarkers(DrawingContext dc, EntryKind kind, Brush brush)
    {
        var entries = route[kind];
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = activeKind == kind && i == selected ? gizmoDrag?.Preview ?? entries[i] : entries[i];
            if (Position(entry) is not { } world) continue;
            var point = Screen(world.Plan);
            if (point.X < -10 || point.Y < -10 || point.X > ActualWidth + 10 || point.Y > ActualHeight + 10)
                continue;
            var outline = activeKind == kind && i == selected ? SelectedOutline : null;
            if (entry is RouteArrow arrow)
            {
                double heading = arrow.Heading;
                var direction = new Vector(Math.Sin(heading), Math.Cos(heading));
                dc.DrawEllipse(LabelBrush, outline, point, 7, 7);
                DrawChevron(dc, point + direction * 4, direction,
                    ArrowPen);
            }
            else if (entry is Checkpoint checkpoint && (route.IsStartingGrid || outline is not null))
            {
                var direction = new Vector(Math.Sin(checkpoint.Heading), Math.Cos(checkpoint.Heading));
                var marker = point + 13 * direction;
                DrawTravelArrow(dc, marker, direction, TravelHalo);
                DrawTravelArrow(dc, marker, direction, route.IsStartingGrid ? GridHeadingPen : TravelArrow);
                dc.DrawEllipse(brush, outline, point, 4.5, 4.5);
            }
            else if (entry is ScriptedVehicle)
            {
                var heading = ((ScriptedVehicle)entry).Heading;
                dc.PushTransform(new RotateTransform(-heading * 180 / Math.PI, point.X, point.Y));
                dc.DrawRoundedRectangle(brush, outline, new Rect(point.X - 3.5, point.Y - 6, 7, 12), 2, 2);
                dc.Pop();
            }
            else if (entry is MatrixPlacement)
                dc.DrawRoundedRectangle(brush, outline, new Rect(point.X - 4, point.Y - 4, 8, 8), 1, 1);
            else
                dc.DrawEllipse(brush, outline, point, 4.5, 4.5);
        }
    }

    private void DrawGizmo(DrawingContext dc, RouteEntry entry)
    {
        if (Position(entry) is not { } position) return;
        Point point = Screen(position.Plan);
        if (GizmoHeading(entry) is { } heading)
        {
            dc.DrawEllipse(null, TravelHalo, point, RingRadius, RingRadius);
            dc.DrawEllipse(null, TravelArrow, point, RingRadius, RingRadius);
            var knob = point + new Vector(Math.Sin(heading), Math.Cos(heading)) * RingRadius;
            Brush color = entry switch { RouteArrow => ArrowBrush, RouteProp => PropBrush, _ => ScriptedBrush };
            dc.DrawEllipse(color, TravelHalo, knob, 5, 5);
        }

        dc.DrawEllipse(LabelBrush, TravelArrow, point, MoveHandleRadius - 2, MoveHandleRadius - 2);
        dc.DrawLine(TravelArrow, point - new Vector(4, 0), point + new Vector(4, 0));
        dc.DrawLine(TravelArrow, point - new Vector(0, 4), point + new Vector(0, 4));
    }

    private static readonly Pen ArrowPen = Stroke("#8AB6FF", 2);

    private static Brush Fill(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Pen Stroke(string color, double width)
    {
        var pen = new Pen(Fill(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }
}
