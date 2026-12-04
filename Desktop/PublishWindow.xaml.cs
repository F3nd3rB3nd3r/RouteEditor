using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DsfRouteEditor;

public partial class PublishWindow : Window
{
    private sealed record Choice(string Name, RouteDocument Route)
    {
        public override string ToString() => Name;
    }

    private string? loadedInstall;
    private (PublishMode Mode, string Name)? checkedEvent;
    internal string? PublishedMessage { get; private set; }

    internal PublishWindow(IReadOnlyList<RouteDocument> routes, RouteDocument selected, string install, string? sourceFile)
    {
        InitializeComponent();
        var choices = routes.Select((route, i) => new Choice(
            string.IsNullOrWhiteSpace(route.Name) ? $"Unnamed route {i + 1}" : route.Name, route)).ToArray();
        Course.ItemsSource = Start.ItemsSource = Target.ItemsSource = choices;
        var course = choices.FirstOrDefault(x => x.Route == selected &&
            !IsStart(x.Route.Name) && !IsRole(x.Route.Name, "Target"))
            ?? choices.FirstOrDefault(x => !IsStart(x.Route.Name) && !IsRole(x.Route.Name, "Target"));
        Course.SelectedItem = course;
        var start = choices.FirstOrDefault(x => x.Route.Name.Equals(course?.Route.Name + " Start", StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault(x => IsStart(x.Route.Name));
        Start.SelectedItem = start;
        Target.SelectedItem = choices.FirstOrDefault(x => IsRole(x.Route.Name, "Target"));
        string routeTitle = course?.Route.Name ?? selected.Name;
        EventName.Text = Regex.Replace(routeTitle, @" \[RE\d+\](?: Start| Target)?$", "");
        Mode.ItemsSource = ModularPublisher.Modes.Concat(ModularPublisher.QualifyingModes).ToArray();
        Mode.SelectedItem = ModularPublisher.ModeForRouteFile(sourceFile);
        Install.Text = install;
        RefreshOptions();
    }

    private static bool IsStart(string name) => IsRole(name, "Start") || IsRole(name, "Spawn");

    private static bool IsRole(string name, string role)
    {
        Match published = Regex.Match(name, @" \[RE\d+\](?: (Start|Target))?$");
        return published.Success ? published.Groups[1].Value == role
            : name.Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries)
                .Contains(role, StringComparer.OrdinalIgnoreCase);
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Mode.SelectedItem is not PublishMode mode) return;
        ModeNotes.Text = mode.Notes;
        CourseRow.Visibility = VisibleWhen(mode.Geometry.Length > 0);
        CourseLabel.Text = mode.Geometry switch
        {
            "getaway" => "Getaway route",
            "lead" => "Lead vehicle route",
            "bases" => "Bases and flag",
            _ => "Course"
        };
        StartLabel.Text = mode.Key switch
        {
            _ when mode.Qualifying is not null => "Qualifying route and spawns",
            "burning rubber" => "Starting grid and torches",
            "rush down" => "Team grids and objective",
            "takedown" => "Pursuit grid and getaway spawn",
            "tag" or "trail blazer" => "Spawn positions",
            _ => "Starting grid"
        };
        if ((mode.Geometry == "bases" || mode.Qualifying is not null) && Start.SelectedItem is null &&
            Course.SelectedItem is Choice course && course.Route[EntryKind.Checkpoints].Count >= mode.Starts)
            Start.SelectedItem = course;
        MaxPointsRow.Visibility = VisibleWhen(mode.Qualifying is not null);
        PresetRow.Visibility = VisibleWhen(mode.Qualifying is null);
        UpdateTrafficVisibility();
        Target.IsEnabled = mode.Key == "sprint race";
        TargetRow.Visibility = VisibleWhen(Target.IsEnabled);
        LapsRow.Visibility = VisibleWhen(mode.Key == "pure race");
        RadiusRow.Visibility = VisibleWhen(mode.Key == "rush down");
        VehicleLabel.Text = mode.Key == "takedown" ? "Pursuit vehicle set" : "Vehicle set";
        RefreshExistingEvent();
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a ModularMP installation" };
        if (Directory.Exists(Install.Text)) dialog.InitialDirectory = Install.Text;
        if (dialog.ShowDialog(this) != true) return;
        Install.Text = dialog.FolderName;
        RefreshOptions();
    }

    private void InstallChanged(object sender, RoutedEventArgs e) => RefreshOptions();

    private bool RefreshOptions()
    {
        if (loadedInstall == Install.Text.Trim()) return true;
        try
        {
            var options = ModularPublisher.InstalledOptions(Install.Text);
            Vehicle.ItemsSource = options.Vehicles;
            Mood.ItemsSource = options.Moods;
            Preset.ItemsSource = options.Traffic;
            Vehicle.SelectedIndex = Mood.SelectedIndex = Preset.SelectedIndex = -1;
            Laps.Clear();
            Radius.Clear();
            MaxPoints.Clear();
            Zones.Clear();
            loadedInstall = Install.Text.Trim();
            checkedEvent = null;
            StatusText.Text = "";
            RefreshExistingEvent();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            loadedInstall = null;
            checkedEvent = null;
            ExistingEventStatus.Visibility = Visibility.Collapsed;
            PublishButton.Content = "Publish event";
            StatusText.Text = exception.Message;
            return false;
        }
    }

    private void EventNameChanged(object sender, TextChangedEventArgs e) => RefreshExistingEvent();

    private void RefreshExistingEvent()
    {
        if (loadedInstall is null || Mode.SelectedItem is not PublishMode mode) return;
        string name = EventName.Text.Trim();
        if (checkedEvent is { } previous && previous.Mode == mode &&
            previous.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return;

        checkedEvent = (mode, name);
        ExistingEventStatus.Visibility = Visibility.Collapsed;
        PublishButton.Content = "Publish event";
        try
        {
            if (ModularPublisher.FindExisting(loadedInstall, mode, name) is not { } entry) return;
            ExistingEventStatus.Visibility = Visibility.Visible;
            ExistingEventStatus.Text = entry.CanUpdate
                ? $"{mode} route {entry.Slot} already uses this name. Its saved settings are loaded. Updating replaces that event."
                : $"{mode} route {entry.Slot} already uses this name. Its available settings are loaded. Publishing creates a separate event.";
            if (entry.CanUpdate) PublishButton.Content = "Update event";

            Vehicle.SelectedItem = entry.Vehicle is { } vehicle && Vehicle.Items.Contains(vehicle) ? vehicle : null;
            Mood.SelectedItem = entry.Mood is { } mood && Mood.Items.Contains(mood) ? mood : null;
            Preset.SelectedItem = Preset.Items.OfType<TrafficPreset>().FirstOrDefault(preset => preset.Id == entry.Traffic);
            if (Preset.SelectedItem is TrafficPreset { Id: >= 0, Variants: > 1 } preset)
            {
                Variant.SelectedIndex = entry.Variant switch
                {
                    int variant when variant >= 0 && variant < preset.Variants => variant + 1,
                    null when entry.CanUpdate => 0,
                    _ => -1
                };
            }
            Laps.Text = entry.Laps?.ToString(CultureInfo.InvariantCulture) ?? "";
            Radius.Text = entry.Radius?.ToString(CultureInfo.InvariantCulture) ?? "";
            MaxPoints.Text = entry.MaxPoints?.ToString(CultureInfo.InvariantCulture) ?? "";
            Zones.Text = entry.Zones;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ExistingEventStatus.Text = $"Could not check existing event settings. {exception.Message}";
            ExistingEventStatus.Visibility = Visibility.Visible;
        }
    }

    private static Visibility VisibleWhen(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Variant is null || TrafficExclusionsRow is null) return;
        Variant.ItemsSource = Preset.SelectedItem switch
        {
            TrafficPreset { Id: -1 } => new[] { "Off" },
            TrafficPreset { Variants: 1 } => new[] { "0 (only variant)" },
            TrafficPreset { Variants: > 1 } preset => new[] { "Random" }.Concat(
                Enumerable.Range(0, preset.Variants).Select(i => i.ToString(CultureInfo.InvariantCulture))),
            _ => Array.Empty<string>()
        };
        Variant.IsEnabled = Preset.SelectedItem is TrafficPreset { Id: >= 0, Variants: > 1 };
        Variant.SelectedIndex = Variant.Items.Count == 1 ? 0 : -1;
        UpdateTrafficVisibility();
    }

    private void UpdateTrafficVisibility()
    {
        bool qualifying = Mode.SelectedItem is PublishMode { Qualifying: not null };
        VariantRow.Visibility = VisibleWhen(!qualifying && Preset.SelectedItem is TrafficPreset { Id: >= 0 });
        TrafficExclusionsRow.Visibility = VisibleWhen(!qualifying && Preset.SelectedItem is not TrafficPreset { Id: -1 });
    }

    private void PublishClick(object sender, RoutedEventArgs e)
    {
        if (!RefreshOptions() || Mode.SelectedItem is not PublishMode mode) return;
        try
        {
            var start = (Start.SelectedItem as Choice)?.Route ??
                throw new InvalidDataException("Choose a starting-grid document. You can add one from the route editor.");
            int? laps = null;
            if (mode.Key == "pure race")
                laps = int.TryParse(Laps.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int lapCount)
                    ? lapCount : throw new InvalidDataException("Enter a whole number for laps.");
            double? radius = null;
            if (mode.Key == "rush down")
                radius = double.TryParse(Radius.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                    ? parsed : throw new InvalidDataException("Enter a valid objective radius.");
            var vehicle = Vehicle.SelectedItem as string ?? throw new InvalidDataException("Choose a vehicle set.");
            var mood = Mood.SelectedItem as string ?? throw new InvalidDataException("Choose a mood.");
            bool qualifying = mode.Qualifying is not null;
            int? maxPoints = null;
            if (qualifying)
                maxPoints = int.TryParse(MaxPoints.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int points)
                    ? points : throw new InvalidDataException("Enter a whole number for max points.");
            var preset = qualifying ? null : Preset.SelectedItem as TrafficPreset ??
                throw new InvalidDataException("Choose a traffic preset or Off.");
            int? variant = preset switch
            {
                { Id: >= 0, Variants: 1 } => 0,
                { Id: >= 0, Variants: > 1 } when Variant.SelectedIndex < 0 =>
                    throw new InvalidDataException("Choose a traffic variant or Random."),
                { Id: >= 0, Variants: > 1 } when Variant.SelectedIndex > 0 => Variant.SelectedIndex - 1,
                _ => null
            };
            var settings = new PublishEvent(mode, EventName.Text.Trim(), start,
                mode.Geometry.Length > 0 ? (Course.SelectedItem as Choice)?.Route : null,
                mode.Key == "sprint race" ? (Target.SelectedItem as Choice)?.Route : null,
                vehicle, mood, preset, variant, laps, radius, qualifying ? "" : Zones.Text) { MaxPoints = maxPoints };
            int index = ModularPublisher.Publish(Install.Text, settings);
            PublishedMessage = $"Published ?{settings.Name}? as {mode} event {index}. Restart the game and enter the Party Bus to load it.";
            DialogResult = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            StatusText.Text = exception.Message;
        }
    }
}
