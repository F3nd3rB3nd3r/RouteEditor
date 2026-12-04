using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DsfRouteEditor;

public partial class TestDriveWindow : Window
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly string install;
    private readonly Action<IReadOnlyList<GamePose>> showGrid;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly SortedDictionary<int, GamePose> slots = new();
    private readonly Dictionary<int, VehicleChoice> loadedCars = new();
    private readonly Stopwatch wait = new();
    private string? request;
    private string? run;
    private long offset;
    private string? sourceFile;

    private sealed record Choice(RouteDocument Document, string Label);
    private sealed record VehicleChoice(int Model, string Label, bool Available = true);
    private VehicleChoice currentCar = new(0, "Current car");

    internal TestDriveWindow(string install, Action<IReadOnlyList<GamePose>> showGrid)
    {
        this.install = install;
        this.showGrid = showGrid;
        InitializeComponent();
        GridMode.ItemsSource = ModularPublisher.Modes.Concat(ModularPublisher.QualifyingModes).ToArray();
        GridMode.SelectedIndex = 0;
        FreeRoam.SetInstall(install);
        Car.ItemsSource = new[] { currentCar };
        Car.SelectedIndex = 0;
        timer.Tick += (_, _) => ReadReplies();
        Loaded += (_, _) => Send("cars");
        Closed += (_, _) => timer.Stop();
    }

    internal void SetRoutes(IReadOnlyList<RouteDocument> routes, RouteDocument selected, string? sourceFile)
    {
        var priorGrid = (Start.SelectedItem as Choice)?.Document;
        if (!string.Equals(this.sourceFile, sourceFile, StringComparison.OrdinalIgnoreCase))
        {
            this.sourceFile = sourceFile;
            GridMode.SelectedItem = ModularPublisher.ModeForRouteFile(sourceFile);
        }
        var choices = routes.Where(route => route[EntryKind.Checkpoints].Count != 0)
            .Select(route => new Choice(route, string.IsNullOrWhiteSpace(route.Name) ? "(unnamed)" : route.Name)).ToArray();
        Start.ItemsSource = choices;
        var courses = choices.Where(value => !value.Document.IsStartingGrid).ToArray();
        Course.ItemsSource = courses.Length == 0 ? choices : courses;
        Course.SelectedItem = courses.FirstOrDefault(value => ReferenceEquals(value.Document, selected))
            ?? courses.FirstOrDefault(value => value.Document.Name.Equals(selected.StartingGridCourseName, StringComparison.OrdinalIgnoreCase))
            ?? courses.FirstOrDefault() ?? choices.FirstOrDefault();
        if (selected.IsStartingGrid)
            Start.SelectedItem = choices.FirstOrDefault(value => ReferenceEquals(value.Document, selected));
        else if (Start.SelectedItem is null)
            Start.SelectedItem = choices.FirstOrDefault(value => ReferenceEquals(value.Document, priorGrid))
                ?? (((GridMode.SelectedItem as PublishMode)?.Qualifying is not null) ? Course.SelectedItem : null);
    }

    private void CourseChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Start?.ItemsSource is not Choice[] grids || Course.SelectedItem is not Choice choice) return;
        Start.SelectedItem = grids.FirstOrDefault(value =>
            string.Equals(value.Document.StartingGridCourseName, choice.Document.Name, StringComparison.OrdinalIgnoreCase));
    }

    private void CarsClick(object sender, RoutedEventArgs e) => Send("cars");
    private void PreviewClick(object sender, RoutedEventArgs e) => Send("preview");
    private void HideClick(object sender, RoutedEventArgs e) => Send("hide");
    private void StartClick(object sender, RoutedEventArgs e) => Send("start");
    private void StopClick(object sender, RoutedEventArgs e) => Send("stop");

    private void GridModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridMode.SelectedItem is not PublishMode mode) return;
        GridHint.Text = mode.Key switch
        {
            "takedown" => "Checkpoint 1 places seven cops. Checkpoint 2 places the getaway car.",
            "rush down" => "Checkpoints 1 and 2 place four cars each.",
            _ when mode.Qualifying?.SeparateTarget == true =>
                "Use two or four grid checkpoints. An optional final target checkpoint is skipped.",
            _ when mode.Qualifying?.SplitGrid == true =>
                "Use two or four grid checkpoints. Eight cars are split evenly across them.",
            _ => "Checkpoint 1 places all eight cars."
        };
    }

    private void Send(string action)
    {
        try
        {
            string scripts = GameBridge.ScriptFolder(install);
            if (!File.Exists(Path.Combine(scripts, GameBridge.ScriptName)))
                throw new InvalidDataException("Install game tools from Game Link and load both scripts in Driver.");
            string id = Guid.NewGuid().ToString("N");
            var output = new StringBuilder($"DSFT1\t{id}\t{action}");
            if (action is "start" or "preview")
            {
                var course = (Course.SelectedItem as Choice)?.Document;
                if (Start.SelectedItem is not Choice grid || grid.Document[EntryKind.Checkpoints].Count == 0)
                    throw new InvalidDataException("Select a starting grid with at least one checkpoint.");
                if (action == "start" && (course is null || course[EntryKind.Checkpoints].Count == 0 ||
                    ReferenceEquals(grid.Document, course)))
                    throw new InvalidDataException("Select a course and a separate starting grid.");
                if (!int.TryParse(Laps.Text, NumberStyles.Integer, Culture, out int laps) || laps is < 1 or > 99)
                {
                    if (action == "start") throw new InvalidDataException("Enter a lap count from 1 to 99.");
                    laps = 1;
                }
                var anchor = (Checkpoint)grid.Document[EntryKind.Checkpoints][0];
                if (Car.SelectedItem is not VehicleChoice { Available: true } car)
                    throw new InvalidDataException("Select a car model, or refresh the car list if you have a usable car now.");
                int model = car.Model;
                bool spawn = SpawnPlacements.IsChecked == true;
                output.AppendFormat(Culture, "\t{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}", laps,
                    LuaRoute.Number(anchor.Position.X), LuaRoute.Number(anchor.Position.Y),
                    LuaRoute.Number(anchor.Position.Z), LuaRoute.Number(anchor.Heading), model, spawn ? "true" : "false");
                if (action == "preview" && GridMode.SelectedItem is PublishMode mode)
                {
                    var anchors = PreviewAnchors(mode, grid.Document);
                    output.Append('\t').Append(mode.Key).Append('\t').Append(anchors.Count);
                    foreach (var (position, heading) in anchors.Take(4))
                        output.AppendFormat(Culture, "\t{0}\t{1}\t{2}\t{3}",
                            LuaRoute.Number(position.X), LuaRoute.Number(position.Y),
                            LuaRoute.Number(position.Z), LuaRoute.Number(heading));
                }
                output.Append('\n');
                GameSync.EncodeRoute(output, course ?? new RouteDocument(), spawn ? grid.Document : null);
            }
            else output.AppendLine();

            if (Encoding.UTF8.GetByteCount(output.ToString()) > 512 * 1024)
                throw new InvalidDataException("This draft is too large to send to Driver.");
            if (!timer.IsEnabled) offset = GameBridge.LogLength(install);
            GameBridge.Write(Path.Combine(scripts, "RouteEditorBridge.test"), output.ToString());
            request = id;
            slots.Clear();
            if (action == "cars") loadedCars.Clear();
            wait.Restart();
            timer.Start();
            StatusText.Text = "Waiting for Driver. Switch back to the game if it is paused.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            StatusText.Text = exception.Message;
        }
    }

    private IReadOnlyList<(WorldPoint Position, double Heading)> PreviewAnchors(PublishMode mode, RouteDocument grid)
    {
        // The third stock Smash Props area places grids at arrows 1 and 2.
        if (mode.Qualifying?.Script == "smash" &&
            string.Equals(Path.GetFileName(sourceFile), "mp_qualifying_props03.lua", StringComparison.OrdinalIgnoreCase) &&
            grid.Name == "Qualifying Props 03" && grid[EntryKind.Arrows].Count >= 2)
            return grid[EntryKind.Arrows].OfType<RouteArrow>().Take(2)
                .Select(arrow => (arrow.Position, arrow.Heading)).ToArray();
        return grid[EntryKind.Checkpoints].Cast<Checkpoint>()
            .Select(point => (point.Position, point.Heading)).ToArray();
    }

    private void ReadReplies()
    {
        try
        {
            foreach (string line in GameBridge.ReadMessages(install, "[Lua] [Route link test] ", ref offset))
            {
                var parts = line.Split('\t', 4);
                if (parts.Length != 4 || parts[0] != "DSFT1" || (parts[1] != request && parts[1] != run)) continue;
                string result = parts[2], detail = parts[3];
                if (result == "slot")
                {
                    ReadSlot(detail);
                    continue;
                }
                if (result == "carState")
                {
                    currentCar = detail switch
                    {
                        "return" => new(0, "Current car (Shift return)"),
                        "none" => new(0, "Current car (unavailable)", false),
                        _ => new(0, "Current car")
                    };
                    SetCarChoices(Car.Items.OfType<VehicleChoice>().Where(car => car.Model != 0));
                    continue;
                }
                if (result == "car")
                {
                    ReadCar(detail);
                    continue;
                }
                if (parts[1] == request) { request = null; wait.Reset(); }
                switch (result)
                {
                    case "cars":
                        if (!int.TryParse(detail, out int models) || models != loadedCars.Count)
                            throw new InvalidDataException("Driver returned an incomplete car list.");
                        SetCarChoices(loadedCars.Values.OrderBy(car => car.Label));
                        StatusText.Text = currentCar.Available
                            ? $"Driver reported {models} car models. Loaded models are marked."
                            : "No usable current or Shift return car. Select a car model to start.";
                        break;
                    case "grid":
                        var gridResult = detail.Split(' ', 2);
                        if (!int.TryParse(gridResult[0], out int count) || count != slots.Count || count is < 1 or > 8)
                            throw new InvalidDataException("Driver returned an incomplete starting grid.");
                        showGrid(slots.Values.ToArray());
                        StatusText.Text = gridResult.Length == 2 && gridResult[1] == "current"
                            ? $"Previewing {count} slots with the current car. The selected model will load at Start."
                            : $"Previewing {count} grid slots on the WPF map and in Driver.";
                        break;
                    case "gridError":
                        showGrid([]);
                        StatusText.Text = detail;
                        break;
                    case "loading":
                        run = parts[1];
                        showGrid([]);
                        StatusText.Text = detail;
                        break;
                    case "time":
                        if (double.TryParse(detail, NumberStyles.Float, Culture, out double current))
                            StatusText.Text = $"Elapsed {current:F2} s";
                        break;
                    case "finish":
                        run = null;
                        StatusText.Text = double.TryParse(detail, NumberStyles.Float, Culture, out double elapsed)
                            ? $"Finished in {elapsed:F2} s." : "Finished.";
                        break;
                    case "hidden":
                        showGrid([]);
                        StatusText.Text = detail;
                        break;
                    default:
                        if ((result is "stopped" or "error") && parts[1] == run) run = null;
                        StatusText.Text = detail;
                        break;
                }
            }

            if (wait.Elapsed > TimeSpan.FromSeconds(15))
            {
                wait.Reset();
                StatusText.Text = "Driver has yet to reply. Check that the updated scripts are loaded. Stop cancels a pending start.";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            timer.Stop();
            StatusText.Text = exception.Message;
        }
    }

    private void SetCarChoices(IEnumerable<VehicleChoice> models)
    {
        int prior = (Car.SelectedItem as VehicleChoice)?.Model ?? 0;
        var choices = new[] { currentCar }.Concat(models).ToArray();
        Car.ItemsSource = choices;
        Car.SelectedItem = choices.FirstOrDefault(car => car.Model == prior && car.Available);
    }

    private void ReadCar(string detail)
    {
        var fields = detail.Split(' ', 3);
        if (fields.Length != 3 || !int.TryParse(fields[0], out int model) ||
            model is <= 0 or >= 65535 || fields[1] is not ("0" or "1"))
            throw new InvalidDataException("Driver returned an invalid car model.");
        string loaded = fields[1] == "1" ? " - loaded" : "";
        loadedCars[model] = new(model, $"{fields[2]} ({model}){loaded}");
    }

    private void ReadSlot(string detail)
    {
        var fields = detail.Split(' ');
        if (fields.Length != 5 || !int.TryParse(fields[0], out int slot) || slot is < 1 or > 8)
            throw new InvalidDataException("Driver returned an invalid grid slot.");
        double[] values = new double[4];
        for (int i = 0; i < values.Length; i++)
            if (!double.TryParse(fields[i + 1], NumberStyles.Float, Culture, out values[i]) || !double.IsFinite(values[i]))
                throw new InvalidDataException("Driver returned an invalid grid position.");
        slots[slot] = new(new(values[0], values[1], values[2]), values[3], "grid");
    }
}

