using System.Collections.ObjectModel;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal sealed class DebuggerValueRow(DebugValue value, int depth = 0, int offset = 0)
{
    internal DebugValue Item => value;
    internal int Depth => depth;
    internal int Offset => offset;
    internal bool Expanded { get; set; }
    public string Name => new string(' ', depth * 2) + (offset == 0 ? value.Name : $"Load more · {value.Name} ({offset}/{value.ChildCount})");
    public string Type => offset == 0 ? value.Type : "";
    public string Value => offset == 0 ? value.Value : "";
    internal DebugChildrenRequest? Request => !Expanded && value.Reference != 0 && offset < value.ChildCount
        ? new(value.Reference, offset) : null;
}

internal sealed class DebuggerValueRows : ObservableCollection<DebuggerValueRow>
{
    internal void AddRoot(DebugValue value) => Add(new(value));

    internal void ShowChildren(DebuggerValueRow row, IReadOnlyList<DebugValue> children)
    {
        int index = IndexOf(row);
        if (index < 0 || row.Request is null) return;
        int depth = row.Depth;
        if (row.Offset == 0) { row.Expanded = true; index++; depth++; }
        else RemoveAt(index);
        foreach (var child in children) Insert(index++, new(child, depth));
        int next = row.Offset + children.Count;
        if (children.Count > 0 && next < row.Item.ChildCount) Insert(index, new(row.Item, depth, next));
    }
}
