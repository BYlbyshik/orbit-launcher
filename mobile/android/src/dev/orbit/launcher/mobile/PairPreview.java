package dev.orbit.launcher.mobile;

/** Center-crop a Camera2 TextureView, whose producer already applies sensor orientation. */
final class PairPreview {
    final float scaleX, scaleY;
    final int rotation;

    PairPreview(int width, int height, int bufferWidth, int bufferHeight, int sensorDegrees, int displayTurns) {
        boolean portraitSensor = sensorDegrees % 180 != 0;
        float naturalWidth = portraitSensor ? bufferHeight : bufferWidth;
        float naturalHeight = portraitSensor ? bufferWidth : bufferHeight;
        boolean sideways = (displayTurns & 1) != 0;
        float fill = Math.max(width / (sideways ? naturalHeight : naturalWidth),
                height / (sideways ? naturalWidth : naturalHeight));
        scaleX = naturalWidth * fill / width;
        scaleY = naturalHeight * fill / height;
        rotation = -90 * displayTurns;
    }
}
