using System.Globalization;
using System.IO;
using System.Text;

namespace DsfRouteEditor;

internal sealed record SyncDraft(int BaseRevision, int Token, RouteDocument Route);

internal sealed class GameSync(string install, string scripts, RouteDocument route, bool fromGame)
{
    internal const string FileName = "RouteEditorBridge.sync";
    private const int MaxBytes = 512 * 1024;
    private const string Prefix = "[Lua] [Route link draft] ";
    private readonly string session = Guid.NewGuid().ToString("N");
    private readonly MemoryStream incoming = new();
    private long offset = GameBridge.LogLength(install);
    private string? incomingId;
    private SyncDraft? pendingDraft;
    private bool started;
    internal bool GameSeen { get; private set; }
    private int chunks, received, incomingRevision;
    internal RouteDocument Route => route;
    internal int Revision { get; private set; }
    internal bool LocalChanged { get; set; }
    internal bool WaitingForGame { get; private set; } = fromGame;

    internal void Start()
    {
        if (WaitingForGame) Write("pull", 0, 0, null);
        else Send(route);
        started = true;
    }

    internal void Send(RouteDocument updated, int acknowledgement = 0)
    {
        if (started && !OwnsMailbox())
            throw new InvalidDataException("A different editor took over the game link.");
        int next = Revision + 1;
        Write("push", next, acknowledgement, updated);
        Revision = next;
        if (pendingDraft?.Token == acknowledgement) pendingDraft = null;
        WaitingForGame = false;
        LocalChanged = false;
    }

    internal void Stop()
    {
        if (OwnsMailbox()) Write("stop", Revision, 0, null);
    }

    private bool OwnsMailbox()
    {
        string path = Path.Combine(scripts, FileName);
        if (!File.Exists(path)) return false;
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadLine()?.StartsWith("DSFS1\t" + session + "\t", StringComparison.Ordinal) == true;
    }

    internal SyncDraft? Read()
    {
        string path = Path.Combine(install, "Driver.log");
        if (!File.Exists(path)) return pendingDraft;
        using var log = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = log.Length;
        if (length < offset)
        {
            offset = 0;
            incomingId = null;
        }

        long start = Math.Max(offset, length - 4 * 1024 * 1024);
        if (start == length) return pendingDraft;
        if (start != offset) incomingId = null;
        log.Position = start;
        var bytes = new byte[(int)(length - start)];
        int read = log.ReadAtLeast(bytes, bytes.Length, false);
        if (read == 0) return pendingDraft;
        int end = Array.LastIndexOf(bytes, (byte)'\n', read - 1);
        if (end < 0) return pendingDraft;
        offset = start + end + 1;

        string paused = "[Lua] [Route link sync] paused " + session + " ";
        using var lines = new StringReader(Encoding.UTF8.GetString(bytes, 0, end + 1));
        while (lines.ReadLine() is { } line)
        {
            if (line == "[Lua] [Route link sync] ready " + session) GameSeen = true;
            if (line.StartsWith(paused, StringComparison.Ordinal))
                throw new InvalidDataException(line[paused.Length..]);
            if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            string[] parts = line[Prefix.Length..].Split(' ');
            if (parts.Length == 5 && parts[0] == "begin" && parts[3] == session)
            {
                if (!int.TryParse(parts[2], out chunks) || chunks is < 1 or > (MaxBytes + 239) / 240 ||
                    !int.TryParse(parts[4], out incomingRevision) || incomingRevision < 0 ||
                    !int.TryParse(parts[1], out _))
                    throw new InvalidDataException("Driver returned an invalid sync header.");
                incomingId = parts[1];
                received = 0;
                incoming.SetLength(0);
                incoming.Position = 0;
                continue;
            }
            if (incomingId is null || parts.Length < 2 || parts[1] != incomingId) continue;
            if (parts.Length == 4 && parts[0] == "chunk")
            {
                if (!int.TryParse(parts[2], out int index) || index != ++received || index > chunks ||
                    parts[3].Length is 0 or > 480)
                    throw new InvalidDataException("Driver's live update is incomplete.");
                byte[] decoded = Convert.FromHexString(parts[3]);
                if (incoming.Length + decoded.Length > MaxBytes)
                    throw new InvalidDataException("Driver's live update is too large.");
                incoming.Write(decoded);
            }
            else if (parts.Length == 2 && parts[0] == "end")
            {
                if (received != chunks) throw new InvalidDataException("Driver's live update is incomplete.");
                pendingDraft = new(incomingRevision, int.Parse(incomingId),
                    LuaRoute.Read(Encoding.UTF8.GetString(incoming.GetBuffer(), 0, (int)incoming.Length)));
                GameSeen = true;
                incomingId = null;
            }
        }
        return pendingDraft;
    }

    private void Write(string action, int revision, int acknowledgement, RouteDocument? document)
    {
        var output = new StringBuilder($"DSFS1\t{session}\t{revision}\t{acknowledgement}\t{action}\n");
        if (document is not null) EncodeRoute(output, document);
        if (output.Length > MaxBytes) throw new InvalidDataException("This route is too large for Live Sync. Save it as Lua.");
        GameBridge.Write(Path.Combine(scripts, FileName), output.ToString());
    }

    internal static void EncodeRoute(StringBuilder output, RouteDocument document, RouteDocument? extraPlacements = null)
    {
        if (ReferenceEquals(extraPlacements, document)) extraPlacements = null;
        IEnumerable<T> Placements<T>(EntryKind kind) where T : RouteEntry =>
            document.Entries<T>(kind).Concat(extraPlacements?.Entries<T>(kind) ?? []);
        static string Text(string value) => Convert.ToHexString(Encoding.UTF8.GetBytes(value));
        static string Num(double value) => LuaRoute.Number(value);
        static string Optional(double? value) => value is { } number ? Num(number) : "";
        static string Boolean(bool? value) => value switch { true => "true", false => "false", _ => "" };
        static string Siren(string? value) => value switch
        {
            "true" or "True" => "true",
            "false" or "False" => "false",
            "nil" => "nil",
            _ => ""
        };
        static string Matrix(IEnumerable<double> values) => string.Join("\t", values.Select(Num));
        output.AppendLine("name\t" + Text(document.Name));
        foreach (var e in document.Entries<Checkpoint>(EntryKind.Checkpoints))
        {
            string metadata = e.RoadWidth is null && e.DisplayWidth is null && e.Distance is null ? ""
                : $"\t{Optional(e.RoadWidth)}\t{Optional(e.DisplayWidth)}\t{Optional(e.Distance)}";
            output.AppendLine($"cp\t{Num(e.Position.X)}\t{Num(e.Position.Y)}\t{Num(e.Position.Z)}\t{Num(e.Heading)}\t{Text(e.RoadName)}{metadata}");
        }
        foreach (var e in document.Entries<RouteRoad>(EntryKind.Roads))
            output.AppendLine($"rd\t{Text(e.Name)}\t{(e.Against ? "against" : "with")}\t{(e.RoadWidth is { } w ? Num(w) : "")}\t{(e.DisplayWidth is { } d ? Num(d) : "")}");
        foreach (var e in document.Entries<RouteArrow>(EntryKind.Arrows))
        {
            string metadata = e.CheckpointStart is null && e.CheckpointEnd is null && e.HorizontalArrow is null ? ""
                : $"\t{Optional(e.CheckpointStart)}\t{Optional(e.CheckpointEnd)}\t{Boolean(e.HorizontalArrow)}";
            output.AppendLine($"ar\t{Num(e.Position.X)}\t{Num(e.Position.Y)}\t{Num(e.Position.Z)}\t{Num(e.Heading)}\t{e.ModelId}{metadata}");
        }
        foreach (var e in Placements<RouteProp>(EntryKind.Props))
            output.AppendLine($"pr\t{Text(e.Name)}\t{Matrix(e.Matrix)}");
        foreach (var e in Placements<MatrixPlacement>(EntryKind.Scripted))
        {
            if (e is ScriptedVehicle car)
                output.AppendLine($"sv\t{Text(car.Group)}\t{Num(car.Damage)}\t{Siren(car.Siren)}\t{Matrix(car.Matrix)}");
            else if (e is ScriptedProp prop)
                output.AppendLine($"sp\t{Text(prop.Name)}\t{(uint)prop.Model}\t{prop.Model >> 32}\t{Matrix(prop.Matrix)}");
        }
        output.AppendLine("end");
    }
}
