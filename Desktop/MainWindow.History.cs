using System.Windows;
using System.Windows.Controls;

namespace DsfRouteEditor;

public partial class MainWindow
{
    private const int HistoryLimit = 10;
    private static readonly EntryKind[] HistorySections = Enum.GetValues<EntryKind>();
    private readonly List<HistoryStep> undo = [];
    private readonly List<HistoryStep> redo = [];
    private long nextRevision;
    private long editRevision;
    private long? savedRevision;
    private RouteDocument? renamingDocument;

    private sealed record DocumentState(RouteDocument Document, string Name, string? PropGroup, string? ScriptedGroup, RouteEntry[][] Sections);
    private sealed record HistoryStep(string Label, long Revision, string? Path, RouteDocument SelectedRoute,
        EntryKind Kind, int SelectedEntry, DocumentState[] Documents);

    private HistoryStep CaptureHistory(string label) => new(label, editRevision, filePath, route, kind, Selection,
        documents.Select(document => new DocumentState(document, document.Name, document.PropGroupKey, document.ScriptedGroupKey,
            HistorySections.Select(section => document[section].ToArray()).ToArray())).ToArray());

    private static void PushHistory(List<HistoryStep> stack, HistoryStep step)
    {
        if (stack.Count == HistoryLimit) stack.RemoveAt(0);
        stack.Add(step);
    }

    private void RecordHistory(string label, bool rename = false)
    {
        if (rename && ReferenceEquals(renamingDocument, route)) return;
        PushHistory(undo, CaptureHistory(label));
        redo.Clear();
        renamingDocument = rename ? route : null;
        editRevision = ++nextRevision;
        RefreshHistoryButtons();
    }

    private void ClearHistory()
    {
        undo.Clear();
        redo.Clear();
        renamingDocument = null;
        editRevision = ++nextRevision;
        RefreshHistoryButtons();
    }

    private void RouteNameLostFocus(object sender, RoutedEventArgs e) => renamingDocument = null;

    private void RefreshHistoryButtons()
    {
        UndoButton.IsEnabled = undo.Count > 0;
        RedoButton.IsEnabled = redo.Count > 0;
        UndoButton.ToolTip = undo.Count == 0 ? "Undo (Ctrl+Z)" : $"Undo {undo[^1].Label} (Ctrl+Z)";
        RedoButton.ToolTip = redo.Count == 0 ? "Redo (Ctrl+Y)" : $"Redo {redo[^1].Label} (Ctrl+Y)";
    }

    private void UndoClick(object sender, RoutedEventArgs e) => StepHistory(forward: false);
    private void RedoClick(object sender, RoutedEventArgs e) => StepHistory(forward: true);

    private void StepHistory(bool forward)
    {
        var source = forward ? redo : undo;
        var target = forward ? undo : redo;
        if (source.Count == 0) return;

        var step = source[^1];
        source.RemoveAt(source.Count - 1);
        PushHistory(target, CaptureHistory(step.Label));
        renamingDocument = null;
        editRevision = step.Revision;
        filePath = step.Path;

        foreach (var state in step.Documents)
        {
            var document = state.Document;
            document.Name = state.Name;
            document.PropGroupKey = state.PropGroup;
            document.ScriptedGroupKey = state.ScriptedGroup;
            foreach (var section in HistorySections)
            {
                document[section].Clear();
                document[section].AddRange(state.Sections[(int)section]);
            }
        }
        documents = step.Documents.Select(state => state.Document).ToArray();
        ShowRoute(step.SelectedRoute);
        var tab = KindTabs.Children.OfType<RadioButton>().First(button => Equals(button.Tag, step.Kind.ToString()));
        tab.IsChecked = true;
        RefreshRoutePicker();
        Refresh(Math.Clamp(step.SelectedEntry, -1, Current.Count - 1));
        SetDirty(editRevision != savedRevision);
        if (liveSync is { } sync && ReferenceEquals(route, sync.Route)) sync.LocalChanged = true;
        RefreshHistoryButtons();
        Status.Text = (forward ? "Redid " : "Undid ") + step.Label + ".";
    }

    private void UpdateHistoryPaths(string? original, string? saved)
    {
        renamingDocument = null;
        foreach (var stack in new[] { undo, redo })
            for (int i = 0; i < stack.Count; i++)
                if (stack[i].Path == original) stack[i] = stack[i] with { Path = saved };
    }

    private static bool SameEntry(RouteEntry first, RouteEntry second)
    {
        return first.Equals(second) ||
            first is MatrixPlacement a && second is MatrixPlacement b &&
            a.Matrix.AsSpan().SequenceEqual(b.Matrix) && (a with { Matrix = b.Matrix }).Equals(b);
    }
}

