package dev.orbit.launcher.mobile;

public final class PairPreviewChecks {
    public static void main(String[] args) {
        int cases = 0;
        for (int[] view : new int[][] {{986, 1728}, {1728, 986}, {530, 530}, {1180, 360}})
            for (int[] image : new int[][] {{640, 480}, {1280, 720}, {720, 1280}})
                for (int sensor = 0; sensor < 360; sensor += 90)
                    for (int display = 0; display < 4; display++) {
                        var preview = new PairPreview(view[0], view[1], image[0], image[1], sensor, display);
                        int relative = (sensor + 360 - display * 90) % 360;
                        if (Math.floorMod(sensor + preview.rotation, 360) != relative)
                            throw new AssertionError("Sensor rotation applied twice");
                        double w = view[0] * preview.scaleX, h = view[1] * preview.scaleY;
                        if ((display & 1) != 0) { double swap = w; w = h; h = swap; }
                        double fitX = w / image[relative % 180 == 0 ? 0 : 1];
                        double fitY = h / image[relative % 180 == 0 ? 1 : 0];
                        if (Math.abs(fitX - fitY) > 0.00001 || w < view[0] - .01 || h < view[1] - .01 ||
                                (w > view[0] + .01 && h > view[1] + .01))
                            throw new AssertionError("Stretched QR or wrong crop");
                        cases++;
                    }
        System.out.println("Camera preview checks passed: " + cases);
    }
}
