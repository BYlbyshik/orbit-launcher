package dev.orbit.launcher.mobile;

import java.util.ArrayList;

final class MobileGrid {
    static final class Geometry {
        final int columns, pitchX, pitchY, iconScale;

        Geometry(int width, int height, int autoColumns, int requestedColumns, int rows, int scale,
                 int gap, int minimum, int top) {
            int fit = Math.max(2, (width + gap) / (minimum + gap));
            int preferred = requestedColumns <= 0 ? autoColumns : requestedColumns;
            columns = Math.max(2, Math.min(Math.min(preferred, 12), fit));
            pitchX = (width + gap) / columns;
            pitchY = rows <= 0 ? pitchX : Math.max(minimum + gap, (height - top) / Math.min(rows, 12));
            iconScale = Math.max(65, Math.min(145, scale));
        }
    }

    static final class Slot {
        final int column, row, columns, rows;

        Slot(int column, int row, int columns, int rows) {
            this.column = column;
            this.row = row;
            this.columns = columns;
            this.rows = rows;
        }
    }

    private final int width;
    private final ArrayList<Integer> occupancy = new ArrayList<>();

    MobileGrid(int width) {
        this.width = Math.max(1, Math.min(12, width));
    }

    Slot add(int columns, int rows) {
        int wide = Math.max(1, Math.min(Math.min(width, 2), columns));
        int tall = Math.max(1, Math.min(2, rows));
        for (int position = 0;; position++) {
            int row = position / width;
            int column = position % width;
            if (column + wide > width) continue;
            int mask = ((1 << wide) - 1) << column;
            while (occupancy.size() < row + tall) occupancy.add(0);
            boolean fits = true;
            for (int line = row; line < row + tall; line++) {
                if ((occupancy.get(line) & mask) != 0) { fits = false; break; }
            }
            if (!fits) continue;
            for (int line = row; line < row + tall; line++)
                occupancy.set(line, occupancy.get(line) | mask);
            return new Slot(column, row, wide, tall);
        }
    }
}
