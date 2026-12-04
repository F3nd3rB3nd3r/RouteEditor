using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DsfRouteEditor;

public partial class MainWindow
{
    private sealed record Shortcut(string Keys, string Description, Action Execute,
        (Key Key, ModifierKeys Modifiers)[] Gestures, bool Repeat = false);

    private Shortcut[] shortcuts = [];

    private void InitializeShortcuts()
    {
        const ModifierKeys ctrl = ModifierKeys.Control;
        const ModifierKeys shift = ModifierKeys.Shift;
        const ModifierKeys plain = ModifierKeys.None;
        shortcuts =
        [
            new("A", "Add at map pick", () => ClickShortcut(AddFromPickButton), [(Key.A, plain)]),
            new("Shift+A / Ctrl+Enter", "Apply to selected", () => ClickShortcut(ApplyButton),
                [(Key.A, shift), (Key.Enter, ctrl)]),
            new("M", "Move to map pick", () => ClickShortcut(MoveToPickButton), [(Key.M, plain)]),
            new("C", "Cycle nearby roads", () => ClickShortcut(CycleButton), [(Key.C, plain)]),
            new("Delete", "Remove selected", () => ClickShortcut(RemoveButton), [(Key.Delete, plain)]),
            new("F", "Fit route", Map.FitRoute, [(Key.F, plain)]),
            new("Shift+F", "Whole city", Map.FitCity, [(Key.F, shift)]),
            new("Ctrl+N", "New route", NewRoute, [(Key.N, ctrl)]),
            new("Ctrl+O", "Open Lua", OpenRoute, [(Key.O, ctrl)]),
            new("Ctrl+S", "Save Lua", () => SaveRoute(), [(Key.S, ctrl)]),
            new("Ctrl+Z", "Undo route edit", () => StepHistory(forward: false), [(Key.Z, ctrl)], Repeat: true),
            new("Ctrl+Y / Ctrl+Shift+Z or Y", "Redo route edit", () => StepHistory(forward: true),
                [(Key.Y, ctrl), (Key.Z, ctrl | shift), (Key.Y, ctrl | shift)], Repeat: true),
            new("F1", "Show or hide shortcuts", ToggleShortcutHelp, [(Key.F1, plain)])
        ];
        ShortcutRows.ItemsSource = shortcuts;
    }

    private void ShortcutHelpClick(object sender, RoutedEventArgs e) => ToggleShortcutHelp();

    private void ToggleShortcutHelp() =>
        ShortcutHelp.Visibility = ShortcutHelp.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private static void ClickShortcut(Button button)
    {
        if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void OnShortcut(object sender, KeyEventArgs e)
    {
        if (HandleShortcut(e.Key, Keyboard.Modifiers, Keyboard.FocusedElement ?? e.OriginalSource as IInputElement, e.IsRepeat))
            e.Handled = true;
    }

    private bool HandleShortcut(Key key, ModifierKeys modifiers, IInputElement? focus, bool repeat)
    {
        if (Map.IsMouseCaptured) return false;
        bool textField = focus is TextBoxBase or PasswordBox;
        bool dropdown = focus is ComboBox or ComboBoxItem;

        if ((textField || dropdown) && key != Key.F1 && (modifiers is ModifierKeys.None or ModifierKeys.Shift ||
            key is Key.Y or Key.Z)) return false;
        if (dropdown && key == Key.Enter) return false;

        var shortcut = shortcuts.FirstOrDefault(entry => entry.Gestures.Contains((key, modifiers)));
        if (shortcut is null) return false;
        if (!repeat || shortcut.Repeat) shortcut.Execute();
        return true;
    }
}
