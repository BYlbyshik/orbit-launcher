package dev.orbit.launcher.mobile;

import java.util.ArrayList;

final class MobileGrid {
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
        this.width = Math.max(1, Math.min(8, width));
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
