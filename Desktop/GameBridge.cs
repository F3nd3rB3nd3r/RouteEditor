using System.Globalization;
using System.IO;
using System.Text;

namespace DsfRouteEditor;

internal sealed record GamePose(WorldPoint Position, double Heading, string Source);
internal sealed record GameBridgeReply(string Request, GamePose? Pose, string? Error);

internal static class GameBridge
{
    internal const string ScriptName = "RouteEditorBridge.lua";
    private const string Signature = "-- Driver SF Route Editor live pose bridge";
    private const string RequestName = "RouteEditorBridge.request";
    private const string LogPrefix = "[Lua] [Route link pose] ";
    private const int LogTailSize = 256 * 1024;

    internal static string ScriptFolder(string install)
    {
        if (string.IsNullOrWhiteSpace(install)) throw new InvalidDataException("Choose a Driver San Francisco installation.");
        string folder = Path.GetFullPath(install.Trim());
        string scripts = Path.Combine(folder, "Common", "UserLuaScripts");
        if (!File.Exists(Path.Combine(folder, "Driver.exe")) || !Directory.Exists(scripts))
            throw new InvalidDataException("Choose the game folder containing Driver.exe and Common/UserLuaScripts.");
        return scripts;
    }

    internal static void Install(string scripts)
    {
        string path = Path.Combine(scripts, ScriptName);
        if (File.Exists(path) && File.ReadLines(path).FirstOrDefault() != Signature)
            throw new InvalidDataException("A different RouteEditorBridge.lua is already installed in that folder.");
        using var resource = typeof(GameBridge).Assembly.GetManifestResourceStream(ScriptName)
            ?? throw new InvalidDataException("The live pose bridge resource is missing.");
        using var reader = new StreamReader(resource);
        string source = Signature + "\n" + reader.ReadToEnd();
        if (!File.Exists(path) || File.ReadAllText(path) != source) Write(path, source);
    }

    internal static void InstallGameEditor(string scripts)
    {
        const string editorName = "RouteEditor.lua";
        const string editorSignature = "-- Driver SF Route Editor in-game draft editor";
        string destination = Path.Combine(scripts, editorName);
        if (File.Exists(destination))
        {
            string existing = File.ReadAllText(destination);
            if (!existing.StartsWith(editorSignature, StringComparison.Ordinal) &&
                !(existing.StartsWith("local editor = {}", StringComparison.Ordinal) &&
                  existing.Contains("DriverSFRouteEditor", StringComparison.Ordinal) &&
                  existing.Contains("F6 opens the editor", StringComparison.Ordinal)))
                throw new InvalidDataException("A different RouteEditor.lua is already installed in that folder.");
        }

        string catalogName = "RouteEditorRoads.dat";
        string catalog = Path.Combine(scripts, catalogName);
        string packagedCatalog = Path.Combine(AppContext.BaseDirectory, catalogName);
        if (!File.Exists(catalog) && !File.Exists(packagedCatalog))
            throw new InvalidDataException("RouteEditorRoads.dat is missing from this editor build.");
        using var resource = typeof(GameBridge).Assembly.GetManifestResourceStream(editorName)
            ?? throw new InvalidDataException("The in-game editor resource is missing.");
        using var reader = new StreamReader(resource);
        string source = editorSignature + "\n" + reader.ReadToEnd();
        if (!File.Exists(catalog)) File.Copy(packagedCatalog, catalog);
        Install(scripts);
        if (!File.Exists(destination) || File.ReadAllText(destination) != source) Write(destination, source);
    }

    internal static string RequestMapGround(string scripts, WorldPoint point)
    {
        if (!File.Exists(Path.Combine(scripts, ScriptName)))
            throw new InvalidDataException("Install the Lua bridge and load it in the game first.");
        string id = Guid.NewGuid().ToString("N");
        Write(Path.Combine(scripts, RequestName),
            $"DSF1\t{id}\tground\t{LuaRoute.Number(point.X)}\t{LuaRoute.Number(point.Y)}\t{LuaRoute.Number(point.Z)}\n");
        return id;
    }

    internal static long LogLength(string install)
    {
        var log = new FileInfo(Path.Combine(install.Trim(), "Driver.log"));
        return log.Exists ? log.Length : 0;
    }

    internal static GameBridgeReply? ReadMapGround(string install, string request, ref long offset)
    {
        string? message = ReadMessages(install, LogPrefix, ref offset).LastOrDefault(line =>
            line.StartsWith("DSF1\t" + request + "\t", StringComparison.Ordinal));
        return message is null ? null : ParseMapGround(message);
    }

    internal static string[] ReadMessages(string install, string prefix, ref long offset)
    {
        string path = Path.Combine(install.Trim(), "Driver.log");
        try
        {
            using var log = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = log.Length;
            if (offset > length) offset = 0;
            long start = Math.Max(offset, length - LogTailSize);
            if (start == length) return [];
            log.Position = start;
            var bytes = new byte[(int)(length - start)];
            int count = log.ReadAtLeast(bytes, bytes.Length, false);
            if (count == 0) return [];
            int lastNewline = Array.LastIndexOf(bytes, (byte)'\n', count - 1);
            if (lastNewline < 0) return [];
            offset = start + lastNewline + 1;
            return Encoding.UTF8.GetString(bytes, 0, lastNewline + 1).Split('\n')
                .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
                .Select(line => line[prefix.Length..].TrimEnd('\r')).ToArray();
        }
        catch (IOException exception) when (exception is FileNotFoundException || (exception.HResult & 0xFFFF) is 32 or 33)
        {
            return [];
        }
    }


    internal static GameBridgeReply ParseMapGround(string message)
    {
        string[] fields = message.TrimEnd('\r', '\n').Split('\t');
        if (fields.Length < 4 || fields[0] != "DSF1" ||
            !Guid.TryParseExact(fields[1], "N", out _))
            throw new InvalidDataException("Driver returned an unrecognized map sample.");
        if (fields[2] == "error" && fields.Length == 4) return new(fields[1], null, fields[3]);
        if (fields.Length != 7 || fields[2] != "map-ground")
            throw new InvalidDataException("Driver returned an incomplete map sample.");

        double[] pose = new double[4];
        for (int i = 0; i < pose.Length; i++)
            if (!double.TryParse(fields[i + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out pose[i]) ||
                !double.IsFinite(pose[i]) || Math.Abs(pose[i]) >= 8388606)
                throw new InvalidDataException("The game returned an invalid coordinate.");
        return new(fields[1], new(new(pose[0], pose[1], pose[2]), pose[3], fields[2]), null);
    }

    internal static void Write(string path, string value)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, value, new UTF8Encoding(false));
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
