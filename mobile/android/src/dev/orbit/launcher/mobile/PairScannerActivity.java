package dev.orbit.launcher.mobile;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Matrix;
import android.graphics.Paint;
import android.graphics.SurfaceTexture;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.hardware.display.DisplayManager;
import android.hardware.camera2.CameraAccessException;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.media.ImageReader;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Size;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.view.View;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.util.Arrays;
import java.util.Comparator;
import java.util.List;

public final class PairScannerActivity extends Activity {
    static final String CODE = "orbit-pair-code";
    static final String CONTACT = "orbit-scan-contact", CONTACT_CODE = "orbit-contact-code";
    static final String ACCENT = "orbit-pair-accent";
    private static final int CAMERA_PERMISSION = 1, CHOOSE_IMAGE = 2;
    private static final int BACKGROUND = 0xFF101D27, SURFACE = 0xFF203543;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final PairQr decoder = new PairQr();
    private HandlerThread scannerThread;
    private Handler scanner;
    private TextureView preview;
    private TextView status;
    private Button pick;
    private Surface surface;
    private ImageReader stream;
    private CameraDevice camera;
    private CameraCaptureSession session;
    private Size previewSize;
    private int sensorAngle, epoch, focusMode;
    private boolean foreground, opening, readingImage, finished, contact;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().setStatusBarColor(BACKGROUND);
        getWindow().setNavigationBarColor(BACKGROUND);
        int accent = getIntent().getIntExtra(ACCENT, MainActivity.MINT);
        contact = getIntent().getBooleanExtra(CONTACT, false);
        scannerThread = new HandlerThread("Orbit QR Scanner");
        scannerThread.start();
        scanner = new Handler(scannerThread.getLooper());

        var root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(dp(18), dp(12), dp(18), dp(12));
        root.setBackgroundColor(BACKGROUND);
        var header = new LinearLayout(this);
        header.setGravity(Gravity.CENTER_VERTICAL);
        root.addView(header, new LinearLayout.LayoutParams(-1, dp(52)));
        var back = new Button(this);
        back.setText("‹");
        back.setTextSize(25);
        back.setContentDescription("Назад");
        back.setTextColor(MainActivity.PAPER);
        back.setBackground(shape(SURFACE, 13));
        back.setOnClickListener(view -> finish());
        header.addView(back, new LinearLayout.LayoutParams(dp(46), dp(43)));
        var title = label(contact ? "QR контакта" : "Сканировать QR", 22, MainActivity.PAPER);
        title.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        var titlePlacement = new LinearLayout.LayoutParams(0, -2, 1);
        titlePlacement.leftMargin = dp(12);
        header.addView(title, titlePlacement);

        status = label(contact ? "Попроси друга открыть «Мой код» в локальных чатах Orbit."
                : "Наведите камеру на код в настройках Orbit на ПК.", 14, MainActivity.MUTED);
        var statusPlacement = new LinearLayout.LayoutParams(-1, -2);
        statusPlacement.topMargin = dp(6);
        statusPlacement.bottomMargin = dp(12);
        root.addView(status, statusPlacement);

        var stage = new FrameLayout(this);
        stage.setBackground(shape(Color.BLACK, 20));
        stage.setClipToOutline(true);
        var stagePlacement = new LinearLayout.LayoutParams(-1, 0, 1);
        root.addView(stage, stagePlacement);
        preview = new TextureView(this);
        preview.setSurfaceTextureListener(texture);
        stage.addView(preview, new FrameLayout.LayoutParams(-1, -1));
        var indicator = new Guide(this, accent);
        indicator.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        stage.addView(indicator, new FrameLayout.LayoutParams(-1, -1));

        pick = new Button(this);
        pick.setAllCaps(false);
        pick.setText("Выбрать изображение");
        pick.setTextColor(accent);
        pick.setBackground(shape(SURFACE, 14));
        pick.setOnClickListener(view -> chooseImage());
        var pickPlacement = new LinearLayout.LayoutParams(-1, dp(49));
        pickPlacement.topMargin = dp(12);
        root.addView(pick, pickPlacement);
        setContentView(root);

        if (!getPackageManager().hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY))
            status.setText("Камера недоступна. Выберите изображение с QR-кодом.");
        else if (state == null && !cameraAllowed()) requestPermissions(new String[] { Manifest.permission.CAMERA }, CAMERA_PERMISSION);
    }

    @Override protected void onResume() {
        super.onResume();
        foreground = true;
        getSystemService(DisplayManager.class).registerDisplayListener(displayChanges, ui);
        startCamera();
    }

    @Override protected void onPause() {
        foreground = false;
        getSystemService(DisplayManager.class).unregisterDisplayListener(displayChanges);
        closeCamera();
        super.onPause();
    }

    @Override protected void onDestroy() {
        if (scannerThread != null) scannerThread.quitSafely();
        super.onDestroy();
    }

    @Override public void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        preview.post(this::transformPreview);
    }

    @Override public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grants) {
        super.onRequestPermissionsResult(requestCode, permissions, grants);
        if (requestCode != CAMERA_PERMISSION) return;
        if (cameraAllowed()) startCamera();
        else status.setText("Разрешите камеру в настройках Android или выберите изображение.");
    }

    private boolean cameraAllowed() { return checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED; }

    // A 180° rotation need not resize the TextureView or trigger a configuration change.
    private final DisplayManager.DisplayListener displayChanges = new DisplayManager.DisplayListener() {
        @Override public void onDisplayAdded(int id) { }
        @Override public void onDisplayRemoved(int id) { }
        @Override public void onDisplayChanged(int id) {
            var display = preview.getDisplay();
            if (foreground && display != null && display.getDisplayId() == id) transformPreview();
        }
    };

    private final TextureView.SurfaceTextureListener texture = new TextureView.SurfaceTextureListener() {
        @Override public void onSurfaceTextureAvailable(SurfaceTexture available, int width, int height) { startCamera(); }
        @Override public void onSurfaceTextureSizeChanged(SurfaceTexture resized, int width, int height) { transformPreview(); }
        @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture removed) { closeCamera(); return true; }
        @Override public void onSurfaceTextureUpdated(SurfaceTexture updated) { }
    };

    @SuppressLint("MissingPermission")
    private void startCamera() {
        if (!foreground || opening || camera != null || readingImage || finished || !preview.isAvailable() ||
                !cameraAllowed()) return;
        int attempt = ++epoch;
        try {
            var manager = getSystemService(CameraManager.class);
            String[] ids = manager.getCameraIdList();
            String selected = ids.length == 0 ? null : ids[0];
            for (String id : ids) {
                var facing = manager.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING);
                if (facing != null && facing == CameraCharacteristics.LENS_FACING_BACK) { selected = id; break; }
            }
            if (selected == null) { cameraFailed(attempt); return; }
            var details = manager.getCameraCharacteristics(selected);
            var formats = details.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
            if (formats == null) { cameraFailed(attempt); return; }
            previewSize = scanSize(formats.getOutputSizes(SurfaceTexture.class));
            Size analysis = scanSize(formats.getOutputSizes(android.graphics.ImageFormat.YUV_420_888));
            var angle = details.get(CameraCharacteristics.SENSOR_ORIENTATION);
            sensorAngle = angle == null ? 0 : angle;
            int[] modes = details.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES);
            focusMode = modes != null && Arrays.stream(modes).anyMatch(mode -> mode == CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
                    ? CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE : CaptureRequest.CONTROL_AF_MODE_OFF;
            opening = true;
            manager.openCamera(selected, new CameraDevice.StateCallback() {
                @Override public void onOpened(CameraDevice opened) {
                    if (attempt != epoch || finished || !foreground) { opened.close(); return; }
                    opening = false;
                    camera = opened;
                    configureCamera(attempt, analysis);
                }
                @Override public void onDisconnected(CameraDevice disconnected) { disconnected.close(); cameraFailed(attempt); }
                @Override public void onError(CameraDevice failed, int error) { failed.close(); cameraFailed(attempt); }
            }, ui);
        } catch (CameraAccessException | RuntimeException error) { cameraFailed(attempt); }
    }

    private static Size scanSize(Size[] sizes) {
        if (sizes == null || sizes.length == 0) throw new IllegalStateException("Missing camera stream");
        return Arrays.stream(sizes).min(Comparator.comparingLong(size ->
                Math.abs((long)size.getWidth() * size.getHeight() - 1280 * 720) +
                        (size.getWidth() > 1280 || size.getHeight() > 1280 ? 2_000_000L : 0L))).orElseThrow();
    }

    @SuppressWarnings("deprecation")
    private void configureCamera(int attempt, Size analysis) {
        try {
            var target = preview.getSurfaceTexture();
            if (target == null) { cameraFailed(attempt); return; }
            target.setDefaultBufferSize(previewSize.getWidth(), previewSize.getHeight());
            transformPreview();
            surface = new Surface(target);
            stream = ImageReader.newInstance(analysis.getWidth(), analysis.getHeight(),
                    android.graphics.ImageFormat.YUV_420_888, 2);
            var luminance = new byte[analysis.getWidth() * analysis.getHeight()];
            var throttle = new long[1];
            stream.setOnImageAvailableListener(source -> readFrame(source, attempt, luminance, throttle), scanner);
            var capture = camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
            capture.addTarget(surface);
            capture.addTarget(stream.getSurface());
            capture.set(CaptureRequest.CONTROL_AF_MODE, focusMode);
            camera.createCaptureSession(List.of(surface, stream.getSurface()), new CameraCaptureSession.StateCallback() {
                @Override public void onConfigured(CameraCaptureSession configured) {
                    if (attempt != epoch || camera == null) { configured.close(); return; }
                    session = configured;
                    try { configured.setRepeatingRequest(capture.build(), null, ui); }
                    catch (CameraAccessException | RuntimeException error) { cameraFailed(attempt); }
                }

                @Override public void onConfigureFailed(CameraCaptureSession failed) { failed.close(); cameraFailed(attempt); }
            }, ui);
        } catch (CameraAccessException | RuntimeException error) { cameraFailed(attempt); }
    }

    private void readFrame(ImageReader source, int attempt, byte[] luminance, long[] throttle) {
        try (var image = source.acquireLatestImage()) {
            long now = SystemClock.elapsedRealtime();
            if (image == null || now < throttle[0]) return;
            throttle[0] = now + 160;
            String value = decoder.camera(image, luminance);
            if (value != null)
                ui.post(() -> {
                    if (attempt != epoch || !foreground || finished) return;
                    if (validCode(value)) acceptCode(value);
                    else status.setText(wrongCode(value));
                });
        } catch (IllegalStateException closedFrame) {
            // The camera was closed while this frame was queued.
        }
    }

    private void transformPreview() {
        if (previewSize == null || preview.getWidth() == 0 || preview.getHeight() == 0) return;
        var display = preview.getDisplay();
        if (display == null) return;
        int width = preview.getWidth(), height = preview.getHeight();
        var crop = new PairPreview(width, height, previewSize.getWidth(), previewSize.getHeight(),
                sensorAngle, display.getRotation());
        var transform = new Matrix();
        transform.setScale(crop.scaleX, crop.scaleY, width / 2f, height / 2f);
        transform.postRotate(crop.rotation, width / 2f, height / 2f);
        preview.setTransform(transform);
    }

    private void closeCamera() {
        epoch++;
        opening = false;
        if (session != null) session.close();
        if (camera != null) camera.close();
        if (stream != null) stream.close();
        if (surface != null) surface.release();
        session = null;
        camera = null;
        stream = null;
        surface = null;
    }

    private void cameraFailed(int attempt) {
        if (attempt != epoch) return;
        closeCamera();
        status.setText("Камера недоступна. Выберите изображение с QR-кодом.");
    }

    @SuppressWarnings("deprecation")
    private void chooseImage() {
        if (readingImage) return;
        readingImage = true;
        pick.setEnabled(false);
        try {
            startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                    .setType("image/*").addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION), CHOOSE_IMAGE);
        } catch (RuntimeException error) { imageResult(null, "Не удалось открыть выбор изображения."); }
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request != CHOOSE_IMAGE) return;
        if (result != RESULT_OK || data == null || data.getData() == null) { imageResult(null, null); return; }
        var uri = data.getData();
        status.setText("Читаем QR-код…");
        scanner.post(() -> {
            String value = null;
            try { value = decoder.image(getContentResolver(), uri); }
            catch (Exception ignored) { }
            var code = value;
            ui.post(() -> imageResult(code, contact ? "На изображении нет QR-кода контакта Orbit."
                    : "На изображении нет действующего кода привязки Orbit."));
        });
    }

    private void imageResult(String code, String message) {
        if (isFinishing() || isDestroyed()) return;
        readingImage = false;
        pick.setEnabled(true);
        if (code != null && validCode(code)) acceptCode(code);
        else {
            if (message != null) status.setText(code == null ? message : wrongCode(code));
            startCamera();
        }
    }

    private boolean validCode(String value) {
        if (!contact) return OrbitLink.isPairCode(value);
        try { LanContact.fromCode(value); return true; }
        catch (Exception invalid) { return false; }
    }

    private String wrongCode(String value) {
        if (!contact) return "Это другой QR-код. Наведите камеру на код в Orbit на ПК.";
        return OrbitLink.isPairCode(value) ? "Это код подключения к ПК. Нужен QR-код контакта."
                : "Нужен QR-код из раздела «Мой код» в локальных чатах Orbit.";
    }

    private void acceptCode(String code) {
        if (finished) return;
        finished = true;
        setResult(RESULT_OK, new Intent().putExtra(contact ? CONTACT_CODE : CODE, code));
        finish();
    }

    private TextView label(String value, int size, int color) {
        var label = new TextView(this);
        label.setText(value);
        label.setTextSize(size);
        label.setTextColor(color);
        return label;
    }

    private GradientDrawable shape(int color, int radius) {
        var shape = new GradientDrawable();
        shape.setColor(color);
        shape.setCornerRadius(dp(radius));
        return shape;
    }

    private int dp(int value) { return Math.round(value * getResources().getDisplayMetrics().density); }

    private static final class Guide extends View {
        private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);

        Guide(Activity activity, int color) {
            super(activity);
            stroke.setStyle(Paint.Style.STROKE);
            stroke.setStrokeWidth(2 * getResources().getDisplayMetrics().density);
            stroke.setColor(color);
        }

        @Override protected void onDraw(Canvas canvas) {
            super.onDraw(canvas);
            float radius = Math.min(getWidth(), getHeight()) * .34f;
            float x = getWidth() / 2f, y = getHeight() / 2f;
            canvas.drawRoundRect(x - radius, y - radius, x + radius, y + radius, 14, 14, stroke);
        }
    }
}
