using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace DsfRouteEditor;

using static PcChunks;

internal sealed record TrafficLanes(IReadOnlyList<TrafficLanes.Tile> Tiles, int Bands, int JunctionPaths)
{
    internal sealed record Tile(Rect Bounds, Geometry With, Geometry Against, Geometry Centers, Geometry Junctions);

    private sealed class TileBuilder
    {
        internal readonly List<(SplineFrame[] Curve, Lane[] Start, Lane[] End)> Splines = [];
        internal readonly List<(Point Start, Point Control, Point Next, Point End)> Turns = [];

        internal Tile Build(ref int bands)
        {
            var with = new StreamGeometry { FillRule = FillRule.Nonzero };
            var against = new StreamGeometry { FillRule = FillRule.Nonzero };
            var centers = new StreamGeometry();
            using (var withDraw = with.Open())
            using (var againstDraw = against.Open())
            using (var centerDraw = centers.Open())
            {
                foreach (var (curve, start, end) in Splines)
                {
                    bands += DrawDirection(curve, start, end, 1, withDraw, centerDraw);
                    bands += DrawDirection(curve, start, end, 2, againstDraw, centerDraw);
                }
            }

            var junctions = new StreamGeometry();
            using (var draw = junctions.Open())
            {
                foreach (var (start, control, next, end) in Turns)
                {
                    draw.BeginFigure(start, false, false);
                    draw.BezierTo(control, next, end, true, false);
                }
            }

            with.Freeze();
            against.Freeze();
            centers.Freeze();
            junctions.Freeze();

            // Use the full geometry bounds so splines and turns can extend across tile edges.
            Rect bounds = with.Bounds;
            bounds.Union(against.Bounds);
            bounds.Union(centers.Bounds);
            bounds.Union(junctions.Bounds);
            return new Tile(bounds, with, against, centers, junctions);
        }
    }

    private static TileBuilder TileAt(Dictionary<(int X, int Z), TileBuilder> tiles, Point point)
    {
        const double tileSize = 256;
        var key = ((int)Math.Floor(point.X / tileSize), (int)Math.Floor(point.Y / tileSize));
        if (!tiles.TryGetValue(key, out var tile))
        {
            tile = new TileBuilder();
            tiles.Add(key, tile);
        }
        return tile;
    }
    private readonly record struct SplineFrame(Point Center, Vector Across);

    private readonly record struct Lane(float Left, float Right, short Direction)
    {
        internal float Center => (Left + Right) / 2;
    }

    internal static TrafficLanes Read(string path)
    {
        using var file = File.OpenRead(path);
        Chunk root = new("root", 0, file.Length);
        Chunk chunk = Require(file, Require(file, Require(file, root, "AIRT"), "NONR"), "AIEX");
        if (chunk.Length > int.MaxValue) throw new InvalidDataException("AI archive is too large.");
        var data = PcChunks.Read(file, chunk, 0, (int)chunk.Length);

        // These PC AIEX table descriptors contain a count and chunk-relative offset.
        var roads = Table(data, 0x50, 52);
        var splines = Table(data, 0x58, 80);
        var sections = Table(data, 0x108, 8);
        var lanes = Table(data, 0x110, 16);

        var crossSections = new Lane[sections.Count][];
        for (int i = 0; i < crossSections.Length; i++)
        {
            int offset = sections.Offset + i * 8;
            int first = U16(data, offset), count = U16(data, offset + 2);
            if (first + count > lanes.Count) throw new InvalidDataException("Invalid lane cross-section.");
            var section = new List<Lane>();
            for (int j = first; j < first + count; j++)
            {
                offset = lanes.Offset + j * 16;
                short direction = I16(data, offset + 8);
                float a = Float(data, offset), b = Float(data, offset + 4);
                if (direction is not (1 or 2) || !float.IsFinite(a) || !float.IsFinite(b)) continue;
                // The cross-section and normal-lane offsets use opposite lateral axes.
                section.Add(new Lane(-Math.Max(a, b), -Math.Min(a, b), direction));
            }
            crossSections[i] = section.ToArray();
        }

        var tiles = new Dictionary<(int X, int Z), TileBuilder>();
        var roadEnds = new (SplineFrame Start, SplineFrame End)[roads.Count];
        for (int i = 0; i < roads.Count; i++)
        {
            int road = roads.Offset + i * 52;
            int first = U16(data, road + 24), count = data[road + 38];
            if (first + count > splines.Count) throw new InvalidDataException("Invalid spline range.");
            for (int j = first; j < first + count; j++)
            {
                int spline = splines.Offset + j * 80;
                int start = U16(data, spline + 52), end = U16(data, spline + 54);
                if (start >= sections.Count || end >= sections.Count) throw new InvalidDataException("Invalid spline cross-section.");
                bool hasDrivingLanes = crossSections[start].Length > 0 || crossSections[end].Length > 0;
                if (!hasDrivingLanes && j != first && j != first + count - 1) continue;

                var curve = Curve(data, spline);
                if (j == first) roadEnds[i].Start = curve[0];
                if (j == first + count - 1) roadEnds[i].End = curve[^1];
                if (hasDrivingLanes)
                    TileAt(tiles, curve[curve.Length / 2].Center).Splines.Add((curve, crossSections[start], crossSections[end]));
            }
        }
        int paths = ReadJunctions(data, roads, roadEnds, tiles);
        int bands = 0;
        var geometry = new List<Tile>(tiles.Count);
        foreach (var tile in tiles.Values) geometry.Add(tile.Build(ref bands));
        return new TrafficLanes(geometry, bands, paths);
    }

    private static (int Count, int Offset) Table(byte[] data, int descriptor, int stride)
    {
        if (data.Length < descriptor + 8) throw new InvalidDataException("Truncated AI archive.");
        int count = Word(data, descriptor), offset = Word(data, descriptor + 4);
        if (count < 0 || offset < 0 || offset + (long)count * stride > data.Length)
            throw new InvalidDataException("Invalid AI archive table.");
        return (count, offset);
    }

    private static int ReadJunctions(byte[] data, (int Count, int Offset) roads,
        (SplineFrame Start, SplineFrame End)[] roadEnds, Dictionary<(int X, int Z), TileBuilder> tiles)
    {
        const int offsetStride = 8, normalLaneStride = 36, exitStride = 24;
        var offsets = Table(data, 0x78, offsetStride);
        var normalLanes = Table(data, 0x88, normalLaneStride);
        var exits = Table(data, 0x98, exitStride);
        var endpoints = new (Point Entrance, Point Exit)?[normalLanes.Count];

        for (int i = 0; i < roads.Count; i++)
        {
            int road = roads.Offset + i * 52;
            var (start, end) = roadEnds[i];

            // Slot zero follows the spline from start to end. Slot one runs in reverse.
            for (int direction = 0; direction < 2; direction++)
            {
                int first = U16(data, road + 12 + direction * 2);
                int count = data[road + 34 + direction];
                if (count == 0) continue;
                if (first + count > normalLanes.Count || data[road + 38] == 0)
                    throw new InvalidDataException("Invalid normal lane range.");

                for (int j = first; j < first + count; j++)
                {
                    int lane = normalLanes.Offset + j * normalLaneStride;
                    if (U16(data, lane + 4) != i)
                        throw new InvalidDataException("Invalid normal lane road.");

                    double startOffset = I16(data, lane) / 100.0;
                    double endOffset = startOffset;
                    int firstDelta = U16(data, lane + 6), countDeltas = data[lane + 8];
                    if (countDeltas > 0 && firstDelta + countDeltas > offsets.Count)
                        throw new InvalidDataException("Invalid normal lane offsets.");
                    // Each spline stores the change in lateral offset from its start to its end.
                    for (int k = firstDelta; k < firstDelta + countDeltas; k++)
                        endOffset += Float(data, offsets.Offset + k * offsetStride);
                    if (!double.IsFinite(endOffset))
                        throw new InvalidDataException("Invalid normal lane offset.");

                    Point a = start.Center + start.Across * startOffset;
                    Point b = end.Center + end.Across * endOffset;
                    endpoints[j] = direction == 0 ? (a, b) : (b, a);
                }
            }
        }

        for (int i = 0; i < exits.Count; i++)
        {
            int exit = exits.Offset + i * exitStride;
            int from = U16(data, exit + 20), to = U16(data, exit + 22);
            if (from >= endpoints.Length || to >= endpoints.Length ||
                endpoints[from] is not { } incoming || endpoints[to] is not { } outgoing)
                throw new InvalidDataException("Invalid junction exit lanes.");

            // X and Z occupy the low 24 bits. The second control is relative to the first.
            var control = new Point(JunctionCoordinate(data, exit), JunctionCoordinate(data, exit + 4));
            var next = control + new Vector(I16(data, exit + 8) / 100.0, I16(data, exit + 12) / 100.0);
            TileAt(tiles, control).Turns.Add((incoming.Exit, control, next, outgoing.Entrance));
        }
        return exits.Count;
    }

    private static double JunctionCoordinate(byte[] data, int offset)
        => ((Word(data, offset) & 0xFFFFFF) - 0x800000) / 100.0;

    private static SplineFrame[] Curve(byte[] data, int spline)
    {
        // PC splines pack four Bezier controls across three vectors.
        var p0 = new Vector(Float(data, spline), Float(data, spline + 8));
        var p1 = new Vector(Float(data, spline + 32), Float(data, spline + 40));
        var p2 = new Vector(Float(data, spline + 12), Float(data, spline + 44));
        var p3 = new Vector(Float(data, spline + 16), Float(data, spline + 24));
        double length = (p1 - p0).Length + (p2 - p1).Length + (p3 - p2).Length;
        if (!double.IsFinite(length)) throw new InvalidDataException("Invalid AI spline.");
        int steps = (int)Math.Clamp(Math.Ceiling(length / 6), 4, 64);
        var result = new SplineFrame[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps, u = 1 - t;
            Vector center = u * u * u * p0 + 3 * t * u * u * p1 + 3 * t * t * u * p2 + t * t * t * p3;
            Vector tangent = u * u * (p1 - p0) + 2 * t * u * (p2 - p1) + t * t * (p3 - p2);
            if (tangent.LengthSquared < 0.00001) tangent = p3 - p0;
            Vector across = new(tangent.Y, -tangent.X);
            if (across.LengthSquared > 0) across.Normalize();
            result[i] = new SplineFrame((Point)center, across);
        }
        return result;
    }

    private static int DrawDirection(SplineFrame[] curve, Lane[] start, Lane[] end,
        short direction, StreamGeometryContext fill, StreamGeometryContext centers)
    {
        // Pair lanes at opposite ends from the inside out. Extra outer lanes taper
        // to the nearest corresponding edge where the cross-section changes.
        var a = start.Where(lane => lane.Direction == direction).OrderBy(lane => Math.Abs(lane.Center)).ToArray();
        var b = end.Where(lane => lane.Direction == direction).OrderBy(lane => Math.Abs(lane.Center)).ToArray();
        int count = Math.Max(a.Length, b.Length);
        for (int i = 0; i < count; i++)
        {
            Lane left = i < a.Length ? a[i] : Taper(a, b[i]);
            Lane right = i < b.Length ? b[i] : Taper(b, a[i]);
            var polygon = new Point[curve.Length * 2];
            var middle = new Point[curve.Length];
            for (int j = 0; j < curve.Length; j++)
            {
                double t = (double)j / (curve.Length - 1);
                var (center, across) = curve[j];
                polygon[j] = center + across * (left.Left + (right.Left - left.Left) * t);
                polygon[polygon.Length - 1 - j] = center + across * (left.Right + (right.Right - left.Right) * t);
                middle[j] = center + across * (left.Center + (right.Center - left.Center) * t);
            }
            fill.BeginFigure(polygon[0], true, true);
            fill.PolyLineTo(polygon[1..], true, false);
            centers.BeginFigure(middle[0], false, false);
            centers.PolyLineTo(middle[1..], true, false);
        }
        return count;
    }

    private static Lane Taper(Lane[] section, Lane other)
    {
        float edge = other.Center < 0
            ? section.Select(lane => lane.Left).DefaultIfEmpty(0).Min()
            : section.Select(lane => lane.Right).DefaultIfEmpty(0).Max();
        return new Lane(edge, edge, other.Direction);
    }

    private static short I16(byte[] data, int offset) => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset));
    private static int U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
    private static float Float(byte[] data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset));
}
