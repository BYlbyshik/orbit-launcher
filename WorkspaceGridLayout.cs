using System;
using System.Collections.Generic;
using System.Linq;

namespace Orbit;

readonly record struct WorkspacePosition(int Row, int Column, bool Shelf);

readonly record struct WorkspaceSlot(int Row, int Column, int Rows, int Columns)
{
    public WorkspaceSlot At(int row, int column) => this with { Row = row, Column = column };

    public bool Overlaps(WorkspaceSlot other) =>
        Row < other.Row + other.Rows && other.Row < Row + Rows &&
        Column < other.Column + other.Columns && other.Column < Column + Columns;
}

static class WorkspaceGridLayout
{
    public static Dictionary<string, WorkspaceSlot> Arrange(Dictionary<string, WorkspaceSlot> tiles,
        Dictionary<string, WorkspacePosition> positions, int columns, bool shelf)
    {
        var layout = new Dictionary<string, WorkspaceSlot>(tiles.Comparer);
        int next = 0;
        foreach (var (key, size) in tiles)
        {
            if (!positions.TryGetValue(key, out var saved) || saved.Shelf != shelf ||
                saved.Row is < 0 or > 4096 || saved.Column < 0 || saved.Column > columns - size.Columns) continue;

            var slot = size.At(saved.Row, saved.Column);
            if (layout.Values.Any(slot.Overlaps)) continue;
            layout.Add(key, slot);
            next = Math.Max(next, slot.Row * columns + slot.Column + 1);
        }

        foreach (var (key, size) in tiles)
        {
            if (layout.ContainsKey(key)) continue;
            WorkspaceSlot slot;
            do
            {
                slot = size.At(next / columns, next % columns);
                next++;
            } while (slot.Column + slot.Columns > columns || layout.Values.Any(slot.Overlaps));
            layout.Add(key, slot);
        }
        return layout;
    }

    public static bool TryMove(Dictionary<string, WorkspaceSlot> layout, string key, WorkspaceSlot incoming,
        int row, int column, int columns, out WorkspaceSlot location, out string? swap)
    {
        var hit = new WorkspaceSlot(row, column, 1, 1);
        swap = layout.Keys.FirstOrDefault(other => !layout.Comparer.Equals(other, key) && layout[other].Overlaps(hit));
        location = incoming.At(row, column);
        WorkspaceSlot? returnSlot = null;
        if (swap is not null)
        {
            if (!layout.TryGetValue(key, out var source)) return false;
            var target = layout[swap];
            location = incoming.At(target.Row, target.Column);
            returnSlot = target.At(source.Row, source.Column);
            if (returnSlot.Value.Column + returnSlot.Value.Columns > columns || location.Overlaps(returnSlot.Value)) return false;
        }

        if (location.Column + location.Columns > columns) return false;
        foreach (var (other, slot) in layout)
        {
            if (layout.Comparer.Equals(other, key) || layout.Comparer.Equals(other, swap)) continue;
            if (location.Overlaps(slot) || (returnSlot is { } replacement && replacement.Overlaps(slot))) return false;
        }
        return true;
    }
}
