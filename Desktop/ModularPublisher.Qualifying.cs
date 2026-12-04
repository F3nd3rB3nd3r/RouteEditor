using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DsfRouteEditor;

internal sealed record QualifyingType(string Script, string PoolKey, string Title, string RouteFolder, bool Stock,
    bool SplitGrid = false, bool SeparateTarget = false)
{
    internal string Slug => "qualifying_" + RouteFolder;
    internal string RelativeScript => $@"qualifying\{Script}.lua";
}

internal static partial class ModularPublisher
{
    internal static IReadOnlyList<PublishMode> QualifyingModes { get; } =
    [
        Qualifying("Alleyway Rush", "alleyway", "Alleyway"),
        Qualifying("Barrel Roll", "barrelroll", "Barrel roll"),
        Qualifying("Drift", "drift", "Drift", stock: true),
        Qualifying("Driver Madness", "drivermadness", "Driver Madness", splitGrid: true),
        Qualifying("Fiat Hunt", "fiathunt", "Fiat hunt"),
        Qualifying("Highway Rush", "highwayrush", "Highway rush"),
        Qualifying("Jump", "jump", "Air", poolKey: "jump", stock: true),
        Qualifying("Drive Far", "marathon", "Drive far", poolKey: "Marathon", routeFolder: "distance", stock: true),
        Qualifying("Overtake Cars", "overtake", "Overtake cars", poolKey: "overtake", stock: true),
        Qualifying("Prop Smasher", "propsmasher", "Prop Smasher"),
        Qualifying("Ramp Truck Rodeo", "ramptruckrodeo", "Ramp Truck Rodeo"),
        Qualifying("Smash Props", "smash", "Smash props", poolKey: "Smash", routeFolder: "props",
            stock: true, splitGrid: true, separateTarget: true)
    ];

    private static PublishMode Qualifying(string label, string script, string title, string? poolKey = null,
        string? routeFolder = null, bool stock = false, bool splitGrid = false, bool separateTarget = false)
    {
        string notes = splitGrid
            ? "Place two or four grid checkpoints, one for each spawn group."
            : "Checkpoint 1 sets the starting position and heading.";
        if (separateTarget) notes += " You can add one final checkpoint for the target location.";
        return new($"Qualifying: {label}", "qualifying " + script, splitGrid ? 2 : 1, "", notes)
        {
            Qualifying = new(script, poolKey ?? title, title, routeFolder ?? script, stock, splitGrid, separateTarget)
        };
    }

    private sealed record QualifyingLayout(int Rotation, int? Areas, int? Builds, string Pool);
    private sealed record QualifyingArea(int Id, int Start, int End, string Indent);

    private static string WithoutLuaComments(string source) =>
        TableTokens.Replace(source, match => match.Value.StartsWith("--", StringComparison.Ordinal)
            ? Regex.Replace(match.Value, @"[^\r\n]", " ") : match.Value);

    private static QualifyingLayout QualifyingLayoutOf(string source, QualifyingType mode)
    {
        string code = WithoutLuaComments(source);
        string title = Regex.Escape(LuaRoute.Quote(mode.Title));
        string faceOff = $@"faceOffData(?:\.{Regex.Escape(mode.Title)}|\[\s*{title}\s*\])";
        var rotation = Regex.Match(code, $@"(?m)^[ \t]*{faceOff}\.usableRouteIndicies\s*=\s*\{{");
        if (!rotation.Success)
            throw new InvalidDataException($"Could not find the {mode.Title} Qualifying rotation table.");

        string key = LuaRoute.Quote(mode.PoolKey);
        string pool = $"faceOffSystem.faceOffPool[{key}].settings";
        if (mode.Stock) return new(rotation.Index + rotation.Length - 1, null, null, pool);

        var register = Regex.Match(code, $@"\bfaceOffSystem\.registerFaceOff\(\s*{Regex.Escape(key)}\s*,\s*\{{");
        if (!register.Success)
            throw new InvalidDataException($"Could not find the installed {mode.Title} Qualifying definition.");
        int settingsStart = register.Index + register.Length - 1;
        string settings = code[settingsStart..CloseTable(code, settingsStart)];
        int Table(string name)
        {
            var match = Regex.Match(settings, $@"(?m)^[ \t]*{name}\s*=\s*\{{");
            if (!match.Success) throw new InvalidDataException($"The {mode.Title} definition has no {name} table.");
            return settingsStart + match.Index + match.Length - 1;
        }
        return new(rotation.Index + rotation.Length - 1, Table("areas"), Table("areaBuildFunctions"), pool);
    }

    private static IReadOnlyList<QualifyingArea> QualifyingAreas(string source, QualifyingLayout layout)
    {
        if (layout.Areas is { } start)
            return Entries(source, start).Select(e => new QualifyingArea(e.Id, e.Start, e.End, e.Indent)).ToArray();

        return Regex.Matches(WithoutLuaComments(source),
                $@"(?m)^(?<indent>[ \t]*){Regex.Escape(layout.Pool)}\.areas\[(?<id>\d+)\]\s*=\s*\{{")
            .Select(match =>
            {
                int end = CloseTable(source, match.Index + match.Length - 1) + 1;
                return new QualifyingArea(int.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture),
                    match.Index, end, match.Groups["indent"].Value);
            }).ToArray();
    }

    private static Match QualifyingBuild(string source, QualifyingLayout layout, int id)
    {
        string code = WithoutLuaComments(source);
        string prefix = layout.Builds is null ? Regex.Escape(layout.Pool) + @"\.areaBuildFunctions" : "";
        var regex = new Regex($@"(?ms)^[ \t]*{prefix}\[{id}\][ \t]*=[ \t]*function\s*\([^\r\n]*\)[^\r\n]*\r?\n.*?^[ \t]*end[ \t]*,?[ \t]*(?:\r?\n|\z)");
        var match = regex.Match(code, layout.Builds is { } start ? start + 1 : 0);
        return layout.Builds is { } open && match.Success && match.Index >= CloseTable(source, open)
            ? Match.Empty : match;
    }

    private static (int LastIndex, HashSet<int> Slots) ReadQualifyingRotation(string source, int start)
    {
        string body = WithoutLuaComments(source[(start + 1)..CloseTable(source, start)]);
        int nextIndex = 0;
        var slots = new HashSet<int>();
        foreach (string field in body.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(field, @"^(?:\[(\d+)\]\s*=\s*)?(\d+)$");
            int index = ++nextIndex;
            if (!match.Success || (match.Groups[1].Success && match.Groups[1].Value != index.ToString(CultureInfo.InvariantCulture)) ||
                !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int slot) ||
                !slots.Add(slot))
                throw new InvalidDataException("The Qualifying rotation must contain sequential, unique area indices.");
        }
        return (nextIndex, slots);
    }

    private static string AppendQualifyingRow(string source, int start, string row)
    {
        int end = CloseTable(source, start);
        int line = source.LastIndexOf('\n', end - 1) + 1;
        if (line <= start)
        {
            if (string.IsNullOrWhiteSpace(source[(start + 1)..end]))
                return source.Insert(end, WithNewlines("\n" + row, source));
            throw new InvalidDataException("The Qualifying table must have its closing brace on a separate line.");
        }
        if (!string.IsNullOrWhiteSpace(source[line..end]))
            throw new InvalidDataException("The Qualifying table must have its closing brace on a separate line.");
        string body = WithoutLuaComments(source[(start + 1)..line]).TrimEnd();
        if (body.Length > 0 && !body.EndsWith(','))
        {
            source = source.Insert(start + 1 + body.Length, ",");
            line++;
        }
        return source.Insert(line, WithNewlines(row, source));
    }

    private static string? QualifyingStem(string area, QualifyingType mode)
    {
        string prefix = Regex.Escape(LuaRoute.Quote($@"routes\{mode.Slug}\mp_")[..^1]);
        var match = Regex.Match(area, $@"\brouteName\s*=\s*{prefix}(?<stem>{mode.Slug}\d+(?:_\d+)?)\.lua""",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["stem"].Value : null;
    }

    private static ExistingPublish? FindExistingQualifying(string install, QualifyingType mode, string name)
    {
        string content = ContentPath(install);
        string path = Path.Combine(content, mode.RelativeScript);
        if (!File.Exists(path)) return null;
        string source = File.ReadAllText(path);
        var layout = QualifyingLayoutOf(source, mode);
        ExistingPublish? installed = null;
        foreach (var area in QualifyingAreas(source, layout))
        {
            string body = source[area.Start..area.End];
            bool owned = QualifyingStem(body, mode) is { } stem && OwnsRoute(content, mode.Slug, area.Id, stem, name);
            if (!owned)
            {
                var build = QualifyingBuild(source, layout, area.Id);
                if (installed is not null || !build.Success ||
                    !build.Value.Contains($"routes[{LuaRoute.Quote(name)}]", StringComparison.OrdinalIgnoreCase)) continue;
            }

            var points = Regex.Match(body, @"\bmaxPoints\s*=\s*(\d+)\b");
            var result = ReadOptions(body, area.Id, owned) with
            {
                MaxPoints = points.Success && int.TryParse(points.Groups[1].Value, out int max) ? max : null
            };
            if (owned) return result;
            installed = result;
        }
        return installed;
    }

    private static int PublishQualifying(string install, PublishEvent item, QualifyingType mode)
    {
        if (item.MaxPoints is not (> 0 and < 8388606))
            throw new InvalidDataException("Enter a positive whole number for max points.");
        int count = item.Start[EntryKind.Checkpoints].Count;
        int grids = mode.SplitGrid && mode.SeparateTarget && (count is 3 or 5) ? count - 1 : count;
        if ((!mode.SplitGrid && count == 0) || (mode.SplitGrid && grids is not (2 or 4)))
            throw new InvalidDataException(item.Mode.Notes);
        if (!mode.SplitGrid) grids = 1;
        if (item.Start[EntryKind.Scripted].Count != 0)
            throw new InvalidDataException("Qualifying publishing supports regular props. Remove scripted placements from the selected document.");

        string content = ContentPath(install);
        using var publishLock = new FileStream(Path.Combine(content, ".route-editor-publish.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        string fileList = Path.Combine(content, "filelist.lua");
        string listing = File.ReadAllText(fileList);
        string path = Path.Combine(content, mode.RelativeScript);
        string title = LuaRoute.Quote(mode.Title);
        string source = File.Exists(path) ? File.ReadAllText(path) : mode.Stock
            ? $"faceOffData = faceOffData or {{}}\nfaceOffData[{title}] = faceOffData[{title}] or {{}}\n" +
              $"faceOffData[{title}].usableRouteIndicies = {{\n  [1] = 1,\n  [2] = 2,\n  [3] = 3\n}}\n"
            : throw new InvalidDataException($"Install the existing {mode.Title} Qualifying definition first.");
        var layout = QualifyingLayoutOf(source, mode);
        var areas = QualifyingAreas(source, layout);
        var rotation = ReadQualifyingRotation(source, layout.Rotation);
        string name = item.Name.Trim();

        var owned = areas.Select(area => (Area: area, Stem: QualifyingStem(source[area.Start..area.End], mode)))
            .Where(item => item.Stem is { } stem && OwnsRoute(content, mode.Slug, item.Area.Id, stem, name)).ToArray();
        if (owned.Length > 1) throw new InvalidDataException("Several Qualifying areas already use this event name.");
        int index = owned.Length == 1 ? owned[0].Area.Id
            : Math.Max(mode.Stock ? 3 : 0, areas.Select(area => area.Id).Concat(rotation.Slots).DefaultIfEmpty().Max()) + 1;
        if (index is < 1 or > 255) throw new InvalidDataException("There are no free Qualifying area indices.");

        string stem = owned.Length == 1 ? owned[0].Stem! : mode.Slug + index.ToString("00", CultureInfo.InvariantCulture);
        string PropName(string routeStem) => routeStem.Replace("qualifying_", "qualifying", StringComparison.Ordinal);
        string PropPath(string key) => $@"props\{PropName(key)}.lua";
        if (owned.Length == 0)
        {
            string candidate = stem;
            for (int suffix = 2; File.Exists(Path.Combine(content, RoutePath(mode.Slug, stem))) ||
                File.Exists(Path.Combine(content, PropPath(stem))); suffix++)
                stem = $"{candidate}_{suffix}";
        }

        string routePath = RoutePath(mode.Slug, stem);
        string routeName = $"{name} [RE{index}]";
        var route = new RouteDocument();
        foreach (var kind in new[] { EntryKind.Checkpoints, EntryKind.Roads, EntryKind.Arrows })
            route[kind].AddRange(item.Start[kind]);
        var props = item.Start.Entries<RouteProp>(EntryKind.Props).ToArray();
        var changes = new List<(string Path, string Contents)> { (Path.Combine(content, routePath), LuaRoute.Write(route, routeName)) };
        var routeFiles = new List<string> { routePath };
        if (props.Length > 0)
        {
            string relative = PropPath(stem);
            changes.Add((Path.Combine(content, relative), LuaRoute.WriteNamedProps(PropName(stem), props)));
            routeFiles.Add(relative);
        }

        string indent = layout.Areas is null ? "" : areas.FirstOrDefault()?.Indent ?? "    ";
        string pad = indent.Contains('\t') ? "\t" : "  ";
        string key = $"[{index}]";
        string areaPrefix = mode.Stock ? layout.Pool + ".areas" : "";
        var settings = new StringBuilder($"{indent}{areaPrefix}{key} = {{\n");
        void Field(string field, string value) => settings.Append($"{indent}{pad}{field} = {value},\n");
        Field("routeName", LuaRoute.Quote(routePath));
        Field("vehicleSet", Option(item.Vehicle!));
        Field("moods", Option(item.Mood!));
        Field("maxPoints", item.MaxPoints!.Value.ToString(CultureInfo.InvariantCulture));
        if (mode.SplitGrid) Field("gridStyle", grids == 2 ? "3" : "6");
        if (props.Length > 0)
            Field("propData", mode.SeparateTarget
                ? $"{{name = {LuaRoute.Quote(PropName(stem))}, smashIcon = false, minimapIcon = true}}"
                : $"{{name = {LuaRoute.Quote(PropName(stem))}}}");
        settings.Append($"{indent}}}{(mode.Stock ? "" : ",")}\n");

        if (layout.Areas is { } areasStart)
            source = Upsert(source, areasStart, index, settings.ToString());
        else if (owned.Length == 1)
        {
            var area = owned[0].Area;
            source = source.Remove(area.Start, area.End - area.Start)
                .Insert(area.Start, WithNewlines(settings.ToString().TrimEnd('\n'), source));
        }
        else source = source.TrimEnd() + WithNewlines("\n\n" + settings, source);

        layout = QualifyingLayoutOf(source, mode);
        string buildPrefix = mode.Stock ? layout.Pool + ".areaBuildFunctions" : "";
        string checkpoints = $"routes[{LuaRoute.Quote(routeName)}].checkpoints";
        var builder = new StringBuilder($"{indent}{buildPrefix}{key} = function(area)\n");
        int target = mode.SeparateTarget && count > grids ? count : 1;
        builder.Append($"{indent}{pad}area.target = {checkpoints}[{target}].position\n");
        for (int i = 1; i <= grids; i++)
        {
            char slot = (char)('A' + i - 1);
            builder.Append($"{indent}{pad}area.position{slot} = {checkpoints}[{i}].position\n");
            builder.Append($"{indent}{pad}area.heading{slot} = {checkpoints}[{i}].heading\n");
        }
        builder.Append($"{indent}end{(mode.Stock ? "" : ",")}\n");
        var priorBuild = QualifyingBuild(source, layout, index);
        if (priorBuild.Success)
        {
            if (owned.Length == 0) throw new InvalidDataException($"Qualifying area {index} already has a spawn builder.");
            source = source.Remove(priorBuild.Index, priorBuild.Length)
                .Insert(priorBuild.Index, WithNewlines(builder.ToString(), source));
        }
        else if (layout.Builds is { } buildsStart)
            source = AppendQualifyingRow(source, buildsStart, builder.ToString());
        else source = source.TrimEnd() + WithNewlines("\n\n" + builder, source);

        if (!rotation.Slots.Contains(index))
            source = AppendQualifyingRow(source, layout.Rotation, $"  [{rotation.LastIndex + 1}] = {index},\n");

        listing = AddListed(listing, routeFiles, @"qualifying\");
        listing = AddListed(listing, [mode.RelativeScript], @"missionsetupdata\");
        changes.Add((path, source));
        changes.Add((fileList, listing));
        Commit(changes);
        return index;
    }
}
