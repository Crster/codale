using Codale.Core.Text;

namespace Codale.App.Views;

/// <summary>Tracks prompt edits, including inline attachment pills, independently of RichEdit's history.</summary>
internal sealed class PromptHistory(PromptEditor editor)
{
    private sealed record Snapshot(string Text, int Caret, PromptPill[] Pills);

    private const int MaxHistory = 200;
    private const int CoalesceMilliseconds = 900;
    private readonly List<Snapshot> _undo = [];
    private readonly List<Snapshot> _redo = [];
    private Snapshot _last = new("", 0, []);
    private long? _lastChange;
    private bool _restoring;

    public void Record()
    {
        if (_restoring) return;

        var current = Capture();
        if (current.Text == _last.Text && current.Pills.AsSpan().SequenceEqual(_last.Pills))
            return;

        var now = Environment.TickCount64;
        var small = Math.Abs(current.Text.Length - _last.Text.Length) == 1 &&
            current.Pills.Length == _last.Pills.Length;
        if (!small || _undo.Count == 0 || _lastChange is not { } lastChange || now - lastChange >= CoalesceMilliseconds)
        {
            _undo.Add(_last);
            if (_undo.Count > MaxHistory) _undo.RemoveAt(0);
        }

        _redo.Clear();
        _last = current;
        _lastChange = small ? now : null;
    }

    public void BreakGroup() => _lastChange = null;

    public void Reset()
    {
        _undo.Clear();
        _redo.Clear();
        _last = Capture();
        BreakGroup();
    }

    public void Undo() => Restore(_undo, _redo);
    public void Redo() => Restore(_redo, _undo);

    private Snapshot Capture() =>
        new(editor.Text, editor.SelectionStart, editor.CapturePills());

    private void Restore(List<Snapshot> from, List<Snapshot> to)
    {
        if (!editor.IsEnabled || from.Count == 0) return;

        var current = Capture();
        var target = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(current);
        _restoring = true;
        try
        {
            editor.Restore(target.Text, target.Caret, target.Pills);
            _last = Capture();
            BreakGroup();
        }
        finally
        {
            _restoring = false;
        }
    }
}
