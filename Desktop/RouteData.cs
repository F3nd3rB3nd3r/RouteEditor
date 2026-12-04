using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace DsfRouteEditor;

internal enum EntryKind { Checkpoints, Roads, Arrows, Props, Scripted }

internal readonly record struct WorldPoint(double X, double Y, double Z)
{
    internal Point Plan => new(X, Z);

    internal double DistanceTo(WorldPoint other) =>
        Math.Sqrt(Math.Pow(X - other.X, 2) + Math.Pow(Y - other.Y, 2) + Math.Pow(Z - other.Z, 2));
}

internal abstract record RouteEntry;
internal sealed record Checkpoint(WorldPoint Position, double Heading, string RoadName,
    double? RoadWidth = null, double? DisplayWidth = null, double? Distance = null) : RouteEntry;
internal sealed record RouteRoad(string Name, bool Against, double? RoadWidth = null, double? DisplayWidth = null) : RouteEntry;
internal sealed record RouteArrow(WorldPoint Position, double Heading, int ModelId,
    int? CheckpointStart = null, int? CheckpointEnd = null, bool? HorizontalArrow = null) : RouteEntry;

internal abstract record MatrixPlacement(double[] Matrix) : RouteEntry
{
    internal WorldPoint Position => new(Matrix[12], Matrix[13], Matrix[14]);
    internal double Heading => Math.Atan2(Matrix[8], Matrix[10]);

    internal MatrixPlacement WithPose(WorldPoint position, double yawChange)
    {
        if (position == Position && Math.Abs(yawChange) < 1e-12) return this;
        return this with { Matrix = Transform(position, yawChange) };
    }

    private double[] Transform(WorldPoint position, double yawChange)
    {
        var matrix = (double[])Matrix.Clone();
        if (Math.Abs(yawChange) >= 1e-12)
        {
            double sin = Math.Sin(yawChange), cos = Math.Cos(yawChange);
            // Rotate the basis vectors in world X/Z to keep their tilt and scale.
            for (int i = 0; i < 12; i += 4)
            {
                double x = matrix[i], z = matrix[i + 2];
                matrix[i] = cos * x + sin * z;
                matrix[i + 2] = cos * z - sin * x;
            }
        }
        matrix[12] = position.X;
        matrix[13] = position.Y;
        matrix[14] = position.Z;
        return matrix;
    }

    internal static double[] At(WorldPoint position, double heading, MatrixPlacement? previous)
    {
        if (previous is not null) return previous.Transform(position, heading - previous.Heading);
        double sin = Math.Sin(heading), cos = Math.Cos(heading);
        return [cos, 0, -sin, 0, 0, 1, 0, 0, sin, 0, cos, 0, position.X, position.Y, position.Z, 1];
    }
}

internal sealed record RouteProp(string Name, double[] Matrix) : MatrixPlacement(Matrix);
internal sealed record ScriptedVehicle(string Group, double Damage, string? Siren, double[] Matrix) : MatrixPlacement(Matrix);
internal sealed record ScriptedProp(string Name, ulong Model, double[] Matrix) : MatrixPlacement(Matrix);

internal static class ScriptedGroups
{
    internal static IReadOnlyList<string> VehicleGroups { get; } =
    [
        "Bus", "Fire", "Mini", "Old Muscle", "PickUp", "Police", "Rig Truck", "Saloon",
        "Sports", "SUV", "Tanker", "Taxi", "Tow Truck", "Truck", "Van"
    ];
}

internal sealed class RouteDocument
{
    internal string Name { get; set; } = "";
    internal string? StartingGridCourseName
    {
        get
        {
            if (Name.EndsWith(" Start", StringComparison.OrdinalIgnoreCase)) return Name[..^6];
            int separator = Name.LastIndexOf(" Start ", StringComparison.OrdinalIgnoreCase);
            return separator >= 0 && separator + 7 < Name.Length
                && Name[(separator + 7)..].All(char.IsDigit)
                ? Name.Remove(separator, 6) : null;
        }
    }
    internal bool IsStartingGrid => StartingGridCourseName is not null;
    internal string? PropGroupKey { get; set; }
    internal string? ScriptedGroupKey { get; set; }
    private readonly List<RouteEntry>[] sections = [[], [], [], [], []];
    internal List<RouteEntry> this[EntryKind kind] => sections[(int)kind];
    internal IEnumerable<T> Entries<T>(EntryKind kind) where T : RouteEntry => this[kind].Cast<T>();
}

internal sealed record CityRoad(string Name, WorldPoint[] Points, Rect Bounds)
{
    internal WorldPoint Entry(bool against) => against ? Points[^1] : Points[0];
    internal WorldPoint Exit(bool against) => Entry(!against);
}

internal sealed class RoadCatalog
{
    internal static readonly RoadCatalog Empty = new([]);
    private readonly Dictionary<string, CityRoad> names;
    internal IReadOnlyList<CityRoad> Roads { get; }
    internal Rect Bounds { get; }

    private RoadCatalog(List<CityRoad> roads)
    {
        Roads = roads;
        names = roads.ToDictionary(road => road.Name, StringComparer.Ordinal);
        Rect bounds = Rect.Empty;
        foreach (var road in roads) bounds.Union(road.Bounds);
        Bounds = bounds;
    }

    internal CityRoad? Get(string name) => names.GetValueOrDefault(name);

    internal static RoadCatalog Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
        if (!reader.ReadBytes(7).SequenceEqual("DSFRT1\n"u8.ToArray()))
            throw new InvalidDataException("Unsupported road catalog format.");
        int count = reader.ReadUInt16();
        if (count is < 1 or > 4096) throw new InvalidDataException("Invalid road count.");
        var roads = new List<CityRoad>(count);
        for (int i = 0; i < count; i++)
        {
            int nameLength = reader.ReadByte(), pointCount = reader.ReadUInt16();
            reader.ReadUInt16(); // Length stored for matching live Atlas road indices.
            reader.ReadInt64();  // X/Z bounds stored for the Lua map.
            if (nameLength == 0 || pointCount is < 2 or > 512)
                throw new InvalidDataException("Invalid road entry.");
            string name = Encoding.UTF8.GetString(reader.ReadBytes(nameLength));
            var points = new WorldPoint[pointCount];
            Rect bounds = Rect.Empty;
            for (int j = 0; j < points.Length; j++)
            {
                points[j] = new WorldPoint(reader.ReadInt16() / 4.0, reader.ReadInt16() / 4.0,
                    reader.ReadInt16() / 4.0);
                bounds.Union(points[j].Plan);
            }
            roads.Add(new CityRoad(name, points, bounds));
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Unexpected data after the road catalog.");
        return new RoadCatalog(roads);
    }

    internal IEnumerable<RoadPick> Pick(Point point, double radius)
    {
        var search = new Rect(point.X - radius, point.Y - radius, radius * 2, radius * 2);
        var matches = new List<RoadPick>();
        foreach (var road in Roads)
        {
            if (!search.IntersectsWith(road.Bounds)) continue;
            RoadPick? best = null;
            double distanceSquared = radius * radius;
            for (int i = 1; i < road.Points.Length; i++)
            {
                var a = road.Points[i - 1];
                var b = road.Points[i];
                Vector segment = b.Plan - a.Plan;
                if (segment.LengthSquared == 0) continue;
                double along = Math.Clamp(Vector.Multiply(point - a.Plan, segment) / segment.LengthSquared, 0, 1);
                var center = a.Plan + along * segment;
                double nextDistance = (point - center).LengthSquared;
                if (nextDistance > distanceSquared) continue;
                distanceSquared = nextDistance;
                best = new RoadPick(road, new WorldPoint(center.X, a.Y + along * (b.Y - a.Y), center.Y),
                    Math.Atan2(segment.X, segment.Y), distanceSquared);
            }
            if (best is not null) matches.Add(best);
        }
        return matches.OrderBy(pick => pick.DistanceSquared).ThenBy(pick => pick.Road.Name, StringComparer.Ordinal);
    }
}

internal sealed record RoadPick(CityRoad Road, WorldPoint Position, double Heading, double DistanceSquared);
