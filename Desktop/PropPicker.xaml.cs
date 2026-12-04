using System.Windows;
using System.Windows.Controls;

namespace DsfRouteEditor;

public partial class PropPicker : Window
{
    private readonly PropPreviews previews;
    private readonly string initialName;

    internal string? SelectedProp { get; private set; }

    internal PropPicker(string? path, string name)
    {
        previews = new PropPreviews(path);
        initialName = name;
        InitializeComponent();
        ShowChoices();
    }

    private void FocusSearch(object sender, RoutedEventArgs e) => Search.Focus();

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Choices is not null) ShowChoices();
    }

    private void ShowChoices()
    {
        string query = Search.Text.Trim().Replace('_', ' ');
        string preferred = (Choices.SelectedItem as PropChoice)?.Name ?? initialName;
        var filtered = PropPreviews.Choices.Where(choice =>
            choice.Name.Replace('_', ' ').Contains(query, StringComparison.OrdinalIgnoreCase)
            && previews.HasMesh(choice.Model)).ToArray();
        Choices.ItemsSource = filtered;
        Choices.SelectedItem = filtered.FirstOrDefault(choice => choice.Name == preferred) ?? filtered.FirstOrDefault();
        if (Choices.SelectedItem is not null) Choices.ScrollIntoView(Choices.SelectedItem);
        RefreshPreview();
    }

    private void ChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Preview is not null) RefreshPreview();
    }

    private void RefreshPreview()
    {
        var choice = Choices.SelectedItem as PropChoice;
        Preview.Source = choice is null ? null : previews.Image(choice.Model);
        Choose.IsEnabled = choice is not null;
        PreviewLabel.Text = choice is not null ? choice.Name : previews.ArchiveAvailable
            ? "No matching props with a mesh." : "Open a city archive to browse prop models.";
    }

    private void ChooseClick(object sender, RoutedEventArgs e)
    {
        if (Choices.SelectedItem is not PropChoice choice) return;
        SelectedProp = choice.Name;
        DialogResult = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        previews.Dispose();
        base.OnClosed(e);
    }
}
