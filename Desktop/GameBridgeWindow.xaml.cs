using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace DsfRouteEditor;

public partial class GameBridgeWindow : Window
{
    private readonly string? propArchive;
    internal bool? SyncFromGame { get; private set; }
    internal string? InstalledFolder { get; private set; }

    internal GameBridgeWindow(string install, string? propArchive)
    {
        this.propArchive = propArchive;
        InitializeComponent();
        Install.Text = install;
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a Driver San Francisco installation" };
        if (Directory.Exists(Install.Text)) dialog.InitialDirectory = Install.Text;
        if (dialog.ShowDialog(this) == true) Install.Text = dialog.FolderName;
    }

    private void InstallClick(object sender, RoutedEventArgs e) => Run(() =>
    {
        string scripts = GameBridge.ScriptFolder(Install.Text);
        GameBridge.InstallGameEditor(scripts);
        InstalledFolder = Install.Text.Trim();
        using var previews = new PropPreviews(propArchive);
        bool hasArchive = previews.ArchiveAvailable;
        string manifest = hasArchive
            ? "DSFPROP1\n" + string.Join("\n", PropPreviews.Choices.Where(choice => previews.HasMesh(choice.Model)).Select(choice => choice.Name)) + "\n"
            : "unavailable\n";
        string manifestPath = Path.Combine(scripts, "RouteEditorPropMeshes.dat");
        if (!File.Exists(manifestPath) || File.ReadAllText(manifestPath) != manifest)
            GameBridge.Write(manifestPath, manifest);
        ConsoleCommand.Focus();
        ConsoleCommand.SelectAll();
        StatusText.Text = hasArchive
            ? "Game tools and prop mesh list installed. Run the command above in the game console."
            : "Game tools installed. Open a city archive in WPF and reinstall to enable the in-game prop mesh filter.";
    });

    private void SyncGameClick(object sender, RoutedEventArgs e) => StartSync(true);
    private void SyncDesktopClick(object sender, RoutedEventArgs e) => StartSync(false);

    private void StartSync(bool fromGame) => Run(() =>
    {
        string scripts = GameBridge.ScriptFolder(Install.Text);
        if (!File.Exists(Path.Combine(scripts, GameBridge.ScriptName)) || !File.Exists(Path.Combine(scripts, "RouteEditor.lua")))
            throw new InvalidDataException("Install game tools and load both Lua scripts in Driver first.");
        SyncFromGame = fromGame;
        DialogResult = true;
    });

    private void Run(Action operation)
    {
        try { operation(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            StatusText.Text = exception.Message;
        }
    }
}
