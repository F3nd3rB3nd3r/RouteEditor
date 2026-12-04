using System.IO;
using System.Text.RegularExpressions;

namespace DsfRouteEditor;

// Mission setup scripts attach a named prop group to a spawn position.
// Scan the literal metadata and parse only data tables. Never execute these scripts.
internal static class RegisteredProps
{
    private const string Quoted = """"(?:"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*')"""";
    private static readonly Regex SpawnStart = new(@"\bspawnPositions\s*=\s*\{");
    private static readonly Regex TableTokens = new($@"{Quoted}|--[^\r\n]*|[{{}}]");
    private static readonly Regex RouteName = new($@"\brouteName\s*=\s*(?<path>{Quoted})");
    private static readonly Regex PropName = new($@"\bpropData\s*=\s*\{{\s*name\s*=\s*(?<key>{Quoted})");
    private static readonly Regex MainRoute = new($@"\bspawnPosition\.route\s*=\s*routes(?:\[(?<name>{Quoted})\]|\.(?<identifier>\w+))\.checkpoints");
    private static readonly Regex PublishedMainRoute = new($@"(?m)^-- Route Editor primary route (?<name>{Quoted})");
    private static readonly Regex PublishedScriptedGroup = new(@"(?m)^-- Route Editor scripted group (?<key>[A-Za-z_]\w*)");
    private static readonly Regex BuildSpawn = new(@"\bbuildSpawnPositionFunctions\s*=");
    private static readonly Regex SpawnIndex = new(@"\[(?<index>\d+)\]\s*=\s*\{\s*buildSpawnPositionFunctions\s*=");
    private static readonly Regex SettingsIndex = new(@"(?m)^\s*\[(?<index>\d+)\]\s*=\s*\{");
    private static readonly Regex ScriptedSpawn = new(@"\bAbandonedVehicles\.Spawn\(\s*(?<key>[A-Za-z_]\w*)\s*\)");

    internal static int Attach(string routePath, IReadOnlyList<RouteDocument> documents)
    {
        string? root = FindContent(Path.GetDirectoryName(routePath));
        if (root is null) return 0;
        var setup = Path.Combine(root, "missionsetupdata");
        var props = Path.Combine(root, "props");
        if (!Directory.Exists(setup) || !Directory.Exists(props)) return 0;

        foreach (var script in Directory.EnumerateFiles(setup, "*.lua"))
        {
            string source = File.ReadAllText(script);
            int previous = 0;
            foreach (Match spawn in SpawnStart.Matches(source))
            {
                if (spawn.Index < previous) continue;
                string fields = Table(source, spawn.Index + spawn.Length - 1);
                Match routeFile = RouteName.Match(fields);
                Match group = PropName.Match(fields);
                var preceding = source.AsSpan(previous, spawn.Index - previous).ToString();
                previous = spawn.Index + spawn.Length - 1 + fields.Length;
                if (!routeFile.Success ||
                    !Path.GetFileName(Decode(routeFile.Groups["path"].Value))
                        .Equals(Path.GetFileName(routePath), StringComparison.OrdinalIgnoreCase)) continue;

                var build = BuildSpawn.Matches(preceding).LastOrDefault();
                var routeMatch = build is null ? Match.Empty : MainRoute.Match(preceding, build.Index);
                if (!routeMatch.Success) routeMatch = PublishedMainRoute.Match(preceding);
                var route = routeMatch.Success
                    ? documents.FirstOrDefault(document => document.Name == (routeMatch.Groups["name"].Success
                        ? Decode(routeMatch.Groups["name"].Value) : routeMatch.Groups["identifier"].Value))
                    : documents.FirstOrDefault(document => Regex.IsMatch(document.Name, @" \[RE\d+\]$"))
                        ?? (documents.Count == 1 && Regex.IsMatch(documents[0].Name, @" \[RE\d+\] Start$") ? documents[0] : null);
                if (route is null) continue;
                if (group.Success && route.PropGroupKey is null && route[EntryKind.Props].Count == 0)
                    AttachStatic(route, props, Decode(group.Groups["key"].Value));
                if (route.ScriptedGroupKey is null)
                {
                    var published = PublishedScriptedGroup.Match(preceding);
                    if (published.Success) AttachScriptedGroup(route, props, published.Groups["key"].Value);
                    else if (SpawnIndex.Matches(preceding).LastOrDefault() is { } index)
                        AttachScripted(route, root, props, script, index.Groups["index"].Value);
                }
            }
        }
        return documents.Where(document => document.PropGroupKey is not null).Sum(document => document[EntryKind.Props].Count);
    }

    private static void AttachStatic(RouteDocument route, string props, string key)
    {
        if (key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"Invalid prop group name '{key}'.");
        var filename = Path.Combine(props, key + ".lua");
        if (!File.Exists(filename)) throw new FileNotFoundException($"Could not find prop group '{key}'.", filename);
        var groups = LuaRoute.ReadPropGroups(File.ReadAllText(filename));
        if (!groups.TryGetValue(key, out var placements))
            throw new InvalidDataException($"'{Path.GetFileName(filename)}' does not define '{key}'.");
        route[EntryKind.Props].AddRange(placements);
        route.PropGroupKey = key;
    }

    private static void AttachScripted(RouteDocument route, string root, string props, string setup, string index)
    {
        string metadata = Path.Combine(root, "settings",
            Path.GetFileName(setup).Replace("missionsetupdata", "additionalsettings", StringComparison.OrdinalIgnoreCase));
        if (!File.Exists(metadata)) return;
        string source = File.ReadAllText(metadata);
        var registration = SettingsIndex.Matches(source).FirstOrDefault(entry => entry.Groups["index"].Value == index);
        if (registration is null) return;
        var spawn = ScriptedSpawn.Match(Table(source, registration.Index + registration.Length - 1));
        if (!spawn.Success) return;
        AttachScriptedGroup(route, props, spawn.Groups["key"].Value);
    }

    private static void AttachScriptedGroup(RouteDocument route, string props, string key)
    {
        foreach (string file in Directory.EnumerateFiles(props, "*.lua"))
        {
            var placements = LuaRoute.ReadScriptedGroup(File.ReadAllText(file), key);
            if (placements is null) continue;
            route[EntryKind.Scripted].AddRange(placements);
            route.ScriptedGroupKey = key;
            return;
        }
        throw new FileNotFoundException($"Could not find scripted placement group '{key}'.");
    }

    private static string? FindContent(string? directory)
    {
        for (var candidate = directory is null ? null : new DirectoryInfo(directory); candidate is not null; candidate = candidate.Parent)
            if (candidate.Name.Equals("customMPcontent", StringComparison.OrdinalIgnoreCase)) return candidate.FullName;
        return null;
    }

    private static string Decode(string quoted) => Regex.Replace(quoted[1..^1], @"\\(\d{3}|.)",
        match => match.Groups[1].Value.Length == 3 && int.TryParse(match.Groups[1].Value, out int value)
            ? ((char)value).ToString() : match.Groups[1].Value);

    private static string Table(string source, int start)
    {
        int depth = 0;
        for (Match token = TableTokens.Match(source, start); token.Success; token = token.NextMatch())
        {
            if (token.Value == "{") depth++;
            else if (token.Value == "}" && --depth == 0) return source[start..(token.Index + 1)];
        }
        return source[start..(start + 1)];
    }
}
