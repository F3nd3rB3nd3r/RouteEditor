using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DsfRouteEditor;

internal sealed record PublishMode(string Label, string Key, int Starts, string Geometry, string Notes,
    string? MultiplayerTitle = null)
{
    internal QualifyingType? Qualifying { get; init; }
    internal string MissionType => "Multiplayer " + Key;
    internal string MissionName => "MP " + Key;
    public override string ToString() => MultiplayerTitle is null ? Label : $"{Label} ({MultiplayerTitle})";
}

internal sealed record TrafficPreset(int Id, string Name, int Variants)
{
    public override string ToString() => Id == -1 ? Name : $"{Id} \u00B7 {Name}";
}

internal sealed record PublishEvent(PublishMode Mode, string Name, RouteDocument Start, RouteDocument? Course,
    RouteDocument? Target, string? Vehicle, string? Mood, TrafficPreset? Traffic, int? Variant,
    int? Laps, double? Radius, string Zones)
{
    internal int? MaxPoints { get; init; }
}

internal sealed record ExistingPublish(int Slot, bool CanUpdate, string? Vehicle, string? Mood,
    int? Traffic, int? Variant, int? Laps, double? Radius, string Zones)
{
    internal int? MaxPoints { get; init; }
}

internal static partial class ModularPublisher
{
    internal static IReadOnlyList<PublishMode> Modes { get; } =
    [
        new("Pure Race", "pure race", 1, "race", "Start checkpoint 1 is the starting grid.", "Classic Race"),
        new("Sprint Race", "sprint race", 1, "race", "Choose a separate target route with finish roads.", "Sprint GP"),
        new("Circuit Race", "circuit race", 1, "race", "The course should make a complete loop.", "Shift Race"),
        new("Team Circuit Race", "team circuit race", 1, "race", "The course should make a complete loop.", "Team Rush"),
        new("Checkpoint Rush", "checkpoint rush", 1, "race", "Use a Team Circuit Race-style course."),
        new("Burning Rubber", "burning rubber", 3, "race", "Start checkpoint 1 is the grid. Checkpoints 2 and 3 place the two torches.", "Relay Race"),
        new("Takedown", "takedown", 2, "getaway", "Start checkpoint 1 is the cops' grid. Checkpoint 2 is the getaway start."),
        new("Trailblazer", "trail blazer", 2, "lead", "Start checkpoints 1 and 2 provide the player and lead-vehicle spawns. The lead route needs ordered roads."),
        new("Tag", "tag", 2, "", "Start checkpoints 1 and 2 supply the spawn positions."),
        new("Rush Down", "rush down", 3, "", "Start checkpoints 1 and 2 supply the two grids. Checkpoint 3 is the objective.", "Blitz"),
        new("Tug of War", "tug of war", 1, "bases", "Put three arrows in the course in this order: Base A, Base B, flag target.", "Capture the Flag")
    ];

    internal static PublishMode ModeForRouteFile(string? path)
    {
        string stem = Path.GetFileNameWithoutExtension(path) ?? "";
        string slug = Regex.Replace(stem, @"^mp_?", "", RegexOptions.IgnoreCase);
        slug = Regex.Replace(slug, @"\d+(?:_\d+)?$", "");
        return Modes.Concat(QualifyingModes).FirstOrDefault(mode =>
            (mode.Qualifying?.Slug ?? mode.Key.Replace(" ", "")).Equals(slug, StringComparison.OrdinalIgnoreCase))
            ?? Modes[0];
    }

    private static readonly Regex LegacySupport = new(@"(?ms)^-- BEGIN PUBLISHED EVENT SUPPORT\r?\n.*?^-- END PUBLISHED EVENT SUPPORT\r?\n");
    private static readonly Regex LegacyBlock = new(@"(?ms)^-- Event ([A-F0-9]{24}) (\d+)\r?\n.*?^-- End event(?:\r?\n|\z)");
    private static readonly Regex LegacyFiles = new(@"(?m)^[ \t]*-- (?:Published files [A-F0-9]{24}|End published files)[ \t]*\r?\n");
    private static readonly Regex FileListEnd = new(@"(?m)^([ \t]*)\}(\r?\n[\s\r\n]*local index\s*=\s*1\b)");
    private static readonly Regex SetupTable = new(@"(?m)^[ \t]*local\s+(\w+MissionSetupData)\s*=\s*\{");
    private static readonly Regex TableTokens = new("""(?s)--\[\[(?:.*?)\]\]|--[^\r\n]*|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[{}]""");
    private static readonly Regex NumericEntry = new(@"\[(\d+)\]\s*=\s*\{");
    private static readonly Regex FileLine = new("""(?m)^[ \t]*(?<path>"(?:\\.|[^"\\])*")[ \t]*,?[ \t]*\r?$""");

    private static readonly Regex Setting = new(@"(?m)^\s*OnlineModeSettings\.(\w+)\s*=\s*\{");

    internal static string ContentPath(string install)
    {
        if (string.IsNullOrWhiteSpace(install))
            throw new InvalidDataException("Choose a ModularMP installation containing customMPcontent/filelist.lua.");
        return Path.Combine(install.Trim(), "Common", "UserLuaScripts", "customMPcontent");
    }

    internal static (TrafficPreset[] Traffic, string[] Vehicles, string[] Moods) InstalledOptions(string install)
    {
        string content = ContentPath(install);
        if (!File.Exists(Path.Combine(content, "filelist.lua")))
            throw new InvalidDataException("Choose a ModularMP installation containing customMPcontent/filelist.lua.");

        string sync = Path.Combine(install.Trim(), "Common", "LuaScripts", "gamelogic", "phasemanager",
            "onlinemissionsync", "onlinemissionsync.lua");
        var traffic = new List<TrafficPreset> { new(-1, "Off", 1) };
        if (File.Exists(sync))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(sync),
                         """\[(\d+)\]\s*=\s*\{\s*name\s*=\s*"([^"]+)"[^\r\n]*\s*vehicleFrequencyCount\s*=\s*(\d+)"""))
                traffic.Add(new(int.Parse(match.Groups[1].Value), match.Groups[2].Value.Trim(), int.Parse(match.Groups[3].Value)));
        }
        else
        {
            // Stock progressionSets, when the installation has no exposed replacement.
            string[] names = ["Online Traffic", "Online Traffic Easy", "Online Traffic Hard", "Online Traffic Pursuit",
                "Online Traffic Trailblazer", "Online Traffic Jump", "Online Traffic Sprint GP", "Online Traffic Takedown"];
            int[] frequencies = [3, 3, 3, 2, 3, 1, 3, 1];
            for (int i = 0; i < names.Length; i++) traffic.Add(new(i, names[i], frequencies[i]));
        }

        string[] Settings(string file) => File.Exists(file)
            ? Setting.Matches(File.ReadAllText(file)).Select(match => match.Groups[1].Value)
                .Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        var vehicles = Settings(Path.Combine(content, "utils", "cars.lua"));
        var moods = Settings(Path.Combine(content, "utils", "moods.lua"));
        // Include stock sets referenced by the installed event definitions.
        string setup = Path.Combine(content, "missionsetupdata");
        string qualifying = Path.Combine(content, "qualifying");
        foreach (string file in new[] { setup, qualifying }.Where(Directory.Exists).SelectMany(folder => Directory.GetFiles(folder, "*.lua")))
        {
            string text = File.ReadAllText(file);
            vehicles = vehicles.Concat(ReferencedSettings(text, "vehicleSet")).Distinct().ToArray();
            moods = moods.Concat(ReferencedSettings(text, "moods")).Distinct().ToArray();
        }
        return (traffic.ToArray(), vehicles.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            moods.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string Option(string value) => Regex.IsMatch(value, @"^[A-Za-z_]\w*$")
        ? $"OnlineModeSettings.{value}" : $"OnlineModeSettings[{LuaRoute.Quote(value)}]";

    private static string SettingPattern(string field) =>
        $"""\b{field}\s*=\s*(?:assert\(\s*)?OnlineModeSettings(?:\.(?<setting>\w+)|\[\s*"(?<setting>\w+)"\s*\])""";

    private static IEnumerable<string> ReferencedSettings(string text, string field) =>
        Regex.Matches(text, SettingPattern(field)).Select(match => match.Groups["setting"].Value);

    private static string EventKey(PublishMode mode, string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mode.Key + "\n" + name.Trim().ToUpperInvariant())))[..24];

    private static string RoutePath(string slug, string stem) => $@"routes\{slug}\mp_{stem}.lua";

    private static string? RouteStem(string entry, string slug, int id)
    {
        string prefix = Regex.Escape(LuaRoute.Quote($@"routes\{slug}\mp_")[..^1]);
        var match = Regex.Match(entry, $@"\brouteName\s*=\s*{prefix}(?<stem>{slug}{id}(?:_\d+)?)\.lua""",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["stem"].Value : null;
    }

    private static bool OwnsRoute(string content, string slug, int id, string stem, string name, string? legacyKey = null)
    {
        string path = Path.Combine(content, RoutePath(slug, stem));
        if (!File.Exists(path)) return false;
        string source = File.ReadAllText(path);
        if (legacyKey is not null) return source.StartsWith("-- Route Editor event " + legacyKey, StringComparison.Ordinal);
        return Regex.IsMatch(source, $@"(?im)^local name = {Regex.Escape(LuaRoute.Quote($"{name} [RE{id}]"))}\r?$") ||
            Regex.IsMatch(source, $@"(?im)^local name = {Regex.Escape(LuaRoute.Quote($"{name} [RE{id}] Start"))}\r?$");
    }

    internal static ExistingPublish? FindExisting(string install, PublishMode mode, string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        if (mode.Qualifying is { } qualifying) return FindExistingQualifying(install, qualifying, name);
        string content = ContentPath(install);
        string slug = mode.Key.Replace(" ", "");
        string path = Path.Combine(content, "missionsetupdata", slug + "missionsetupdata.lua");
        if (!File.Exists(path)) return null;
        string source = File.ReadAllText(path);
        string key = EventKey(mode, name);
        var legacy = LegacyBlock.Matches(source).FirstOrDefault(block => block.Groups[1].Value == key);
        if (legacy is not null)
        {
            int id = int.Parse(legacy.Groups[2].Value, CultureInfo.InvariantCulture);
            if (OwnsRoute(content, slug, id, slug + id, name, key)) return ReadOptions(legacy.Value, id, canUpdate: true);
        }
        var table = SetupTable.Match(source);
        if (!table.Success) return null;
        ExistingPublish? stock = null;
        string namedRoute = "routes[" + LuaRoute.Quote(name) + "]";
        string namedStart = "routes[" + LuaRoute.Quote(name + " Start") + "]";
        foreach (var entry in Entries(source, table.Index + table.Length - 1))
        {
            string body = source[entry.Start..entry.End];
            if (RouteStem(body, slug, entry.Id) is { } stem && OwnsRoute(content, slug, entry.Id, stem, name))
                return ReadOptions(body, entry.Id, canUpdate: true);
            if (stock is null && (body.Contains(namedRoute, StringComparison.OrdinalIgnoreCase) ||
                body.Contains(namedStart, StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(name, @"^[A-Za-z_]\w*$") &&
                Regex.IsMatch(body, $@"\broutes\.{Regex.Escape(name)}\b", RegexOptions.IgnoreCase)))
                stock = ReadOptions(body, entry.Id, canUpdate: false);
        }
        return stock;
    }

    private static ExistingPublish ReadOptions(string entry, int id, bool canUpdate)
    {
        int? Integer(string expression)
        {
            var values = Regex.Matches(entry, expression + @"\s*=\s*(?<value>-?\d+)(?![\w.])", RegexOptions.Multiline)
                .Select(match => int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out int value) ? (int?)value : null).Distinct().ToArray();
            return values.Length == 1 ? values[0] : null;
        }
        string? SettingValue(string property)
        {
            var values = ReferencedSettings(entry, property).Distinct(StringComparer.Ordinal).ToArray();
            return values.Length == 1 ? values[0] : null;
        }

        string radiusText = Regex.Match(entry, @"\btargetRadius\s*=\s*([-+\d.eE]+)").Groups[1].Value;
        double? radius = double.TryParse(radiusText, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value : null;
        int? laps = Integer(@"\bmpPureRaceLapCount") ?? Integer(@"\btotalLaps") ?? Integer(@"(?m)^\s*laps");
        return new(id, canUpdate, SettingValue("vehicleSet"), SettingValue("moods"),
            Integer(@"\btrafficSet"), Integer(@"\btrafficFrequency"), laps, radius, ReadZones(entry));
    }

    private static string ReadZones(string entry)
    {
        var match = Regex.Match(entry, @"\btrafficExclusion\s*=\s*\{");
        if (!match.Success) return "";
        int start = match.Index + match.Length - 1;
        string groups = entry[start..(CloseTable(entry, start) + 1)];
        const string number = @"([-+\d.eE]+)";
        var volumes = new Regex($@"position\s*=\s*vec\.vector\(\s*{number}\s*,\s*{number}\s*,\s*{number}\s*,\s*1\s*\)\s*,\s*length\s*=\s*{number}\s*,\s*width\s*=\s*{number}");
        var result = new List<string>();
        foreach (Match group in Regex.Matches(groups, @"\{\s*trigger\s*="))
        {
            string body = groups[group.Index..(CloseTable(groups, group.Index) + 1)];
            result.Add(string.Join(" | ", volumes.Matches(body)
                .Select(volume => string.Join(" ", volume.Groups.Cast<Group>().Skip(1).Select(part => part.Value)))));
        }
        return string.Join("\n", result.Where(line => line.Length > 0));
    }

    internal static int Publish(string install, PublishEvent item)
    {
        var mode = item.Mode;
        if (item.Traffic is { Id: >= 0, Variants: 1 } && item.Variant is null) item = item with { Variant = 0 };
        if (string.IsNullOrWhiteSpace(item.Name)) throw new InvalidDataException("Enter an event name.");
        if (string.IsNullOrWhiteSpace(item.Vehicle)) throw new InvalidDataException("Choose a vehicle set.");
        if (string.IsNullOrWhiteSpace(item.Mood)) throw new InvalidDataException("Choose a mood.");
        if (mode.Qualifying is { } qualifying) return PublishQualifying(install, item, qualifying);
        if (item.Traffic is null) throw new InvalidDataException("Choose a traffic preset or Off.");
        if (mode.Key == "pure race" && item.Laps is null) throw new InvalidDataException("Enter a lap count.");
        if (mode.Key == "rush down" && item.Radius is null) throw new InvalidDataException("Enter an objective radius.");
        if (item.Start[EntryKind.Checkpoints].Count < mode.Starts)
            throw new InvalidDataException($"The starting grid needs {mode.Starts} checkpoint(s).");
        if (mode.Geometry != "" && item.Course is null)
            throw new InvalidDataException("Choose a course document.");
        if (mode.Geometry != "bases" && item.Course is not null && ReferenceEquals(item.Course, item.Start))
            throw new InvalidDataException("Choose separate course and starting-grid documents.");
        if (mode.Geometry is "race" or "getaway" && item.Course![EntryKind.Checkpoints].Count < 2)
            throw new InvalidDataException("The course needs at least two checkpoints.");
        if (mode.Geometry is "race" or "lead" && item.Course![EntryKind.Roads].Count == 0)
            throw new InvalidDataException("Add the ordered roads to the course.");
        if (mode.Geometry == "bases" && item.Course![EntryKind.Arrows].Count != 3)
            throw new InvalidDataException("The course needs exactly three arrows for Base A, Base B, and the flag.");
        if (mode.Key == "sprint race" && (item.Target is null || item.Target[EntryKind.Roads].Count == 0 ||
            ReferenceEquals(item.Target, item.Course) || ReferenceEquals(item.Target, item.Start)))
            throw new InvalidDataException("Choose a separate Sprint Race target with finish roads.");
        if (item.Laps is < 0 or > 255 || item.Radius is { } radius && (!double.IsFinite(radius) || radius <= 0))
            throw new InvalidDataException("Use 0 to 255 laps and a positive objective radius.");
        if (item.Variant is { } variant && (item.Traffic is null || item.Traffic.Id < 0 || variant < 0 || variant >= item.Traffic.Variants))
            throw new InvalidDataException("Choose a valid traffic variant for the selected preset.");

        string zones = FormatZones(item.Zones);
        string content = ContentPath(install);
        string fileList = Path.Combine(content, "filelist.lua");
        using var publishLock = new FileStream(Path.Combine(content, ".route-editor-publish.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        string listing = File.ReadAllText(fileList);
        string slug = mode.Key.Replace(" ", "");
        string setupRelative = $@"missionsetupdata\{slug}missionsetupdata.lua";
        string setupPath = Path.Combine(content, setupRelative);
        string logicRelative = $@"logic\{slug}logic.lua";
        string logicPath = Path.Combine(content, logicRelative);
        string settingsRelative = $@"settings\{slug}additionalsettings.lua";
        string settingsPath = Path.Combine(content, settingsRelative);
        string typeName = mode.Key switch
        {
            "trail blazer" => "Trailblazer",
            "takedown" => "Takedown",
            _ => string.Concat(mode.Key.Split(' ').Select(CultureInfo.InvariantCulture.TextInfo.ToTitleCase))
        };
        string setupName = char.ToLowerInvariant(typeName[0]) + typeName[1..] + "MissionSetupData";
        string getter = $"get{typeName}CustomMissionSetupTable";
        string setup = File.Exists(setupPath) ? File.ReadAllText(setupPath) :
            NewModuleTable("missionSetupData", setupName, getter);
        string? logic = File.Exists(logicPath) ? File.ReadAllText(logicPath) : null;

        string key = EventKey(mode, item.Name);
        int? migrationSlot = null;
        if (LegacySupport.IsMatch(listing) || Listed(listing, "routeEditorPublished.lua"))
        {
            if (Listed(listing, "routeEditorPublished.lua"))
                throw new InvalidDataException("This install still loads the old published-event dispatcher. Roll back those publishes before using inline registration.");
            var oldEntries = Directory.EnumerateFiles(Path.GetDirectoryName(setupPath)!, "*missionsetupdata.lua")
                .SelectMany(file => LegacyBlock.Matches(File.ReadAllText(file)).Select(block => (File: file, Block: block))).ToArray();
            if (oldEntries.Any(entry => entry.Block.Groups[1].Value != key ||
                !entry.File.Equals(setupPath, StringComparison.OrdinalIgnoreCase)) || oldEntries.Length > 1)
                throw new InvalidDataException("This install contains other queued publishes. Roll them back before switching to inline registration.");
            if (oldEntries.Length == 1) migrationSlot = int.Parse(oldEntries[0].Block.Groups[2].Value, CultureInfo.InvariantCulture);
            setup = LegacyBlock.Replace(setup, "");
            listing = LegacyFiles.Replace(LegacySupport.Replace(listing, ""), "");
            listing = Regex.Replace(listing, @"(?m)^[ \t]+finishPublishedEvents\(\)[ \t]*\r?\n", "");
        }

        var table = SetupTable.Match(setup);
        if (!table.Success || !Regex.IsMatch(setup, $@"\breturn\s+{table.Groups[1].Value}\b"))
            throw new InvalidDataException($"Could not find the native setup table in {Path.GetFileName(setupPath)}.");
        if (logic is not null && !logic.Contains(getter, StringComparison.Ordinal))
            throw new InvalidDataException($"The existing {Path.GetFileName(logicPath)} does not load the native setup table.");

        int tableStart = table.Index + table.Length - 1;
        var entries = Entries(setup, tableStart);
        string PropPath(string stem) => $@"props\{stem}.lua";
        bool IsOwned(int id, string stem) => OwnsRoute(content, slug, id, stem, item.Name.Trim(), migrationSlot == id ? key : null);
        var prior = entries.Select(entry => (entry.Id, Stem: RouteStem(setup[entry.Start..entry.End], slug, entry.Id)))
            .Where(entry => entry.Stem is not null && IsOwned(entry.Id, entry.Stem)).ToArray();
        if (prior.Length > 1) throw new InvalidDataException("Several route entries already use this event name.");
        if (migrationSlot is { } migration && (!IsOwned(migration, slug + migration) || entries.Any(entry => entry.Id == migration)))
            throw new InvalidDataException("The queued event could not be matched to its route file and unused inline slot.");

        int stock = mode.Key switch
        {
            "pure race" => 9, "sprint race" => 25, "takedown" => 10, "trail blazer" => 7,
            "team circuit race" or "checkpoint rush" => 5, "rush down" or "circuit race" => 8, _ => 6
        };
        int index = migrationSlot ?? (prior.Length == 1 ? prior[0].Id : 0);
        string stem;
        if (index == 0)
        {
            index = stock + 1;
            while (index <= 255 && entries.Any(entry => entry.Id == index)) index++;
            if (index > 255) throw new InvalidDataException("There are no free route slots in the game's 8-bit event index.");
            stem = slug + index;
            for (int suffix = 2; File.Exists(Path.Combine(content, RoutePath(slug, stem))) ||
                File.Exists(Path.Combine(content, PropPath(stem))); suffix++)
                stem = $"{slug}{index}_{suffix}";
        }
        else stem = prior.Length == 1 ? prior[0].Stem! : slug + index;

        string indent = entries.FirstOrDefault()?.Indent ?? "\t";
        string body = indent.Contains('\t') ? "\t" : "  ";
        var (files, block, scripted) = BuildEventFiles(item, index, stem, zones, indent, body);
        string nextSetup = Upsert(setup, tableStart, index, block);

        var changes = new List<(string Path, string Contents)>();
        foreach (var file in files)
        {
            string path = Path.Combine(content, file.Relative);
            if (File.Exists(path) && !IsOwned(index, stem))
                throw new InvalidDataException($"'{file.Relative}' already exists and belongs to another event.");
            changes.Add((path, file.Contents));
        }
        changes.Add((setupPath, nextSetup));
        listing = AddListed(listing, files.Select(file => file.Relative), @"missionsetupdata\");
        listing = AddListed(listing, [setupRelative], @"logic\");

        bool nativeSettings = mode.Key is "pure race" or "sprint race" or "trail blazer";
        string settingsGetter = $"get{typeName}AdditionalSettings";
        if (scripted || File.Exists(settingsPath))
        {
            string group = stem + "Items";
            string settings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) :
                NewModuleTable("settings", slug + "AdditionalSettings", settingsGetter, indexed: true);
            var settingsTable = Regex.Match(settings, @"(?m)^[ \t]*local\s+\w+Settings\s*=\s*\{");
            if (!settingsTable.Success)
            {
                if (scripted) throw new InvalidDataException($"Could not find the additional settings table in {Path.GetFileName(settingsPath)}.");
            }
            else
            {
                int start = settingsTable.Index + settingsTable.Length - 1;
                var entry = Entries(settings, start).FirstOrDefault(candidate => candidate.Id == index);
                bool ours = entry is not null && settings[entry.Start..entry.End].Contains($"AbandonedVehicles.Spawn({group})", StringComparison.Ordinal);
                if (scripted)
                {
                    if (entry is not null && !ours) throw new InvalidDataException($"Route {index} already has additional settings.");
                    string settingsIndent = Entries(settings, start).FirstOrDefault()?.Indent ?? indent;
                    string pad = settingsIndent.Contains('\t') ? "\t" : "  ";
                    string settingsBlock = $"{settingsIndent}[{index}] = {{\n" +
                        $"{settingsIndent}{pad}preStartSettings = function() end,\n" +
                        $"{settingsIndent}{pad}startSettings = function()\n{settingsIndent}{pad}{pad}AbandonedVehicles.Spawn({group})\n{settingsIndent}{pad}end,\n" +
                        $"{settingsIndent}{pad}cleanUp = function()\n{settingsIndent}{pad}{pad}AbandonedVehicles.Clear()\n{settingsIndent}{pad}end,\n{settingsIndent}}},\n";
                    changes.Add((settingsPath, Upsert(settings, start, index, settingsBlock)));
                    listing = AddListed(listing, [settingsRelative], @"missionsetupdata\");
                }
                else if (ours)
                    changes.Add((settingsPath, settings.Remove(entry!.Start, entry.End - entry.Start)));
            }
        }

        if (logic is null)
        {
            logic = ModeLogic(mode, getter, restoreRotation: !nativeSettings && mode.Key is not ("takedown" or "tag"));
            changes.Add((logicPath, logic));
        }
        if (scripted && (!nativeSettings || !logic.Contains(settingsGetter, StringComparison.Ordinal)) &&
            !logic.Contains("local manageScriptedPlacements", StringComparison.Ordinal))
        {
            string next = logic.TrimEnd() + WithNewlines("\n\n" + ScriptedLogic(mode, getter, settingsGetter), logic);
            changes.RemoveAll(change => change.Path == logicPath);
            changes.Add((logicPath, next));
        }
        listing = AddListed(listing, [logicRelative], null);
        changes.Add((fileList, listing));
        Commit(changes);
        return index;
    }

    private sealed record TableEntry(int Id, int Start, int End, string Indent);

    private static int CloseTable(string source, int start)
    {
        int depth = 0;
        for (var token = TableTokens.Match(source, start); token.Success; token = token.NextMatch())
        {
            if (token.Value == "{") depth++;
            else if (token.Value == "}" && --depth == 0) return token.Index;
        }
        throw new InvalidDataException("A Lua setup table is missing its closing brace.");
    }

    private static List<TableEntry> Entries(string source, int start)
    {
        var entries = new List<TableEntry>();
        int end = CloseTable(source, start);
        int cursor = start + 1;
        while (true)
        {
            var match = NumericEntry.Match(source, cursor);
            if (!match.Success || match.Index >= end) break;
            int open = match.Index + match.Length - 1;
            // Each accepted match advances past its whole table, skipping its nested numeric keys.
            int close = CloseTable(source, open);
            int after = close + 1;
            while (after < end && source[after] is ' ' or '\t') after++;
            if (after < end && source[after] == ',') after++;
            if (after < end && source[after] == '\r') after++;
            if (after < end && source[after] == '\n') after++;
            int line = source.LastIndexOf('\n', match.Index - 1) + 1;
            string pad = source[line..match.Index];
            int id = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            if (pad.All(c => c is ' ' or '\t')) entries.Add(new(id, line, after, pad));
            cursor = after;
        }
        return entries;
    }

    private static string Upsert(string source, int start, int id, string entry)
    {
        entry = WithNewlines(entry, source);
        if (Entries(source, start).FirstOrDefault(item => item.Id == id) is { } old)
            return source.Remove(old.Start, old.End - old.Start).Insert(old.Start, entry);

        int end = CloseTable(source, start);
        int insert = source.LastIndexOf('\n', end - 1) + 1;
        if (insert <= start || !source[insert..end].All(c => c is ' ' or '\t'))
            throw new InvalidDataException("The native setup table must end on its own line.");
        int last = insert - 1;
        while (last > start && char.IsWhiteSpace(source[last])) last--;
        if (source[last] == '}')
        {
            source = source.Insert(last + 1, ",");
            insert++;
        }
        return source.Insert(insert, entry);
    }

    private static string NewModuleTable(string module, string table, string getter, bool indexed = false) =>
        $"module(\"customMPcontent.{module}\", package.seeall)\n\nlocal {table} = {{\n}}\n\n" +
        $"function {getter}({(indexed ? "routeIndex" : "")})\n\treturn {table}{(indexed ? "[routeIndex]" : "")}\nend\n";

    private static string WithNewlines(string text, string original) =>
        original.Contains("\r\n", StringComparison.Ordinal)
            ? text.Replace("\r\n", "\n").Replace("\n", "\r\n") : text;

    private static bool Listed(string listing, string file) =>
        FileLine.Matches(listing).Any(line => line.Groups["path"].Value.Equals(LuaRoute.Quote(file), StringComparison.OrdinalIgnoreCase));

    private static string AddListed(string listing, IEnumerable<string> files, string? before)
    {
        var end = FileListEnd.Match(listing);
        if (!end.Success || !listing.Contains("local fileList = {", StringComparison.Ordinal))
            throw new InvalidDataException("The ModularMP file list format is unfamiliar. No files were registered.");
        string entries = string.Concat(files.Where(file => !Listed(listing, file)).Select(file => $"    {LuaRoute.Quote(file)},\n"));
        if (entries.Length == 0) return listing;
        var anchor = before is null ? null : FileLine.Matches(listing).FirstOrDefault(line =>
            line.Groups["path"].Value.StartsWith(LuaRoute.Quote(before)[..^1], StringComparison.OrdinalIgnoreCase));
        if (anchor is not null) return listing.Insert(anchor.Index, WithNewlines(entries, listing));
        int last = end.Index - 1;
        while (last >= 0 && char.IsWhiteSpace(listing[last])) last--;
        if (last < 0 || listing[last] is not (',' or '"'))
            throw new InvalidDataException("Could not identify the last ModularMP file entry.");
        if (listing[last] == '"') listing = listing.Insert(last + 1, ",");
        return FileListEnd.Replace(listing, match => WithNewlines(entries, listing) + match.Value, 1);
    }

    private sealed record EventFile(string Relative, string Contents);

    private static (List<EventFile> Files, string Setup, bool Scripted) BuildEventFiles(PublishEvent item,
        int index, string propName, string zones, string indent, string pad)
    {
        string slug = item.Mode.Key.Replace(" ", "");
        string routePath = $@"routes\{slug}\mp_{propName}.lua";
        string name = item.Name.Trim() + $" [RE{index}]";
        string startName = name + " Start", targetName = name + " Target";
        string Q(string value) => LuaRoute.Quote(value);

        var props = new[] { item.Start, item.Course, item.Target }.OfType<RouteDocument>().Distinct()
            .SelectMany(route => route.Entries<RouteProp>(EntryKind.Props)).ToArray();
        var scripted = new[] { item.Start, item.Course, item.Target }.OfType<RouteDocument>().Distinct()
            .SelectMany(route => route.Entries<MatrixPlacement>(EntryKind.Scripted)).ToArray();
        var files = new List<EventFile>();
        if (props.Length > 0 || scripted.Length > 0)
        {
            string propData = props.Length > 0 ? LuaRoute.WriteNamedProps(propName, props) : "";
            string placements = scripted.Length > 0 ? LuaRoute.WriteNamedScripted(propName + "Items", scripted) : "";
            files.Add(new($@"props\{propName}.lua", propData + placements));
        }

        var documents = new List<(RouteDocument Route, string Name)>();
        void AddRoute(RouteDocument original, string routeName)
        {
            var copy = new RouteDocument();
            foreach (var kind in new[] { EntryKind.Checkpoints, EntryKind.Roads, EntryKind.Arrows })
                copy[kind].AddRange(original[kind]);
            documents.Add((copy, routeName));
        }
        if (item.Course is { } course) AddRoute(course, name);
        AddRoute(item.Start, startName);
        if (item.Target is { } target) AddRoute(target, targetName);
        files.Add(new(routePath, LuaRoute.WriteAll(documents)));

        string grid = $"routes[{Q(startName)}].checkpoints";
        string route = $"routes[{Q(name)}]";
        string mode = item.Mode.Key;
        string stock = $"cardSystem.logic.missionSetupData[{Q(item.Mode.MissionType)}].spawnPositions[1]";
        int a = mode is "takedown" or "rush down" ? 2 : 1;
        string field = indent + pad, inner = field + pad;
        var setup = new StringBuilder($"{indent}[{index}] = {{\n");
        void Spawn(string property, string value) => setup.AppendLine($"{inner}spawnPosition.{property} = {value}");
        void Field(string property, string value) => setup.AppendLine($"{inner}{property} = {value},");
        setup.AppendLine($"{field}buildSpawnPositionFunctions = function(spawnPosition)");
        if (item.Mode.Geometry == "race") Spawn("roads", route + ".roads");
        if (item.Mode.Geometry == "race") Spawn("arrows", route + ".arrows");
        if (item.Mode.Geometry is "race" or "getaway") Spawn("route", route + ".checkpoints");
        Spawn("target", mode switch
        {
            "rush down" => $"{grid}[3].position",
            "tug of war" => route + ".arrows[3].position",
            _ => $"{grid}[1].position"
        });
        Spawn("positionA", $"{grid}[{a}].position");
        Spawn("headingA", $"{grid}[{a}].heading");
        if (item.Mode.Starts > 1 && mode != "burning rubber")
        {
            int b = a == 1 ? 2 : 1;
            Spawn("positionB", $"{grid}[{b}].position");
            Spawn("headingB", $"{grid}[{b}].heading");
        }

        switch (mode)
        {
            case "pure race":
                int laps = item.Laps!.Value;
                setup.AppendLine($"{inner}cardSystem.logic.mpPureRaceLapCount = {laps}");
                setup.AppendLine($"{inner}cardSystem.formattedMissionData[\"MP pure race\"].challenge.settings.totalLaps = {laps}");
                break;
            case "sprint race":
                Spawn("endTargetRoads", $"routes[{Q(targetName)}].roads");
                break;
            case "burning rubber":
                Spawn("targetScore", $"#{route}.checkpoints");
                break;
            case "rush down":
                Spawn("targetScore", "cardSystem.logic.mpRushdownScore");
                break;
            case "tug of war":
                Spawn("baseA", route + ".arrows[1].position");
                Spawn("baseB", route + ".arrows[2].position");
                Spawn("targetScore", "cardSystem.logic.flagCapsToWin");
                break;
        }

        setup.AppendLine($"{field}end,");
        setup.AppendLine($"{field}spawnPositions = {{");
        Field("routeName", Q(routePath));
        if (props.Length > 0) Field("propData", $"{{name = {Q(propName)}}}");
        string vehicleSet = Option(item.Vehicle!);
        string trafficSet = item.Traffic!.Id.ToString(CultureInfo.InvariantCulture);
        string? trafficFrequency = item.Variant?.ToString(CultureInfo.InvariantCulture);
        if (mode is "trail blazer" or "tag")
        {
            setup.AppendLine($"{inner}frequenceAndVehicles = {{");
            for (int i = 1; i <= 3; i++)
                setup.AppendLine($"{inner}{pad}[{i}] = {{vehicleSet = {vehicleSet}, trafficSet = {trafficSet}, trafficFrequency = {trafficFrequency ?? "nil"}}},");
            setup.AppendLine($"{inner}}},");
        }
        else
        {
            Field("vehicleSet", vehicleSet);
            Field("trafficSet", trafficSet);
            if (trafficFrequency is not null) Field("trafficFrequency", trafficFrequency);
        }
        Field("moods", Option(item.Mood!));
        if (mode is "takedown" or "trail blazer" or "tag") Field("missionVehicle", stock + ".missionVehicle");
        if (mode == "takedown") Field("cop", stock + ".cop");
        if (mode == "rush down") Field("targetRadius", LuaRoute.Number(item.Radius!.Value));
        if (zones != "nil") Field("trafficExclusion", zones);
        if (mode == "trail blazer") Field("modeRouteName", Q(name));
        if (mode == "burning rubber")
        {
            Field("flagOne", $"{grid}[2].position");
            Field("flagTwo", $"{grid}[3].position");
        }
        setup.AppendLine($"{field}}}");
        setup.AppendLine($"{indent}}},");
        return (files, setup.ToString(), scripted.Length > 0);
    }

    private static string ModeLogic(PublishMode mode, string getter, bool restoreRotation)
    {
        string mission = LuaRoute.Quote(mode.MissionType);
        string online = LuaRoute.Quote(mode.MissionName);
        string source = $$"""
local setupTable = customMPcontent.missionSetupData.{{getter}}()
local missionSetup = cardSystem.logic.missionSetupData[{{mission}}]

local function includeCustomRoutes(indices)
    local added, seen = {}, {}
    for _, id in pairs(indices) do seen[id] = true end
    for routeIndex in pairs(setupTable) do
        if not seen[routeIndex] then added[#added + 1] = routeIndex end
    end
    table.sort(added)
    for _, id in ipairs(added) do indices[#indices + 1] = id end
end

for routeIndex, setupData in pairs(setupTable) do
    missionSetup.buildSpawnPositionFunctions[routeIndex] = setupData.buildSpawnPositionFunctions
    missionSetup.spawnPositions[routeIndex] = setupData.spawnPositions
end
includeCustomRoutes(missionSetup.usableRouteIndicies)

""";
        if (!restoreRotation) return source;
        return source + "\n" + $$"""
local onlineLaunch = gameStatus.launchEvents.Online
gameStatus.launchEvents.Online = function(...)
    onlineLaunch(...)
    local challenge = cardSystem.createMission({{online}})
    includeCustomRoutes(challenge.usableRouteIndicies)
end

""";
    }

    private static string ScriptedLogic(PublishMode mode, string getter, string settingsGetter) => $$"""
local manageScriptedPlacements = customMPcontent.missionSetupData.{{getter}}()
local _, missionFunctions = cardSystem.createMission({{LuaRoute.Quote(mode.MissionName)}})
local missionStart, missionEnd = missionFunctions.missionStart, missionFunctions.missionEnd

missionFunctions.missionStart = function(instance)
    if missionStart then missionStart(instance) end
    local index = instance.networkVars.routeIndex
    local settings = manageScriptedPlacements[index] and customMPcontent.settings.{{settingsGetter}}(index)
    if settings and not instance.customScriptedSettings then
        settings.startSettings()
        instance.customScriptedSettings = settings
    end
end

missionFunctions.missionEnd = function(instance)
    if instance.customScriptedSettings then
        instance.customScriptedSettings.cleanUp()
        instance.customScriptedSettings = nil
    end
    if missionEnd then missionEnd(instance) end
end

""";

    private static string FormatZones(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "nil";
        string Volume(string raw)
        {
            var fields = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var values = new double[5];
            if (fields.Length != values.Length || fields.Where((field, i) =>
                    !double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                    !double.IsFinite(values[i])).Any() || values[3] <= 0 || values[4] <= 0)
                throw new InvalidDataException("Each traffic rectangle needs X Y Z Length Width, with positive dimensions.");
            return $"{{position = {LuaRoute.Position(new(values[0], values[1], values[2]))}, length = {LuaRoute.Number(values[3])}, width = {LuaRoute.Number(values[4])}}}";
        }
        var groups = new List<string>();
        foreach (string row in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] rectangles = row.Split('|');
            if (rectangles.Length < 2)
                throw new InvalidDataException("Each traffic group needs a release trigger and at least one exclusion rectangle separated by |.");
            groups.Add($"{{trigger = {Volume(rectangles[0])}, exclusions = {{{string.Join(", ", rectangles.Skip(1).Select(Volume))}}}}}");
        }
        return "{" + string.Join(", ", groups) + "}";
    }

    private static void Commit(IEnumerable<(string Path, string Contents)> changes)
    {
        var written = new Stack<(string Path, byte[]? Original)>();
        try
        {
            foreach (var (path, contents) in changes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
                AtomicWrite(path, Encoding.UTF8.GetBytes(contents));
                written.Push((path, original));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                foreach (var (path, original) in written)
                {
                    if (original is null) File.Delete(path);
                    else AtomicWrite(path, original);
                }
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Publishing failed and the previous files could not all be restored.", new AggregateException(exception, rollback));
            }
            throw;
        }
    }

    private static void AtomicWrite(string path, byte[] value)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(pending, value);
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

}
