using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DsfRouteEditor;

// Reads the literal data emitted by both route editors without running Lua.
internal static class LuaRoute
{
    internal static RouteDocument Read(string source)
    {
        var documents = ReadAll(source);
        return documents.Count == 1 ? documents[0] : throw new InvalidDataException("This file contains several routes.");
    }

    internal static IReadOnlyList<RouteDocument> ReadAll(string source) => new Reader(source).Documents();

    internal static IReadOnlyDictionary<string, List<RouteEntry>> ReadPropGroups(string source) =>
        new Reader(source).PropGroups();

    internal static List<RouteEntry>? ReadScriptedGroup(string source, string key) =>
        new Reader(source).ScriptedGroup(key);

    internal static string WriteAll(IEnumerable<(RouteDocument Route, string Name)> routes) =>
        string.Join("\n", routes.Select(entry => Write(entry.Route, entry.Name)));

    internal static string Write(RouteDocument route, string name)
    {
        var output = new StringBuilder();
        output.AppendLine("routes = routes or {}");
        output.AppendLine($"local name = {Quote(name)}");
        output.AppendLine("routes[name] = {");
        output.AppendLine("  checkpoints = {");
        foreach (var entry in route.Entries<Checkpoint>(EntryKind.Checkpoints))
        {
            string road = entry.RoadName.Length == 0 ? "" : $", roadName = {Quote(entry.RoadName)}";
            string metadata = OptionalNumber("roadWidth", entry.RoadWidth) + OptionalNumber("displayWidth", entry.DisplayWidth)
                + OptionalNumber("distance", entry.Distance);
            output.AppendLine($"    {{position = {Position(entry.Position)}, heading = {Number(entry.Heading)}{road}{metadata}}},");
        }
        output.AppendLine("  },");
        output.AppendLine("  roads = {");
        foreach (var entry in route.Entries<RouteRoad>(EntryKind.Roads))
        {
            string metadata = OptionalNumber("roadWidth", entry.RoadWidth) + OptionalNumber("displayWidth", entry.DisplayWidth);
            output.AppendLine($"    {{road = {Quote(entry.Name)}, direction = \"{(entry.Against ? "against" : "with")}\"{metadata}}},");
        }
        output.AppendLine("  },");
        output.AppendLine("  arrows = {");
        foreach (var entry in route.Entries<RouteArrow>(EntryKind.Arrows))
        {
            string range = OptionalNumber("checkpointStart", entry.CheckpointStart) + OptionalNumber("checkpointEnd", entry.CheckpointEnd);
            string horizontal = entry.HorizontalArrow is { } value ? $", horizontalArrow = {(value ? "true" : "false")}" : "";
            output.AppendLine($"    {{position = {Position(entry.Position)}, heading = {Number(entry.Heading)}, modelId = {entry.ModelId}{range}{horizontal}}},");
        }
        output.AppendLine("  }");
        output.AppendLine("}");
        if (route[EntryKind.Props].Count > 0 || route.PropGroupKey is not null)
        {
            string key = route.PropGroupKey is null ? "name" : Quote(route.PropGroupKey);
            output.Append(WritePropGroup(key, route.Entries<RouteProp>(EntryKind.Props)));
        }
        if (route.ScriptedGroupKey is { } scriptedKey)
            output.Append(WriteNamedScripted(scriptedKey, route.Entries<MatrixPlacement>(EntryKind.Scripted)));
        return output.ToString().Replace("\r\n", "\n");
    }

    private static string OptionalNumber(string field, double? value) =>
        value is { } number ? $", {field} = {Number(number)}" : "";

    internal static string WriteNamedScripted(string key, IEnumerable<MatrixPlacement> placements)
    {
        var output = new StringBuilder();
        output.AppendLine($"{key} = {{ Items = {{");
        foreach (var entry in placements)
        {
            string matrix = $"matrix = vec.matrix({string.Join(", ", entry.Matrix.Select(Number))})";
            if (entry is ScriptedVehicle vehicle)
            {
                string siren = vehicle.Siren is null ? "" : $", siren = {vehicle.Siren}";
                output.AppendLine($"  {{type = \"EditorVehicle\", group = {Quote(vehicle.Group)}, damage = {Number(vehicle.Damage)}{siren}, {matrix}}},");
            }
            else
            {
                var prop = (ScriptedProp)entry;
                string low = ((uint)prop.Model).ToString(CultureInfo.InvariantCulture);
                string high = (prop.Model >> 32).ToString(CultureInfo.InvariantCulture);
                output.AppendLine($"  {{type = \"RuntimeProp\", name = {Quote(prop.Name)}, low = {Quote(low)}, high = {Quote(high)}, {matrix}}},");
            }
        }
        return output.AppendLine("} }").ToString();
    }

    internal static string WriteNamedProps(string name, IEnumerable<RouteProp> props) =>
        WritePropGroup(Quote(name), props);

    private static string WritePropGroup(string key, IEnumerable<RouteProp> props)
    {
        var output = new StringBuilder();
        output.AppendLine("missionProps = missionProps or {}");
        output.AppendLine($"missionProps[{key}] = {{");
        foreach (var prop in props)
            output.AppendLine($"  {{name = {Quote(prop.Name)}, matrix = vec.matrix({string.Join(", ", prop.Matrix.Select(Number))})}},");
        return output.AppendLine("}").ToString();
    }

    internal static string Position(WorldPoint point) =>
        $"vec.vector({Number(point.X)}, {Number(point.Y)}, {Number(point.Z)}, 1)";

    internal static string Number(double number) => number.ToString("R", CultureInfo.InvariantCulture);

    internal static string Quote(string value)
    {
        var text = new StringBuilder("\"");
        foreach (char character in value)
        {
            if (character is '"' or '\\') text.Append('\\').Append(character);
            else if (character < 32 || character == 127)
                text.Append('\\').Append(((int)character).ToString("D3", CultureInfo.InvariantCulture));
            else text.Append(character);
        }
        return text.Append('"').ToString();
    }

    private sealed class Reader
    {
        private static readonly Regex TokenPattern = new(
            """\G(?:\s+|--[^\r\n]*|(?<token>"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*'|[A-Za-z_][A-Za-z_0-9]*|[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?|[{}\[\](),=;.]))""");
        private readonly string source;
        private int offset;
        private int tokenOffset;
        private string token = "";

        internal Reader(string source)
        {
            this.source = source.TrimStart('\uFEFF');
            Advance();
        }

        internal IReadOnlyList<RouteDocument> Documents()
        {
            bool sawRoutes = Take("routes");
            bool guard = sawRoutes && Take("=");
            if (guard) Expect("routes", "or", "{", "}");
            if (guard && token == "local")
            {
                var documents = new List<RouteDocument> { TableDocument() };
                while (token != "")
                {
                    Expect("routes", "=", "routes", "or", "{", "}");
                    documents.Add(TableDocument());
                }
                if (documents.Select(route => route.Name).Distinct(StringComparer.Ordinal).Count() != documents.Count)
                    throw Error("Duplicate route name.");
                return documents;
            }
            return IndexedDocuments(sawRoutes && !guard);
        }

        private RouteDocument TableDocument()
        {
            Expect("local", "name", "=");
            var route = new RouteDocument { Name = ReadString() };
            Expect("routes", "[", "name", "]", "=", "{");
            var sections = new HashSet<EntryKind>();
            while (!Take("}"))
            {
                var section = ReadToken();
                var kind = Section(section);
                if (!sections.Add(kind)) throw Error($"Duplicate section '{section}'.");
                Expect("=");
                Entries(route[kind], kind);
                if (token != "}") Separator();
            }
            if (Take("missionProps"))
            {
                Expect("=", "missionProps", "or", "{", "}");
                Expect("missionProps", "[");
                if (!Take("name")) route.PropGroupKey = ReadString();
                Expect("]", "=");
                Entries(route[EntryKind.Props], EntryKind.Props);
            }
            if (token.Length != 0 && token != "routes")
            {
                route.ScriptedGroupKey = ReadIdentifier();
                route[EntryKind.Scripted].AddRange(ScriptedItems());
            }
            return route;
        }

        internal List<RouteEntry>? ScriptedGroup(string key)
        {
            var assignment = Regex.Match(source, $@"(?m)^\s*{Regex.Escape(key)}\s*=\s*\{{");
            if (!assignment.Success) return null;
            offset = assignment.Index;
            Advance();
            Expect(key);
            return ScriptedItems();
        }

        private List<RouteEntry> ScriptedItems()
        {
            Expect("=", "{", "Items", "=");
            var items = new List<RouteEntry>();
            Entries(items, EntryKind.Scripted);
            if (token != "}") Separator();
            Expect("}");
            return items;
        }

        internal IReadOnlyDictionary<string, List<RouteEntry>> PropGroups()
        {
            var groups = new Dictionary<string, List<RouteEntry>>(StringComparer.Ordinal);
            Expect("missionProps");
            if (Take("=")) Expect("missionProps", "or", "{", "}", "missionProps");
            while (true)
            {
                string key;
                if (Take("."))
                    key = ReadIdentifier();
                else
                {
                    Expect("[");
                    key = ReadString();
                    Expect("]");
                }
                Expect("=");
                var placements = new List<RouteEntry>();
                Entries(placements, EntryKind.Props);
                if (!groups.TryAdd(key, placements)) throw Error($"Duplicate prop group '{key}'.");
                Take(";");
                // Some prop files also register scripted vehicle groups.
                if (!Take("missionProps")) return groups;
            }
        }

        private IReadOnlyList<RouteDocument> IndexedDocuments(bool readRoot)
        {
            var documents = new Dictionary<string, Dictionary<EntryKind, SortedDictionary<int, Dictionary<string, object>>>>(
                StringComparer.Ordinal);
            while (readRoot || token != "")
            {
                if (!readRoot) Expect("routes");
                readRoot = false;
                string name;
                if (Take("["))
                {
                    name = ReadString();
                    Expect("]");
                }
                else
                {
                    Expect(".");
                    name = ReadIdentifier();
                }

                if (Take("="))
                {
                    Expect("{", "}");
                    if (!documents.TryAdd(name, new())) throw Error($"Duplicate route '{name}'.");
                    Take(";");
                    continue;
                }

                if (!documents.TryGetValue(name, out var sections)) throw Error($"Route '{name}' is not declared.");
                Expect(".");
                var kind = Section(ReadIdentifier());
                if (Take("="))
                {
                    Expect("{", "}");
                    if (!sections.TryAdd(kind, new())) throw Error($"Duplicate section '{kind}'.");
                    Take(";");
                    continue;
                }

                if (!sections.TryGetValue(kind, out var entries)) throw Error($"Section '{kind}' is not declared.");
                Expect("[");
                int index = ModelId(ReadNumber());
                Expect("]");
                if (index < 1) throw Error("Expected a positive entry index.");
                if (Take("="))
                {
                    Expect("{", "}");
                    if (!entries.TryAdd(index, new())) throw Error($"Duplicate entry {index}.");
                }
                else
                {
                    if (!entries.TryGetValue(index, out var fields)) throw Error($"Entry {index} is not declared.");
                    Expect(".");
                    ReadField(fields);
                }
                Take(";");
            }

            var result = new List<RouteDocument>();
            foreach (var (name, sections) in documents)
            {
                var route = new RouteDocument { Name = name };
                foreach (var (kind, entries) in sections)
                    foreach (var (index, fields) in entries)
                    {
                        if (index != route[kind].Count + 1)
                            throw Error($"'{name}' has a gap before {kind} entry {index}.");
                        route[kind].Add(MakeEntry(fields, kind));
                    }
                result.Add(route);
            }
            if (result.Count == 0) throw Error("No routes found.");
            return result;
        }

        private EntryKind Section(string section) => section switch
        {
            "checkpoints" => EntryKind.Checkpoints, "roads" => EntryKind.Roads, "arrows" => EntryKind.Arrows,
            _ => throw Error($"Unknown route section '{section}'.")
        };

        private string ReadIdentifier()
        {
            var identifier = ReadToken();
            if (!char.IsAsciiLetter(identifier[0]) && identifier[0] != '_')
                throw Error("Expected an identifier.");
            return identifier;
        }

        private void Entries(List<RouteEntry> entries, EntryKind kind)
        {
            Expect("{");
            while (!Take("}"))
            {
                Expect("{");
                var fields = new Dictionary<string, object>();
                while (!Take("}"))
                {
                    ReadField(fields);
                    if (token != "}") Separator();
                }
                entries.Add(MakeEntry(fields, kind));
                if (token != "}") Separator();
            }
        }

        private void ReadField(Dictionary<string, object> fields)
        {
            string key = ReadIdentifier();
            Expect("=");
            object value = key switch
            {
                "position" => Construct("vector", 4),
                "matrix" => Construct("matrix", 16),
                "heading" or "modelId" or "roadWidth" or "displayWidth" or "distance" or "damage"
                    or "checkpointStart" or "checkpointEnd" => ReadNumber(allowQuoted: true),
                "horizontalArrow" => ReadToken() switch
                {
                    "true" => true,
                    "false" => false,
                    _ => throw Error("Expected true or false for horizontalArrow.")
                },
                "low" or "high" => ReadUidHalf(),
                "siren" => ReadSiren(),
                "roadName" or "road" or "direction" or "name" or "type" or "group" => ReadString(),
                _ => throw Error($"Unknown entry field '{key}'.")
            };
            if (!fields.TryAdd(key, value)) throw Error($"Duplicate field '{key}'.");
        }

        private RouteEntry MakeEntry(Dictionary<string, object> fields, EntryKind kind)
        {
            T Field<T>(string key) => fields.Remove(key, out var value) && value is T typed
                ? typed : throw Error($"Missing or invalid '{key}'.");
            double? OptionalNumber(string key) => fields.ContainsKey(key) ? Field<double>(key) : null;
            int? OptionalIndex(string key) => OptionalNumber(key) is not { } number ? null
                : number >= 0 && number <= int.MaxValue && number == Math.Truncate(number)
                    ? (int)number : throw Error($"Expected a non-negative integer for {key}.");
            WorldPoint Point()
            {
                var values = Field<double[]>("position");
                if (values[3] != 1) throw Error("Expected a position with W equal to 1.");
                return new WorldPoint(values[0], values[1], values[2]);
            }

            string OptionalString(string key) => fields.ContainsKey(key) ? Field<string>(key) : "";
            RouteEntry Scripted() => Field<string>("type") switch
            {
                "EditorVehicle" => new ScriptedVehicle(Field<string>("group"), OptionalNumber("damage") ?? 0,
                    fields.ContainsKey("siren") ? Field<string>("siren") : null, Field<double[]>("matrix")),
                "RuntimeProp" => new ScriptedProp(OptionalString("name"),
                    Field<uint>("low") | ((ulong)Field<uint>("high") << 32), Field<double[]>("matrix")),
                _ => throw Error("Unsupported scripted placement type.")
            };

            RouteEntry entry = kind switch
            {
                EntryKind.Checkpoints => new Checkpoint(Point(), Field<double>("heading"),
                    OptionalString("roadName"), OptionalNumber("roadWidth"), OptionalNumber("displayWidth"), OptionalNumber("distance")),
                EntryKind.Roads => new RouteRoad(Field<string>("road"), Field<string>("direction") switch
                {
                    "with" => false, "against" => true,
                    _ => throw Error("Expected a direction of 'with' or 'against'.")
                }, OptionalNumber("roadWidth"), OptionalNumber("displayWidth")),
                EntryKind.Arrows => new RouteArrow(Point(), Field<double>("heading"), ModelId(Field<double>("modelId")),
                    OptionalIndex("checkpointStart"), OptionalIndex("checkpointEnd"),
                    fields.ContainsKey("horizontalArrow") ? Field<bool>("horizontalArrow") : null),
                EntryKind.Scripted => Scripted(),
                _ => new RouteProp(Field<string>("name"), Field<double[]>("matrix"))
            };
            if (fields.Count > 0) throw Error($"Unexpected field '{fields.Keys.First()}' for {kind}.");
            return entry;
        }

        private uint ReadUidHalf()
        {
            string value = token.Length > 0 && token[0] is ('\'' or '"') ? ReadString() : ReadToken();
            return uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint word)
                ? word : throw Error("Expected an unsigned decimal UID half.");
        }

        private string ReadSiren()
        {
            string value = ReadIdentifier();
            return value is "false" or "true" or "False" or "True" or "nil"
                ? value : throw Error("Unsupported siren value.");
        }

        private int ModelId(double model) => model >= 0 && model <= int.MaxValue && model == Math.Truncate(model)
            ? (int)model : throw Error("Expected a non-negative integer model ID.");

        private double[] Construct(string constructor, int count)
        {
            Expect("vec", ".", constructor, "(");
            var values = new double[count];
            for (int i = 0; i < count; i++)
            {
                if (i > 0) Expect(",");
                values[i] = ReadNumber();
            }
            Expect(")");
            return values;
        }

        private double ReadNumber(bool allowQuoted = false)
        {
            string value = allowQuoted && token.Length > 0 && token[0] is ('\'' or '"') ? ReadString() : ReadToken();
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
                && double.IsFinite(result) && Math.Abs(result) < 8388606) return result;
            throw Error($"Invalid number '{value}'.");
        }

        private string ReadString()
        {
            string value = ReadToken();
            if (value.Length < 2 || value[0] is not ('\'' or '"')) throw Error("Expected a quoted string.");
            var text = new StringBuilder();
            for (int i = 1; i < value.Length - 1; i++)
            {
                char character = value[i];
                if (character == '\\')
                {
                    character = value[++i];
                    if (char.IsAsciiDigit(character))
                    {
                        int number = character - '0';
                        for (int j = 0; j < 2 && char.IsAsciiDigit(value[i + 1]); j++)
                            number = number * 10 + value[++i] - '0';
                        if (number > 255) throw Error("Invalid Lua string escape.");
                        character = (char)number;
                    }
                    else
                    {
                        if (character == '\r' && value[i + 1] == '\n') i++;
                        character = character switch
                        {
                            'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' or '\r' => '\n',
                            'r' => '\r', 't' => '\t', 'v' => '\v', _ => character
                        };
                    }
                }
                text.Append(character);
            }
            return text.ToString();
        }

        private void Separator()
        {
            if (!Take(",") && !Take(";")) throw Error("Expected a comma or end of table.");
        }

        private void Expect(params string[] expected)
        {
            foreach (string value in expected)
                if (!Take(value)) throw Error($"Expected '{value}'.");
        }

        private bool Take(string expected)
        {
            if (token != expected) return false;
            Advance();
            return true;
        }

        private string ReadToken()
        {
            if (token.Length == 0) throw Error("Unexpected end of file.");
            string value = token;
            Advance();
            return value;
        }

        private void Advance()
        {
            while (offset < source.Length)
            {
                tokenOffset = offset;
                var match = TokenPattern.Match(source, offset);
                if (!match.Success) throw Error("Unsupported Lua syntax.");
                offset += match.Length;
                if (!match.Groups["token"].Success) continue;
                token = match.Groups["token"].Value;
                return;
            }
            tokenOffset = offset;
            token = "";
        }

        private InvalidDataException Error(string message)
        {
            int line = 1 + source.AsSpan(0, tokenOffset).Count('\n');
            return new InvalidDataException($"Line {line}. {message}");
        }
    }
}
