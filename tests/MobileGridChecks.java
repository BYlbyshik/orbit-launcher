package dev.orbit.launcher.mobile;

public final class MobileGridChecks {
    private static void check(boolean value, String test) {
        if (!value) throw new AssertionError(test);
    }

    public static void main(String[] args) {
        var old = new MobileGrid.Geometry(824, 342, 6, 0, 0, 100, 8, 48, 6);
        check(old.columns == 6 && old.pitchY == old.pitchX, "legacy panel");
        var dense = new MobileGrid.Geometry(824, 342, 6, 10, 4, 75, 8, 48, 6);
        check(dense.columns == 10 && dense.pitchX == 83 && dense.pitchY == 84 && dense.iconScale == 75, "custom panel");
        var narrow = new MobileGrid.Geometry(300, 240, 2, 12, 12, 20, 8, 48, 6);
        check(narrow.columns == 5 && narrow.pitchX >= 56 && narrow.pitchY == 56 && narrow.iconScale == 65, "touch targets");
        for (int cols = 2; cols <= 12; cols++) {
            var grid = new MobileGrid(cols);
            boolean[][] seen = new boolean[128][12];
            for (int i = 0; i < 60; i++) {
                var cell = grid.add(i % 6 == 0 ? 2 : 1, i % 5 == 0 ? 2 : 1);
                check(cell.column + cell.columns <= cols, "horizontal overflow");
                if (i == 0) check(cell.rows == 2 && cell.columns == 2, "large tile");
                if (cols == 12 && i == 9) check(cell.column >= 8, "wide panel truncated");
                for (int y = cell.row; y < cell.row + cell.rows; y++)
                    for (int x = cell.column; x < cell.column + cell.columns; x++) {
                        check(!seen[y][x], "tile overlap");
                        seen[y][x] = true;
                    }
            }
        }
        System.out.println("Grid: legacy, density, touch bounds, mixed spans and 12-column packing passed");
    }
}
