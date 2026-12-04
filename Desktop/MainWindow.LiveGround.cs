using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DsfRouteEditor;

public partial class MainWindow
{
    private WorldPoint? sampledGround;
    private bool samplingGround;

    private bool IsGroundPlacement => kind is EntryKind.Props or EntryKind.Scripted;

    private RoadPick? SnapPick => !freePick && Snap.IsChecked == true ? Pick : null;

    private double? SampledElevationAt(Point point) =>
        sampledGround is { } sample && (sample.Plan - point).LengthSquared < 0.0004 ? sample.Y : null;

    private async void SampleGroundClick(object sender, RoutedEventArgs e)
    {
        if (samplingGround || !IsGroundPlacement || mapPoint is not { } point) return;
        var snapped = SnapPick;
        Point requested = snapped?.Position.Plan ?? point;
        var document = route;
        try
        {
            string install = gameBridgeInstall ?? publishInstall;
            string scripts = GameBridge.ScriptFolder(install);
            sampledGround = null;
            double hint = (UseAutoElevation ? snapped?.Position.Y ?? ElevationAt(requested) : null)
                ?? Number(FieldY, "Elevation");
            long offset = GameBridge.LogLength(install);
            string id = GameBridge.RequestMapGround(scripts, new(requested.X, hint, requested.Y));
            samplingGround = true;
            UpdateMap();
            Status.Text = "Waiting for Driver to sample the map pick.";
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (GameBridge.ReadMapGround(install, id, ref offset) is { } reply)
                {
                    if (reply.Error is { } error) throw new InvalidDataException(error);
                    if (reply.Pose is not { Source: "map-ground" } pose ||
                        (pose.Position.Plan - requested).LengthSquared >= 0.0004)
                        throw new InvalidDataException("Driver returned ground for a different position.");
                    if (!ReferenceEquals(route, document) || !IsGroundPlacement ||
                        (SnapPick?.Position.Plan ?? mapPoint) != requested)
                    {
                        Status.Text = "The map pick changed. Sample the new position to use live elevation.";
                        return;
                    }

                    sampledGround = pose.Position;
                    Status.Text = $"Driver sampled Y {pose.Position.Y:0.00} m. Add or move the placement at the map pick.";
                    return;
                }
                await Task.Delay(150);
            }
            Status.Text = "Driver did not reply. Load the updated game tools and keep the game running.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Status.Text = exception.Message;
        }
        finally
        {
            samplingGround = false;
            UpdateMap();
        }
    }
}

