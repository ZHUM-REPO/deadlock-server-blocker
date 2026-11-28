using System;
using System.Collections.Generic;

// Works out which region heading a click in the location list landed on. Each region's heading sits in the
// space between the previous region's last row and its own first row. Only row positions are used (public
// ListView APIs), because Windows Forms has no way to ask which group heading is under the mouse.
static class RegionHeadings
{
    public struct Row
    {
        public readonly string Group;
        public readonly int Top;
        public readonly int Bottom;

        public Row(string group, int top, int bottom)
        {
            Group = group;
            Top = top;
            Bottom = bottom;
        }
    }

    // The group whose heading contains y, or null when y is on a row or below the last one.
    // Rows can come in any order; scrolled-away rows simply have negative positions.
    public static string GroupAt(IEnumerable<Row> rows, int y)
    {
        var sorted = new List<Row>(rows);
        sorted.Sort((a, b) => a.Top.CompareTo(b.Top));

        int above = int.MinValue;   // bottom of the last row seen; nothing above the first heading but the column header
        string group = null;
        foreach (Row row in sorted)
        {
            if (row.Group != group)
            {
                if (y >= above && y < row.Top)
                    return row.Group;
                group = row.Group;
            }
            if (y >= row.Top && y < row.Bottom)
                return null;
            above = Math.Max(above, row.Bottom);
        }
        return null;
    }
}
