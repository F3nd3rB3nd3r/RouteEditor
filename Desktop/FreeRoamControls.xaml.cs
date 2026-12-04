using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DsfRouteEditor;

public partial class FreeRoamControls : UserControl
{
    private const string Prefix = "[Lua] [Route link free roam] ";
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Stopwatch wait = new();
    private string install = "";
    private long offset;
    private string? pending;
    private bool awaitingState;
    private bool available;
    private bool trafficDisabled;
    private bool hotspotsHidden;
    private bool compact;

    public bool Compact
    {
        get => compact;
        set
        {
            compact = value;
            FreeRoamHeading.Visibility = FreeRoamStatus.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            TrafficButton.Margin = new Thickness(0, 0, 6, compact ? 0 : 4);
            HotspotsButton.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 6, 4);
            TrafficButton.Padding = HotspotsButton.Padding = compact ? new Thickness(7, 6, 7, 6) : new Thickness(8, 4, 8, 4);
            UpdateButtons();
        }
    }

    public FreeRoamControls()
    {
        InitializeComponent();
        timer.Tick += (_, _) =>
        {
            try { ReadState(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                timer.Stop();
                CompleteRequest();
                available = false;
                FreeRoamStatus.Text = exception.Message;
                UpdateButtons();
            }
        };
        Loaded += (_, _) => Connect();
        Unloaded += (_, _) =>
        {
            timer.Stop();
            CompleteRequest();
        };
    }

    internal void SetInstall(string path)
    {
        path = path.Trim();
        if (path.Equals(install, StringComparison.OrdinalIgnoreCase)) return;
        install = path;
        if (IsLoaded) Connect();
    }

    private void Connect()
    {
        timer.Stop();
        CompleteRequest();
        available = trafficDisabled = hotspotsHidden = false;
        UpdateButtons();
        RefreshState();
    }

    internal void RefreshState() => Send("freeroam");
    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshState();
    private void TrafficClick(object sender, RoutedEventArgs e)
    {
        if (available) Send("traffic", !trafficDisabled);
        else RefreshState();
    }

    private void HotspotsClick(object sender, RoutedEventArgs e)
    {
        if (available) Send("hotspots", !hotspotsHidden);
        else RefreshState();
    }

    private void Send(string channel, bool? desired = null)
    {
        if (pending is not null || (desired.HasValue && !available)) return;
        try
        {
            string scripts = GameBridge.ScriptFolder(install);
            if (!File.Exists(Path.Combine(scripts, GameBridge.ScriptName)))
                throw new InvalidDataException("Install game tools and load them in Driver to use these controls.");

            if (!timer.IsEnabled) offset = GameBridge.LogLength(install);
            string id = Guid.NewGuid().ToString("N");
            string value = desired is { } enabled ? (enabled ? "\t1" : "\t0") : "";
            GameBridge.Write(Path.Combine(scripts, "RouteEditorBridge." + channel), $"DSFF1\t{id}{value}\n");
            pending = id;
            awaitingState = !desired.HasValue;
            wait.Restart();
            timer.Start();
            FreeRoamStatus.Text = "Waiting for Driver…";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            FreeRoamStatus.Text = exception.Message;
        }
        UpdateButtons();
    }

    private void ReadState()
    {
        foreach (string line in GameBridge.ReadMessages(install, Prefix, ref offset))
        {
            var fields = line.Split('\t', 6);
            if (fields.Length < 4 || fields[0] != "DSFF1") continue;
            bool acknowledged = fields[1] == pending;
            if (acknowledged && fields[2] == "error")
            {
                CompleteRequest();
                FreeRoamStatus.Text = fields[3];
                continue;
            }
            if (fields.Length != 6 || (fields[1] != "-" && !Guid.TryParseExact(fields[1], "N", out _)) ||
                fields[2] is not ("0" or "1") || fields[3] is not ("0" or "1") || fields[4] is not ("0" or "1")) continue;

            available = fields[2] == "1";
            trafficDisabled = fields[3] == "1";
            hotspotsHidden = fields[4] == "1";
            if (acknowledged || awaitingState)
            {
                CompleteRequest();
                FreeRoamStatus.Text = fields[5];
            }
            if (!available)
                FreeRoamStatus.Text = "Use these controls in offline free drive.";
            else if (!acknowledged && pending is null && fields[1] == "-")
                FreeRoamStatus.Text = "";
        }
        if (pending is not null && wait.Elapsed > TimeSpan.FromSeconds(15))
        {
            CompleteRequest();
            available = false;
            FreeRoamStatus.Text = "Driver hasn’t replied. Load the updated game tools and check again.";
        }
        UpdateButtons();
    }

    private void CompleteRequest()
    {
        pending = null;
        awaitingState = false;
        wait.Reset();
    }

    private void UpdateButtons()
    {
        TrafficButton.IsEnabled = HotspotsButton.IsEnabled = (available || compact) && pending is null;
        TrafficButton.Content = available ? $"Traffic: {(trafficDisabled ? "OFF" : "ON")}" : "Traffic";
        HotspotsButton.Content = available ? $"Events & Garages: {(hotspotsHidden ? "OFF" : "ON")}" : "Events & Garages";
        RefreshButton.Visibility = available || compact ? Visibility.Collapsed : Visibility.Visible;
        RefreshButton.IsEnabled = pending is null;

        string? status = pending is not null || !available ? FreeRoamStatus.Text : null;
        string trafficTip = status ?? (trafficDisabled ? "Traffic and cop events are off. Click to restore them."
            : "Traffic and cop events are on. Click to turn them off.");
        string hotspotsTip = status ?? (hotspotsHidden ? "Challenges, dares and garages are hidden. Click to restore them."
            : "Challenges, dares and garages are visible. Click to hide them.");
        TrafficButton.ToolTip = trafficTip;
        HotspotsButton.ToolTip = hotspotsTip;
        System.Windows.Automation.AutomationProperties.SetHelpText(TrafficButton, trafficTip);
        System.Windows.Automation.AutomationProperties.SetHelpText(HotspotsButton, hotspotsTip);
    }
}
