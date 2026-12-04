using Microsoft.Win32;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;

namespace DsfRouteEditor;

public partial class MainWindow : Window
{
    private static readonly CultureInfo NumericCulture = CultureInfo.InvariantCulture;
    private string? cityArchivePath;
    private CityTerrain? terrain;
    private bool triedTerrain;
    private TrafficLanes? trafficLanes;
    private CancellationTokenSource? trafficOverviewWork;
    private bool UseAutoElevation => AutoElevation.IsChecked == true && kind is (EntryKind.Props or EntryKind.Scripted);
    private RouteDocument route = new();
    private IReadOnlyList<RouteDocument> documents = [];
    private RoadCatalog catalog = RoadCatalog.Empty;
    private EntryKind kind;
    private bool ready;
    private bool rebuilding;
    private bool updatingRoutePicker;
    private bool dirty;
    private string? filePath;
    private Point? mapPoint;
    private RoadPick[] candidates = [];
    private int candidateIndex;
    private bool freePick;
    private static readonly string[] Singular = ["checkpoint", "road", "arrow", "prop", "scripted placement"];

    private List<RouteEntry> Current => route[kind];
    private int Selection => Entries.SelectedIndex;
    private RoadPick? Pick => candidates.Length == 0 ? null : candidates[candidateIndex];

    public MainWindow()
    {
        InitializeComponent();
        InitializeShortcuts();
        liveSyncTimer.Tick += (_, _) => LiveSyncTick();
        try
        {
            catalog = RoadCatalog.Read(Path.Combine(AppContext.BaseDirectory, "RouteEditorRoads.dat"));
            Map.SetCatalog(catalog);
            CatalogCount.Text = $"{catalog.Roads.Count:N0} road segments";
            Status.Text = "Select a tab, then pick a road or position on the map. Shift-click picks an exact position.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            CatalogCount.Text = "Road catalog unavailable";
            Status.Text = $"Could not load RouteEditorRoads.dat. {exception.Message}";
        }
        Map.MapClicked += MapClicked;
        Map.GizmoCommitted += (original, edited) =>
        {
            if (Selection >= 0 && ReferenceEquals(Current[Selection], original)) Store(edited, true);
        };
        Map.SetCheckpointDragSnap(Snap.IsChecked == true);
        Map.PlacementHeight = AutoElevation.IsChecked == true ? ElevationAt : null;
        ready = true;
        documents = [route];
        VehicleGroup.ItemsSource = ScriptedGroups.VehicleGroups;
        CheckpointTab.IsChecked = true;
        Refresh();
        Map.BackdropFailed += message =>
        {
            ShowCityBackdrop.IsEnabled = false;
            ShowCityBackdrop.IsChecked = false;
            Status.Text = $"Could not read the city backdrop. {message}";
        };
        LoadArrowChoices(null);
    }

    private void SnapChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Map.SetCheckpointDragSnap(Snap.IsChecked == true);
        UpdateMap();
    }

    private void AutoElevationChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        sampledGround = null;
        Map.PlacementHeight = AutoElevation.IsChecked == true ? ElevationAt : null;
        UpdateMap();
    }

    private double? ElevationAt(Point point)
    {
        if (SampledElevationAt(point) is { } measured) return measured;

        // A point directly on an AI path may be on a bridge above the base terrain.
        var road = catalog.Pick(point, 2).FirstOrDefault();
        if (road is not null) return road.Position.Y;

        try
        {
            if (!triedTerrain)
            {
                triedTerrain = true;
                if (cityArchivePath is { } path && File.Exists(path)) terrain = new CityTerrain(path);
            }
            return terrain?.HeightAt(point);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            terrain?.Dispose();
            terrain = null;
            return null;
        }
    }

    private void TrafficLanesToggled(object sender, RoutedEventArgs e)
    {
        if (ready) UpdateTrafficOverlay();
    }

    private void UpdateTrafficOverlay()
    {
        if (ShowTrafficLanes.IsChecked == true && trafficLanes is null)
        {
            try
            {
                if (cityArchivePath is null)
                    throw new InvalidDataException("Open a city archive first.");
                string install = Path.GetDirectoryName(Path.GetDirectoryName(cityArchivePath))!;
                trafficLanes = TrafficLanes.Read(Path.Combine(install, "media", "san_franciscoAI.fchunk"));
                PrepareTrafficOverview(trafficLanes);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Status.Text = $"Could not load traffic lanes. {exception.Message}";
                ShowTrafficLanes.IsChecked = false;
            }
        }
        bool show = ShowTrafficLanes.IsChecked == true && trafficLanes is not null;
        Map.SetTrafficLanes(show ? trafficLanes : null);
        LaneLegend.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PrepareTrafficOverview(TrafficLanes traffic)
    {
        using var work = new CancellationTokenSource();
        trafficOverviewWork = work;
        Map.SetTrafficOverview(null, preparing: true);
        LaneOverviewStatus.Text = " · Preparing wide view…";
        MapRasterLayer? overview = null;
        string? error = null;
        try { overview = await TrafficOverview.BuildAsync(traffic, work.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or
                                          System.Runtime.InteropServices.COMException or OutOfMemoryException)
        {
            error = exception.Message;
        }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(trafficOverviewWork, work)) return;
                trafficOverviewWork = null;
                LaneOverviewStatus.Text = "";
                if (work.IsCancellationRequested) return;
                Map.SetTrafficOverview(overview);
                if (error is not null && ShowTrafficLanes.IsChecked == true)
                    Status.Text = $"Could not cache the wide traffic view. {error}";
            }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
    }

    private void BackdropToggled(object sender, RoutedEventArgs e) =>
        Map.ShowBackdrop(ShowCityBackdrop.IsChecked == true);

    private void LoadCityArchiveClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "PC city archives (*.dngc)|*.dngc", CheckFileExists = true,
            InitialDirectory = Path.GetDirectoryName(cityArchivePath) ?? ""
        };
        if (dialog.ShowDialog(this) == true) OpenCityArchive(dialog.FileName);
    }

    private void OpenCityArchive(string path)
    {
        try
        {
            var backdrop = CityBackdrop.Open(path);
            Map.SetBackdrop(backdrop);
            cityArchivePath = path;
            terrain?.Dispose();
            terrain = null;
            triedTerrain = false;
            trafficOverviewWork?.Cancel();
            trafficLanes = null;
            Map.SetTrafficOverview(null);
            UpdateTrafficOverlay();
            ShowCityBackdrop.IsEnabled = true;
            ShowCityBackdrop.IsChecked = true;
            ShowCityBackdrop.ToolTip = $"{Path.GetFileName(path)}: {backdrop.Count} city tiles";
            LoadArrowChoices(path);
            Status.Text = $"Loaded {backdrop.Count} city backdrop tiles.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status.Text = $"Could not open the city archive. {exception.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        trafficOverviewWork?.Cancel();
        Map.SetTrafficOverview(null);
        Map.SetBackdrop(null);
        Map.StopRoadOverview();
        terrain?.Dispose();
        base.OnClosed(e);
    }

    private void LoadArrowChoices(string? cityPath)
    {
        string? install = Path.GetDirectoryName(Path.GetDirectoryName(cityPath));
        string? file = install is null ? null : Path.Combine(install, "media", "NonCityGadgets.fchunk");
        ArrowPicker.ItemsSource = ArrowPreviews.Load(file);
        SyncArrowChoice();
    }

    private void ArrowChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && kind == EntryKind.Arrows && ArrowPicker.SelectedItem is ArrowChoice arrow)
            FieldDetail.Text = arrow.Id.ToString(NumericCulture);
    }

    private void DetailChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        if (kind == EntryKind.Arrows) SyncArrowChoice();
        if (kind == EntryKind.Scripted && ScriptedType.SelectedIndex == 1 &&
            PropPreviews.Choices.FirstOrDefault(choice => choice.Name == FieldDetail.Text) is { } prop)
            SetUid(prop.Model);
    }

    private void SyncArrowChoice()
    {
        if (kind != EntryKind.Arrows) return;
        object? id = int.TryParse(FieldDetail.Text, NumberStyles.Integer, NumericCulture, out int model) ? model : null;
        if (!Equals(ArrowPicker.SelectedValue, id)) ArrowPicker.SelectedValue = id;
    }

    private void BrowsePropsClick(object sender, RoutedEventArgs e)
    {
        var picker = new PropPicker(PropArchive(), FieldDetail.Text) { Owner = this };
        if (picker.ShowDialog() == true && picker.SelectedProp is { } name) FieldDetail.Text = name;
    }

    private string? PropArchive()
    {
        string? routeFolder = Path.GetDirectoryName(filePath);
        for (var folder = routeFolder is null ? null : new DirectoryInfo(routeFolder); folder is not null; folder = folder.Parent)
        {
            string candidate = Path.Combine(folder.FullName, "Install", "san_francisco.dngc");
            if (File.Exists(candidate)) return candidate;
        }
        return cityArchivePath;
    }

    private void ScriptedTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && kind == EntryKind.Scripted) RefreshScriptedType();
    }

    private void RefreshScriptedType()
    {
        bool vehicle = ScriptedType.SelectedIndex == 0;
        ScriptedVehicleFields.Visibility = vehicle ? Visibility.Visible : Visibility.Collapsed;
        UidFields.Visibility = vehicle ? Visibility.Collapsed : Visibility.Visible;
        DetailLabel.Visibility = FieldDetail.Visibility = BrowseProps.Visibility =
            vehicle ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetUid(ulong? uid)
    {
        PropLow.Text = uid is { } value ? ((uint)value).ToString(NumericCulture) : "";
        PropHigh.Text = uid is { } model ? (model >> 32).ToString(NumericCulture) : "";
    }

    private void KindChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not RadioButton { Tag: string tab }) return;
        kind = Enum.Parse<EntryKind>(tab);
        Refresh(Current.Count > 0 ? 0 : -1);
    }

    private void RouteNameChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || updatingRoutePicker || route.Name == RouteName.Text) return;
        RecordHistory("route name", rename: true);
        route.Name = RouteName.Text;
        RefreshRoutePicker();
        UpdateMap();
        SetDirty(true);
    }

    private void SetDirty(bool value)
    {
        dirty = value;
        if (!value) savedRevision = editRevision;
        if (value && !applyingGameDraft && liveSync is { } sync && ReferenceEquals(route, sync.Route))
            sync.LocalChanged = true;
        Title = value ? "Driver SF Route Editor *" : "Driver SF Route Editor";
    }

    private void Refresh(int selection = -1)
    {
        rebuilding = true;
        Entries.ItemsSource = Current.Select((entry, index) => $"{index + 1}.  {Describe(entry)}").ToArray();
        Entries.SelectedIndex = selection;
        if (selection >= 0) Entries.ScrollIntoView(Entries.SelectedItem);
        rebuilding = false;
        RefreshSelection();
    }

    private static string Describe(RouteEntry entry) => entry switch
    {
        Checkpoint checkpoint => checkpoint.RoadName.Length > 0
            ? checkpoint.RoadName : $"{checkpoint.Position.X:0.#}, {checkpoint.Position.Z:0.#}",
        RouteRoad road => $"{road.Name} · {(road.Against ? "against" : "with")}",
        RouteArrow arrow => $"{ArrowModel.Label(arrow.ModelId)} · {arrow.Position.X:0.#}, {arrow.Position.Z:0.#}",
        ScriptedVehicle vehicle => $"{vehicle.Group} vehicle",
        ScriptedProp runtime when runtime.Name.Length == 0 => $"Runtime prop 0x{runtime.Model:X16}",
        ScriptedProp runtime => $"{runtime.Name} (runtime prop)",
        RouteProp prop => $"{prop.Name} · {prop.Position.X:0.#}, {prop.Position.Z:0.#}",
        _ => ""
    };

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !rebuilding) RefreshSelection();
    }

    private void RefreshSelection()
    {
        bool selected = Selection >= 0;
        var entry = selected ? Current[Selection] : null;
        InspectorTitle.Text = selected ? $"Edit {Singular[(int)kind]} {Selection + 1}" : $"New {Singular[(int)kind]}";
        EmptyList.Visibility = Current.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PositionPanel.Visibility = kind == EntryKind.Roads ? Visibility.Collapsed : Visibility.Visible;
        RoadPanel.Visibility = kind == EntryKind.Roads ? Visibility.Visible : Visibility.Collapsed;
        bool arrows = kind == EntryKind.Arrows;
        CheckpointOptions.Visibility = kind == EntryKind.Checkpoints ? Visibility.Visible : Visibility.Collapsed;
        ArrowOptions.Visibility = arrows ? Visibility.Visible : Visibility.Collapsed;
        bool scripted = kind == EntryKind.Scripted;
        bool props = kind == EntryKind.Props || scripted;
        ScriptedPanel.Visibility = scripted ? Visibility.Visible : Visibility.Collapsed;
        AutoElevation.Visibility = props ? Visibility.Visible : Visibility.Collapsed;
        DetailLabel.Visibility = FieldDetail.Visibility = Visibility.Visible;
        ArrowPicker.Visibility = arrows ? Visibility.Visible : Visibility.Collapsed;
        if (!arrows) ArrowHeadingPreview.Visibility = Visibility.Collapsed;
        BrowseProps.Visibility = props ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(FieldDetail, arrows ? 1 : 0);
        Grid.SetColumnSpan(FieldDetail, arrows || props ? 1 : 2);
        FieldDetail.Width = arrows ? 59 : double.NaN;
        FieldDetail.Margin = new Thickness(arrows ? 7 : 0, 0, 0, 0);
        FieldDetail.ToolTip = arrows ? "Model ID. Imported and custom IDs can be entered here." : null;
        Snap.Visibility = PositionPanel.Visibility;
        GizmoHelp.Visibility = selected && kind != EntryKind.Roads ? Visibility.Visible : Visibility.Collapsed;
        GizmoHelp.Text = kind == EntryKind.Checkpoints ? "Drag the center handle to move the checkpoint."
            : "Drag the center to move or the ring to rotate.";
        RemoveButton.IsEnabled = ApplyButton.IsEnabled = selected;
        MoveButton.IsEnabled = selected && Current.Count > 1;
        UpButton.IsEnabled = selected && Selection > 0;
        DownButton.IsEnabled = selected && Selection + 1 < Current.Count;
        MoveIndex.Text = selected ? (Selection + 1).ToString(NumericCulture) : "";

        switch (kind)
        {
            case EntryKind.Checkpoints:
                var checkpoint = entry as Checkpoint;
                SetPose(checkpoint?.Position ?? default, checkpoint?.Heading ?? 0);
                DetailLabel.Text = "Road name (optional)";
                FieldDetail.Text = checkpoint?.RoadName ?? "";
                CheckpointRoadWidth.Text = checkpoint?.RoadWidth?.ToString("R", NumericCulture) ?? "";
                CheckpointDisplayWidth.Text = checkpoint?.DisplayWidth?.ToString("R", NumericCulture) ?? "";
                CheckpointDistance.Text = checkpoint?.Distance?.ToString("R", NumericCulture) ?? "";
                break;
            case EntryKind.Roads:
                var road = entry as RouteRoad;
                DetailLabel.Text = "Road name";
                FieldDetail.Text = road?.Name ?? Pick?.Road.Name ?? "";
                break;
            case EntryKind.Arrows:
                var arrow = entry as RouteArrow;
                SetPose(arrow?.Position ?? default, arrow?.Heading ?? 0);
                RefreshArrowHeadingPreview();
                DetailLabel.Text = "Arrow model";
                FieldDetail.Text = (arrow?.ModelId ?? 219).ToString(NumericCulture);
                ArrowCheckpointStart.Text = arrow?.CheckpointStart?.ToString(NumericCulture) ?? "";
                ArrowCheckpointEnd.Text = arrow?.CheckpointEnd?.ToString(NumericCulture) ?? "";
                ArrowHorizontal.SelectedIndex = arrow?.HorizontalArrow switch { true => 1, false => 2, null => 0 };
                SyncArrowChoice();
                break;
            case EntryKind.Scripted:
                var placement = entry as MatrixPlacement;
                SetPose(placement?.Position ?? default, placement?.Heading ?? 0);
                DetailLabel.Text = "Prop name (optional)";
                ScriptedType.SelectedIndex = entry is ScriptedProp ? 1 : 0;
                VehicleGroup.SelectedItem = entry is ScriptedVehicle vehicle ? vehicle.Group : "Police";
                VehicleDamage.Text = (entry is ScriptedVehicle damaged ? damaged.Damage : 0).ToString("R", NumericCulture);
                FieldDetail.Text = (entry as ScriptedProp)?.Name ?? "";
                SetUid((entry as ScriptedProp)?.Model);
                ScriptedGroupNote.Text = route.ScriptedGroupKey switch
                {
                    null => "New group requires a spawn hook in the game.",
                    var key when key.StartsWith("RouteEditorScripted_", StringComparison.Ordinal) =>
                        $"{key} (requires a game spawn hook)",
                    var key => key
                };
                RefreshScriptedType();
                break;
            case EntryKind.Props:
                var prop = entry as RouteProp;
                SetPose(prop?.Position ?? default, prop?.Heading ?? 0);
                DetailLabel.Text = "Prop name";
                FieldDetail.Text = prop?.Name ?? "";
                break;
        }
        FieldDetail.SetValue(AutomationProperties.NameProperty, arrows ? "Model ID" : DetailLabel.Text);
        UpdateMap();
    }

    private void SetPose(WorldPoint point, double heading)
    {
        FieldX.Text = point.X.ToString("R", NumericCulture);
        FieldY.Text = point.Y.ToString("R", NumericCulture);
        FieldZ.Text = point.Z.ToString("R", NumericCulture);
        FieldHeading.Text = Degrees(heading).ToString("R", NumericCulture);
    }

    private void HeadingChanged(object sender, TextChangedEventArgs e)
    {
        if (ready && kind == EntryKind.Arrows) RefreshArrowHeadingPreview();
    }

    private void RefreshArrowHeadingPreview()
    {
        bool valid = double.TryParse(FieldHeading.Text, NumberStyles.Float, NumericCulture, out double degrees)
            && double.IsFinite(degrees) && Math.Abs(degrees) < 8388606;
        ArrowHeadingPreview.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        if (valid) ArrowHeadingRotation.Angle = 90 - degrees;
    }

    private static double Degrees(double radians) => radians * (180 / Math.PI);

    private void MapClicked(Point point, double radius, bool exact)
    {
        mapPoint = point;
        freePick = exact;
        var matches = exact ? [] : catalog.Pick(point, radius).ToArray();
        bool repeated = matches.Length > 1 && Pick is { } previous &&
            matches.Select(match => match.Road.Name).SequenceEqual(candidates.Select(match => match.Road.Name)) &&
            (previous.Position.Plan - point).Length <= radius;
        candidateIndex = repeated && ClickAdd.IsChecked != true ? (candidateIndex + 1) % matches.Length : 0;
        candidates = matches;

        if (ClickAdd.IsChecked == true)
        {
            UpdateMap();
            PlaceFromMap(false);
            return;
        }

        if (kind == EntryKind.Roads)
        {
            if (Pick is { } road && (Selection < 0 || ((RouteRoad)Current[Selection]).Name != road.Road.Name))
            {
                int index = Current.FindIndex(entry => ((RouteRoad)entry).Name == road.Road.Name);
                if (index >= 0) Entries.SelectedIndex = index;
                else if (Selection < 0) FieldDetail.Text = road.Road.Name;
            }
        }
        else if (!exact)
        {
            int index = Map.EntryAt(point, radius, kind);
            if (index >= 0) Entries.SelectedIndex = index;
        }
        UpdateMap();
    }

    private void UpdateMap()
    {
        bool checkpointSelected = kind == EntryKind.Checkpoints && Selection >= 0;
        AlignCheckpointHeading.Visibility = checkpointSelected ? Visibility.Visible : Visibility.Collapsed;
        ReverseGridHeading.Visibility = checkpointSelected && route.IsStartingGrid ? Visibility.Visible : Visibility.Collapsed;
        if (Pick is { } pick)
        {
            var suffix = candidates.Length > 1 ? $" · {candidateIndex + 1} of {candidates.Length} roads" : "";
            MapPickText.Text = $"{pick.Road.Name} · elevation {pick.Position.Y:0.0} m{suffix}";
        }
        else if (mapPoint is { } point)
            MapPickText.Text = $"X {point.X:0.0} · Z {point.Y:0.0}";
        else MapPickText.Text = "Click to pick a road or position";

        var placementPick = SnapPick;
        if (IsGroundPlacement && mapPoint is { } placementPoint &&
            SampledElevationAt(placementPick?.Position.Plan ?? placementPoint) is { } measured)
        {
            MapPickText.Text += $" · Driver Y {measured:0.00} m";
        }
        else if (IsGroundPlacement && mapPoint.HasValue && !UseAutoElevation)
        {
            MapPickText.Text += " · uses the elevation field";
        }
        else if (mapPoint is { } position && kind != EntryKind.Roads && placementPick is null)
        {
            if (!UseAutoElevation) MapPickText.Text += " · uses the elevation field";
            else if (ElevationAt(position) is { } elevation) MapPickText.Text += $" · estimated Y {elevation:0.0} m";
            else MapPickText.Text += " · no local height data";
        }

        bool canPlace = kind == EntryKind.Roads ? Pick is not null : mapPoint.HasValue;
        SampleGroundButton.Visibility = IsGroundPlacement ? Visibility.Visible : Visibility.Collapsed;
        SampleGroundButton.IsEnabled = IsGroundPlacement && mapPoint.HasValue && !samplingGround;
        AddFromPickButton.IsEnabled = canPlace && !samplingGround;
        MoveToPickButton.IsEnabled = canPlace && Selection >= 0 && !samplingGround;
        CycleButton.IsEnabled = candidates.Length > 1;
        bool? against = kind == EntryKind.Roads && Pick is { } road
            ? RoadDirection(road.Road, replace: false).Against : null;
        DirectionPreview.Text = against is { } direction
            ? $"Next road: {(direction ? "Against" : "With")}{(MapDirection.SelectedIndex == 0 ? " (auto)" : "")}"
            : "With follows the stored road order. Against reverses it.";
        Map.UpdateRoute(route, kind, Selection, Pick, mapPoint, against);
    }

    private void MapDirectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) UpdateMap();
    }

    private void CycleClick(object sender, RoutedEventArgs e)
    {
        if (candidates.Length < 2) return;
        candidateIndex = (candidateIndex + 1) % candidates.Length;
        if (kind == EntryKind.Roads && Selection < 0) FieldDetail.Text = Pick!.Road.Name;
        UpdateMap();
    }

    private void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (Selection >= 0) RunEdit(() => Store(ReadSelectedFields(Current[Selection]), true));
    }

    private RouteEntry ReadSelectedFields(RouteEntry existing)
    {
        if (existing is RouteRoad road)
        {
            string name = RequiredDetail();
            bool against = catalog.Get(name) is { } path
                ? RoadDirection(path, replace: true).Against
                : ConfiguredRoadDirection(road.Against);
            return road with { Name = name, Against = against };
        }
        var point = new WorldPoint(Number(FieldX, "X"), Number(FieldY, "Elevation"), Number(FieldZ, "Z"));
        double heading = ReadHeading(existing as MatrixPlacement);
        var entry = Positioned(point, heading, kind == EntryKind.Checkpoints ? FieldDetail.Text.Trim() : "", existing);
        return entry switch
        {
            Checkpoint checkpoint => checkpoint with
            {
                RoadWidth = OptionalNumber(CheckpointRoadWidth, "Road width"),
                DisplayWidth = OptionalNumber(CheckpointDisplayWidth, "Display width"),
                Distance = OptionalNumber(CheckpointDistance, "Distance")
            },
            RouteArrow arrow => arrow with
            {
                CheckpointStart = OptionalCheckpointIndex(ArrowCheckpointStart, "start"),
                CheckpointEnd = OptionalCheckpointIndex(ArrowCheckpointEnd, "end"),
                HorizontalArrow = ArrowHorizontal.SelectedIndex switch { 1 => true, 2 => false, _ => null }
            },
            _ => entry
        };
    }

    private static double? OptionalNumber(TextBox field, string label) =>
        string.IsNullOrWhiteSpace(field.Text) ? null : Number(field, label);

    private static int? OptionalCheckpointIndex(TextBox field, string endpoint)
    {
        if (string.IsNullOrWhiteSpace(field.Text)) return null;
        if (int.TryParse(field.Text, NumberStyles.Integer, NumericCulture, out int index) &&
            index >= 0 && index < 8388606) return index;
        throw new InvalidDataException($"Enter a non-negative integer for the {endpoint} checkpoint.");
    }

    private RouteEntry Positioned(WorldPoint point, double heading, string roadName, RouteEntry? previous) => kind switch
    {
        EntryKind.Checkpoints => previous is Checkpoint checkpoint
            ? checkpoint with { Position = point, Heading = heading, RoadName = roadName }
            : new Checkpoint(point, heading, roadName),
        EntryKind.Arrows when int.TryParse(FieldDetail.Text, NumberStyles.Integer, NumericCulture, out int model) &&
            model >= 0 && model < 8388606 => previous is RouteArrow arrow
                ? arrow with { Position = point, Heading = heading, ModelId = model }
                : new RouteArrow(point, heading, model),
        EntryKind.Arrows => throw new InvalidDataException("Enter a non-negative game arrow model ID."),
        EntryKind.Props => new RouteProp(RequiredDetail(), MatrixPlacement.At(point, heading, previous as MatrixPlacement)),
        EntryKind.Scripted => ReadScripted(point, heading, previous as MatrixPlacement),
        _ => throw new InvalidOperationException()
    };

    private RouteEntry ReadScripted(WorldPoint position, double heading, MatrixPlacement? previous)
    {
        double[] matrix = MatrixPlacement.At(position, heading, previous);
        if (ScriptedType.SelectedIndex == 0)
        {
            if (VehicleGroup.SelectedItem is not string group)
                throw new InvalidDataException("Choose a supported vehicle group.");
            double damage = Number(VehicleDamage, "Damage");
            if (damage < 0 || damage > 1) throw new InvalidDataException("Enter damage from 0 to 1.");
            return new ScriptedVehicle(group, damage, (previous as ScriptedVehicle)?.Siren, matrix);
        }

        string name = FieldDetail.Text.Trim();
        if (!uint.TryParse(PropLow.Text, NumberStyles.None, NumericCulture, out uint low) ||
            !uint.TryParse(PropHigh.Text, NumberStyles.None, NumericCulture, out uint high))
            throw new InvalidDataException("Choose a prop or enter both unsigned decimal UID halves.");
        return new ScriptedProp(name, ((ulong)high << 32) | low, matrix);
    }

    private string RequiredDetail()
    {
        string value = FieldDetail.Text.Trim();
        if (value.Length == 0) throw new InvalidDataException($"{DetailLabel.Text} is required.");
        return value;
    }

    private static double Number(TextBox field, string label)
    {
        if (double.TryParse(field.Text, NumberStyles.Float, NumericCulture, out var value) &&
            double.IsFinite(value) && Math.Abs(value) < 8388606) return value;
        throw new InvalidDataException($"Enter a valid {label.ToLowerInvariant()} using a decimal point.");
    }

    private void AddFromMapClick(object sender, RoutedEventArgs e) => PlaceFromMap(false);
    private void MoveFromMapClick(object sender, RoutedEventArgs e) => PlaceFromMap(true);

    private void PlaceFromMap(bool replace)
    {
        if (samplingGround || (replace && Selection < 0)) return;
        RunEdit(() =>
        {
            if (kind == EntryKind.Roads)
            {
                if (Pick is not { } pick) throw new InvalidDataException("Pick a road on the city map.");
                SiteRoad(pick.Road, replace);
                return;
            }

            if (mapPoint is not { } point) throw new InvalidDataException("Pick a position on the city map.");
            var snapped = SnapPick;
            Point plan = snapped?.Position.Plan ?? point;
            double? live = IsGroundPlacement ? SampledElevationAt(plan) : null;
            double elevation = live ?? (UseAutoElevation
                ? snapped?.Position.Y ?? ElevationAt(plan) ?? throw new InvalidDataException(
                    "No local height here. Sample live elevation, or turn off Auto elevation and enter Y.")
                : (!IsGroundPlacement ? snapped?.Position.Y : null) ?? Number(FieldY, "Elevation"));
            var position = new WorldPoint(plan.X, elevation, plan.Y);
            var previous = replace ? Current[Selection] : null;
            double heading = !replace && snapped is not null
                ? RoadHeading(snapped)
                : ReadHeading(previous as MatrixPlacement);
            Store(Positioned(position, heading, snapped?.Road.Name ?? "", previous), replace);
        });
    }

    private double ReadHeading(MatrixPlacement? previous)
    {
        double degrees = Number(FieldHeading, "Heading");
        return previous is not null && degrees == Degrees(previous.Heading)
            ? previous.Heading : degrees * (Math.PI / 180);
    }

    private void ReverseGridHeadingClick(object sender, RoutedEventArgs e)
    {
        if (!route.IsStartingGrid || kind != EntryKind.Checkpoints || Selection < 0 ||
            Current[Selection] is not Checkpoint checkpoint) return;

        double heading = Math.IEEERemainder(checkpoint.Heading + Math.PI, 2 * Math.PI);
        Store(checkpoint with { Heading = heading }, replace: true);
        Status.Text = "Reversed the selected grid heading.";
    }

    private void AlignCheckpointHeadingClick(object sender, RoutedEventArgs e)
    {
        if (kind != EntryKind.Checkpoints || Selection < 0) return;
        RunEdit(() =>
        {
            var position = new WorldPoint(Number(FieldX, "X"), Number(FieldY, "Elevation"), Number(FieldZ, "Z"));
            string name = FieldDetail.Text.Trim();
            foreach (var pick in catalog.Pick(position.Plan, 32))
            {
                if ((name.Length != 0 && pick.Road.Name != name) || Math.Abs(pick.Position.Y - position.Y) > 8 ||
                    RouteRoadAt(pick.Road.Name) is not { } road) continue;

                double heading = Math.IEEERemainder(HeadingAlongRoad(pick, road), 2 * Math.PI);
                FieldHeading.Text = Degrees(heading).ToString("R", NumericCulture);
                Status.Text = "Heading aligned to the route road. Click Apply to save it.";
                return;
            }

            throw new InvalidDataException(name.Length == 0
                ? "There is no route road near this checkpoint at its elevation."
                : $"'{name}' must be on the route and near this checkpoint at its elevation.");
        });
    }

    private RouteRoad? RouteRoadAt(string name)
    {
        var road = route.Entries<RouteRoad>(EntryKind.Roads).LastOrDefault(entry => entry.Name == name);
        if (road is null && route.StartingGridCourseName is { } courseName &&
            documents.FirstOrDefault(document => document.Name.Equals(courseName, StringComparison.OrdinalIgnoreCase)) is { } course)
            road = course.Entries<RouteRoad>(EntryKind.Roads).FirstOrDefault(entry => entry.Name == name);
        return road;
    }

    private static double HeadingAlongRoad(RoadPick pick, RouteRoad? road) =>
        pick.Heading + (road?.Against == true ? Math.PI : 0);

    private double RoadHeading(RoadPick pick) => HeadingAlongRoad(pick, RouteRoadAt(pick.Road.Name));

    private bool ConfiguredRoadDirection(bool? existing) =>
        MapDirection.SelectedIndex switch { 1 => false, 2 => true, _ => existing ?? false };

    private (bool Against, double? Gap) RoadDirection(CityRoad road, bool replace)
    {
        bool against = ConfiguredRoadDirection(replace ? ((RouteRoad)Current[Selection]).Against : null);
        int previous = replace ? Selection - 1 : Current.Count - 1;
        if (previous < 0 || catalog.Get(((RouteRoad)Current[previous]).Name) is not { } path)
            return (against, null);
        var exit = path.Exit(((RouteRoad)Current[previous]).Against);
        double forward = exit.DistanceTo(road.Entry(false));
        double reverse = exit.DistanceTo(road.Entry(true));
        if (!replace && MapDirection.SelectedIndex == 0) against = reverse < forward;
        return (against, against ? reverse : forward);
    }

    private void SiteRoad(CityRoad road, bool replace)
    {
        var (against, gap) = RoadDirection(road, replace);
        var prior = replace ? (RouteRoad)Current[Selection] : null;
        Store(new RouteRoad(road.Name, against, prior?.RoadWidth, prior?.DisplayWidth), replace);
        Status.Text += against ? " Against catalog direction." : " With catalog direction.";
        if (gap > 20) Status.Text += $" Gap to preceding road: {gap:0} m.";
    }

    private void Store(RouteEntry entry, bool replace)
    {
        int index = replace ? Selection : Current.Count;
        if (replace && SameEntry(Current[index], entry)) return;
        RecordHistory($"{(replace ? "editing" : "adding")} {Singular[(int)kind]} {index + 1}");
        if (replace) Current[index] = entry;
        else Current.Add(entry);
        if (kind == EntryKind.Scripted && route.ScriptedGroupKey is null)
            route.ScriptedGroupKey = $"RouteEditorScripted_{Guid.NewGuid():N}";
        SetDirty(true);
        Refresh(index);
        Status.Text = $"{(replace ? "Updated" : "Added")} {Singular[(int)kind]} {index + 1}.";
    }

    private void RunEdit(Action action)
    {
        try { action(); }
        catch (InvalidDataException exception) { Status.Text = exception.Message; }
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        int index = Selection;
        if (index < 0) return;
        RecordHistory($"removing {Singular[(int)kind]} {index + 1}");
        Current.RemoveAt(index);
        SetDirty(true);
        Refresh(Math.Min(index, Current.Count - 1));
        Status.Text = $"Removed {Singular[(int)kind]} {index + 1}.";
    }

    private void MoveUpClick(object sender, RoutedEventArgs e) => MoveEntry(Selection - 1);
    private void MoveDownClick(object sender, RoutedEventArgs e) => MoveEntry(Selection + 1);

    private void MoveToClick(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(MoveIndex.Text, NumberStyles.Integer, NumericCulture, out int destination)
            && destination >= 1 && destination <= Current.Count)
            MoveEntry(destination - 1);
        else Status.Text = $"Enter a position from 1 to {Current.Count}.";
    }

    private void MoveEntry(int destination)
    {
        int index = Selection;
        if (index < 0 || destination < 0 || destination >= Current.Count || index == destination) return;
        RecordHistory($"reordering {Singular[(int)kind]} {index + 1}");
        var entry = Current[index];
        Current.RemoveAt(index);
        Current.Insert(destination, entry);
        SetDirty(true);
        Refresh(destination);
        Status.Text = $"Moved {Singular[(int)kind]} {index + 1} to {destination + 1}.";
    }

    private void ZoomOutClick(object sender, RoutedEventArgs e) => Map.Zoom(1 / 1.35);
    private void ZoomInClick(object sender, RoutedEventArgs e) => Map.Zoom(1.35);
    private void FitCityClick(object sender, RoutedEventArgs e) => Map.FitCity();
    private void FitRouteClick(object sender, RoutedEventArgs e) => Map.FitRoute();

    private void NewClick(object sender, RoutedEventArgs e) => NewRoute();
    private void OpenClick(object sender, RoutedEventArgs e) => OpenRoute();
    private void SaveClick(object sender, RoutedEventArgs e) => SaveRoute();

    private void HeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrap = e.NewSize.Width < 1225;
        Grid.SetRow(HeaderCommands, wrap ? 1 : 0);
        Grid.SetColumn(HeaderCommands, wrap ? 0 : 2);
        Grid.SetColumnSpan(HeaderCommands, wrap ? 3 : 1);
        HeaderCommands.Margin = new Thickness(0, wrap ? 8 : 0, 0, 0);
        HeaderFileDivider.Visibility = wrap ? Visibility.Collapsed : Visibility.Visible;
    }

    private string publishInstall = "";

    private void PublishClick(object sender, RoutedEventArgs e)
    {
        var dialog = new PublishWindow(documents, route, publishInstall, filePath) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        publishInstall = dialog.Install.Text.Trim();
        if (gameBridgeInstall is null) HeaderFreeRoam.SetInstall(publishInstall);
        Status.Text = dialog.PublishedMessage;
    }

    private string? gameBridgeInstall;
    private readonly DispatcherTimer liveSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(225) };
    private GameSync? liveSync;
    private DateTime syncDeadline;
    private bool applyingGameDraft;

    private void StartLiveSync(string install, bool fromGame)
    {
        StopLiveSync();
        if (fromGame && !ConfirmSave()) return;
        try
        {
            string scripts = GameBridge.ScriptFolder(install);
            var sync = new GameSync(install, scripts, route, fromGame);
            sync.Start();
            liveSync = sync;
            syncDeadline = DateTime.UtcNow.AddSeconds(25);
            StopSyncButton.Visibility = Visibility.Visible;
            Status.Text = "Waiting for Live Sync. Switch back to Driver if it is paused.";
            liveSyncTimer.Start();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status.Text = exception.Message;
        }
    }

    private void LiveSyncTick()
    {
        if (liveSync is not { } sync) return;
        try
        {
            bool alreadyConnected = sync.GameSeen;
            if (sync.Read() is { } remote)
            {
                if (remote.BaseRevision != sync.Revision || sync.LocalChanged)
                {
                    StopLiveSync("Live Sync paused. Both drafts have edits. Start a new session and choose which draft to keep.");
                    return;
                }

                var updated = remote.Route;
                updated.PropGroupKey ??= route.PropGroupKey;
                updated.ScriptedGroupKey = route.ScriptedGroupKey ?? updated.ScriptedGroupKey;
                sync.Send(updated, remote.Token);
                ApplyGameDraft(updated);
                Status.Text = "Live Sync updated WPF from Driver.";
            }
            else if (!sync.GameSeen && DateTime.UtcNow >= syncDeadline)
                StopLiveSync("Driver did not join Live Sync. Load both updated scripts in offline free drive.");
            else if (sync.LocalChanged && !sync.WaitingForGame)
            {
                sync.Send(route);
                Status.Text = "Live Sync sent the WPF edit to Driver.";
            }
            else if (!alreadyConnected && sync.GameSeen)
                Status.Text = "Live Sync connected.";
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            // Retry while Driver briefly holds its log or request handle.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            StopLiveSync("Live Sync paused. " + exception.Message);
        }
    }

    private void ApplyGameDraft(RouteDocument updated)
    {
        applyingGameDraft = true;
        try
        {
            int selection = Selection;
            bool same = route.Name == updated.Name && route.PropGroupKey == updated.PropGroupKey &&
                route.ScriptedGroupKey == updated.ScriptedGroupKey && HistorySections.All(section =>
                    route[section].Count == updated[section].Count &&
                    route[section].Zip(updated[section], SameEntry).All(equal => equal));
            if (same) return;
            RecordHistory("Live Sync update from Driver");
            route.Name = updated.Name;
            route.PropGroupKey = updated.PropGroupKey;
            route.ScriptedGroupKey = updated.ScriptedGroupKey;
            foreach (var section in Enum.GetValues<EntryKind>())
            {
                route[section].Clear();
                route[section].AddRange(updated[section]);
            }

            updatingRoutePicker = true;
            RouteName.Text = route.Name;
            updatingRoutePicker = false;
            RefreshRoutePicker();
            Refresh(selection < Current.Count ? selection : Current.Count - 1);
            SetDirty(true);
        }
        finally { applyingGameDraft = false; }
    }

    private void StopSyncClick(object sender, RoutedEventArgs e) => StopLiveSync("Live Sync stopped.");

    private void StopLiveSync(string? message = null)
    {
        if (liveSync is not { } sync) return;
        liveSync = null;
        liveSyncTimer.Stop();
        StopSyncButton.Visibility = Visibility.Collapsed;
        try { sync.Stop(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (message is not null) message += " The game mailbox could not be updated.";
        }
        if (message is not null) Status.Text = message;
    }


    private TestDriveWindow? testDriveWindow;

    private void TestDriveClick(object sender, RoutedEventArgs e)
    {
        if (testDriveWindow is { } existing)
        {
            existing.SetRoutes(documents, route, filePath);
            existing.Activate();
            return;
        }

        var dialog = new TestDriveWindow(gameBridgeInstall ?? publishInstall, Map.UpdateGrid) { Owner = this };
        dialog.SetRoutes(documents, route, filePath);
        dialog.Closed += (_, _) => testDriveWindow = null;
        testDriveWindow = dialog;
        dialog.Show();
    }

    private void GameLinkClick(object sender, RoutedEventArgs e)
    {
        var dialog = new GameBridgeWindow(gameBridgeInstall ?? publishInstall, PropArchive()) { Owner = this };
        bool? accepted = dialog.ShowDialog();
        if (dialog.InstalledFolder is { } installed)
        {
            gameBridgeInstall = installed;
            HeaderFreeRoam.SetInstall(installed);
            HeaderFreeRoam.RefreshState();
        }
        if (accepted != true || dialog.SyncFromGame is not { } fromGame) return;
        gameBridgeInstall = dialog.Install.Text.Trim();
        HeaderFreeRoam.SetInstall(gameBridgeInstall);
        StartLiveSync(gameBridgeInstall, fromGame);
    }

    private void AddDocumentClick(object sender, RoutedEventArgs e)
    {
        string baseName = documents[0].Name.Trim();
        string name = baseName.Length > 0 && !documents.Any(document => document.Name == baseName + " Start")
            ? baseName + " Start"
            : baseName.Length > 0 && !documents.Any(document => document.Name == baseName + " Target")
                ? baseName + " Target" : "";
        RecordHistory("adding a route");
        var document = new RouteDocument { Name = name };
        documents = [.. documents, document];
        ShowRoute(document);
        RefreshRoutePicker();
        RouteName.Focus();
        RouteName.SelectAll();
        SetDirty(true);
        Status.Text = "Added a route document.";
    }

    private void RemoveDocumentClick(object sender, RoutedEventArgs e)
    {
        string name = RouteLabel(route);
        string effect = documents.Count == 1 ? " A new blank draft will open." : " Save Lua to keep the updated route list.";
        if (MessageBox.Show(this, $"Remove {name} from the editor?{effect}", Title, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            RemoveDocument();
    }

    private void RemoveDocument()
    {
        int index = RoutePicker.SelectedIndex;
        if (index < 0 || !ReferenceEquals(documents[index], route)) return;
        string name = RouteLabel(route);
        RecordHistory("removing a route");
        if (documents.Count == 1)
        {
            documents = [new RouteDocument()];
            filePath = null;
        }
        else documents = documents.Where(document => !ReferenceEquals(document, route)).ToArray();
        ShowRoute(documents[Math.Min(index, documents.Count - 1)]);
        RefreshRoutePicker();
        SetDirty(true);
        Map.FitRoute();
        Status.Text = $"Removed {name} from the editor.";
    }

    private void NewRoute()
    {
        if (!ConfirmSave()) return;
        SetDocuments([new RouteDocument()], null);
        Status.Text = "New route.";
    }

    private void OpenRoute()
    {
        var dialog = new OpenFileDialog { Filter = "Route Lua files (*.lua)|*.lua", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var loaded = LuaRoute.ReadAll(File.ReadAllText(dialog.FileName));
            int propCount = 0;
            string? propError = null;
            try { propCount = RegisteredProps.Attach(dialog.FileName, loaded); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                propError = $" Could not load registered props: {exception.Message}";
            }
            if (!ConfirmSave()) return;
            SetDocuments(loaded, dialog.FileName);
            Map.FitRoute();
            Status.Text = $"Opened {Path.GetFileName(dialog.FileName)}.";
            if (propCount > 0) Status.Text += $" Loaded {propCount} registered prop placements.";
            int scripted = loaded.Sum(document => document[EntryKind.Scripted].Count);
            if (scripted > 0) Status.Text += $" Loaded {scripted} scripted placements.";
            if (loaded.Count > 1) Status.Text += $" Use Route in file to switch between its {loaded.Count} routes.";
            if (propError is not null) Status.Text += propError;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status.Text = $"Could not open this route. {exception.Message}";
            MessageBox.Show(this, Status.Text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string RouteLabel(RouteDocument document)
    {
        if (string.IsNullOrWhiteSpace(document.Name)) return "(Unnamed route)";
        return document.IsStartingGrid ? $"{document.Name}  (starting grid)" : document.Name;
    }

    private void RefreshRoutePicker()
    {
        updatingRoutePicker = true;
        RoutePicker.ItemsSource = documents.Select(RouteLabel).ToArray();
        RoutePicker.SelectedIndex = documents.ToList().IndexOf(route);
        updatingRoutePicker = false;
        testDriveWindow?.SetRoutes(documents, route, filePath);
    }

    private void RoutePickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingRoutePicker || RoutePicker.SelectedIndex < 0) return;
        ShowRoute(documents[RoutePicker.SelectedIndex]);
        Map.FitRoute();
        Status.Text = $"Viewing {RouteLabel(route)}.";
    }

    private void ShowRoute(RouteDocument value)
    {
        renamingDocument = null;
        if (!ReferenceEquals(route, value)) StopLiveSync();
        route = value;
        updatingRoutePicker = true;
        RouteName.Text = route.Name;
        updatingRoutePicker = false;
        mapPoint = null;
        candidates = [];
        candidateIndex = 0;
        Refresh(Current.Count > 0 ? 0 : -1);
    }

    private void SetDocuments(IReadOnlyList<RouteDocument> values, string? path)
    {
        ClearHistory();
        documents = values;
        filePath = path;
        ShowRoute(values.FirstOrDefault(document => !document.IsStartingGrid
            && !document.Name.EndsWith(" Target", StringComparison.Ordinal)) ?? values[0]);
        RefreshRoutePicker();
        SetDirty(false);
    }

    private bool SaveRoute()
    {
        var named = documents.Select(document => (Route: document, Name: document.Name.Trim())).ToArray();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, routeName) in named)
        {
            if (routeName.Length == 0 || usedNames.Add(routeName)) continue;
            Status.Text = $"Several routes in this file are named '{routeName}'.";
            MessageBox.Show(this, Status.Text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        string timestamp = $"Route_{DateTime.Now:yyyyMMdd_HHmmss}";
        int suffix = 1;
        for (int i = 0; i < named.Length; i++)
        {
            if (named[i].Name.Length > 0) continue;
            string generated = timestamp;
            while (!usedNames.Add(generated)) generated = $"{timestamp}_{++suffix}";
            named[i].Name = generated;
        }

        string name = named.First(entry => ReferenceEquals(entry.Route, route)).Name;
        string stem = new(name.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_'
            ? character : '_').Take(55).ToArray());
        var dialog = new SaveFileDialog
        {
            Filter = "Route Lua files (*.lua)|*.lua", DefaultExt = ".lua", AddExtension = true,
            FileName = filePath is null ? $"RouteEditor_{stem}.lua" : Path.GetFileName(filePath),
            InitialDirectory = filePath is null ? "" : Path.GetDirectoryName(filePath),
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return false;

        string pending = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, LuaRoute.WriteAll(named));
            File.Move(pending, dialog.FileName, overwrite: true);
            UpdateHistoryPaths(filePath, dialog.FileName);
            filePath = dialog.FileName;
            foreach (var (document, routeName) in named) document.Name = routeName;
            updatingRoutePicker = true;
            RouteName.Text = route.Name;
            updatingRoutePicker = false;
            RefreshRoutePicker();
            SetDirty(false);
            Status.Text = $"Saved {dialog.FileName}";
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(pending); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            Status.Text = $"Could not save this route. {exception.Message}";
            MessageBox.Show(this, Status.Text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool ConfirmSave()
    {
        if (!dirty) return true;
        return MessageBox.Show(this, "Save this route file before continuing?", Title, MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveRoute(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!ConfirmSave()) e.Cancel = true;
        if (!e.Cancel) StopLiveSync();
        base.OnClosing(e);
    }

}
