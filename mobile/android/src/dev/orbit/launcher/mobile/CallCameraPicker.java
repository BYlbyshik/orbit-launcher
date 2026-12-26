package dev.orbit.launcher.mobile;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.Dialog;
import android.graphics.Color;
import android.graphics.ImageFormat;
import android.media.ImageReader;
import android.graphics.Matrix;
import android.graphics.SurfaceTexture;
import android.graphics.drawable.ColorDrawable;
import android.hardware.camera2.CameraAccessException;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.display.DisplayManager;
import android.os.Handler;
import android.os.Looper;
import android.util.Size;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.view.Window;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.util.Arrays;
import java.util.Comparator;
import java.util.List;
import java.util.function.Consumer;

/** Local-only preview. The call receives a facing direction only after explicit confirmation. */
final class CallCameraPicker extends Dialog implements TextureView.SurfaceTextureListener, DisplayManager.DisplayListener {
    private final Activity owner;
    private final PhotoControls style;
    private final Consumer<Boolean> publish;
    private final Consumer<byte[]> snapshot;
    private ImageReader stills;
    private Runnable timeout;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final TextureView preview;
    private final TextView label, swap, start;
    private final CameraManager manager;
    private final LinearLayout root, buttons;
    private final FrameLayout stage;
    private String front, back;
    private boolean rear, streaming, confirmed;
    private int epoch, sensorAngle;
    private Size size;
    private CameraDevice camera;
    private CameraCaptureSession session;
    private Surface surface;

    CallCameraPicker(MainActivity owner, Consumer<Boolean> publish) {
        this(owner, publish, null);
    }

    static CallCameraPicker forPhoto(Activity owner, Consumer<byte[]> snapshot) {
        return new CallCameraPicker(owner, null, snapshot);
    }

    private CallCameraPicker(Activity owner, Consumer<Boolean> publish, Consumer<byte[]> snapshot) {
        super(owner);
        this.snapshot = snapshot;
        this.owner = owner;
        style = new PhotoControls(owner);
        this.publish = publish;
        manager = owner.getSystemService(CameraManager.class);
        requestWindowFeature(Window.FEATURE_NO_TITLE);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        getWindow().setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        root = style.column();
        root.setPadding(dp(12), dp(12), dp(12), dp(12));
        root.setBackground(style.shape(owner instanceof MainActivity ? 0xFF142C34 : 0xFF211B25, 24, MainActivity.STROKE));
        root.setGravity(Gravity.CENTER_VERTICAL);
        stage = new FrameLayout(owner);
        stage.setBackground(style.shape(0xFF0F2129, 17, 0));
        stage.setClipToOutline(true);
        root.addView(stage);
        preview = new TextureView(owner);
        preview.setSurfaceTextureListener(this);
        stage.addView(preview, new FrameLayout.LayoutParams(-1, -1));
        var privateTag = style.label("Видно только вам", 12, MainActivity.PAPER, true);
        privateTag.setTextColor(Color.WHITE);
        privateTag.setBackground(style.shape(0xC0111E27, 14, 0));
        privateTag.setPadding(dp(12), dp(6), dp(12), dp(6));
        var badge = new FrameLayout.LayoutParams(-2, -2, Gravity.TOP | Gravity.CENTER_HORIZONTAL);
        badge.topMargin = dp(10);
        stage.addView(privateTag, badge);
        buttons = style.column();
        label = style.label("", 16, MainActivity.PAPER, true);
        label.setGravity(Gravity.CENTER);
        style.add(buttons, label, 8);
        swap = style.button("Сменить камеру", false, view -> {
            rear = !rear;
            open();
        });
        style.add(buttons, swap, 10);
        start = style.button(snapshot == null ? "Начать показ" : "Сделать снимок", true, view -> {
            if (snapshot != null && camera == null) {
                // A failed camera session can be handed to the system camera by explicit choice.
                dismiss();
                snapshot.accept(null);
                return;
            }
            if (!streaming || camera == null || confirmed) return;
            confirmed = true;
            view.setEnabled(false);
            swap.setEnabled(false);
            if (snapshot != null) { capturePhoto(); return; }
            // Wait for Camera2 to release the device before WebRTC takes it.
            camera.close();
        });
        style.add(buttons, start, 8);
        start.setEnabled(false);
        start.setAlpha(.45f);
        style.add(buttons, style.button("Отмена", false, view -> dismiss()), 8);
        root.addView(buttons);
        setContentView(root);
    }

    private int dp(int value) { return style.dp(value); }

    void resize() {
        var config = owner.getResources().getConfiguration();
        boolean wide = config.screenWidthDp > config.screenHeightDp;
        root.setOrientation(wide ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        stage.setLayoutParams(wide ? new LinearLayout.LayoutParams(0, -1, 1)
                : new LinearLayout.LayoutParams(-1, 0, 1));
        var controls = new LinearLayout.LayoutParams(wide ? dp(202) : -1, -2);
        if (wide) controls.leftMargin = dp(12);
        buttons.setLayoutParams(controls);
        getWindow().setLayout(style.rawDp(Math.min(config.screenWidthDp - 20, wide ? 740 : 440)),
                style.rawDp(Math.min(config.screenHeightDp - 24, wide ? 430 : 680)));
        preview.post(this::transform);
    }

    @Override protected void onStart() {
        super.onStart();
        resize();
        owner.getSystemService(DisplayManager.class).registerDisplayListener(this, ui);
        try {
            for (String id : manager.getCameraIdList()) {
                Integer facing = manager.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING);
                if (facing == null) continue;
                if (front == null && facing == CameraCharacteristics.LENS_FACING_FRONT) front = id;
                if (back == null && facing == CameraCharacteristics.LENS_FACING_BACK) back = id;
            }
        } catch (CameraAccessException | RuntimeException ignored) { }
        rear = front == null || snapshot != null && back != null;
        swap.setVisibility(front != null && back != null ? android.view.View.VISIBLE : android.view.View.GONE);
    }

    @Override protected void onStop() {
        release();
        owner.getSystemService(DisplayManager.class).unregisterDisplayListener(this);
        super.onStop();
    }

    private void release() {
        epoch++;
        // Rotation can replace the preview surface while the shutter is still pending.
        confirmed = false;
        swap.setEnabled(true);
        if (timeout != null) { ui.removeCallbacks(timeout); timeout = null; }
        streaming = false;
        start.setEnabled(false);
        start.setAlpha(.45f);
        preview.setAlpha(.01f);
        if (session != null) session.close();
        if (camera != null) camera.close();
        if (surface != null) surface.release();
        if (stills != null) {
            stills.setOnImageAvailableListener(null, null);
            stills.close();
            stills = null;
        }
        session = null;
        camera = null;
        surface = null;
    }

    private void failure(int attempt) {
        if (attempt != epoch) return;
        release();
        label.setText("Камера недоступна");
        if (snapshot != null && owner instanceof MainActivity) {
            start.setText("Системная камера");
            start.setAlpha(1f);
            start.setEnabled(true);
        }
    }

    @SuppressLint("MissingPermission")
    private void open() {
        release();
        int attempt = epoch;
        if (snapshot != null) start.setText("Сделать снимок");
        label.setText(rear ? "Задняя камера" : "Фронтальная камера");
        var id = rear ? back : front;
        if (id == null) { failure(attempt); return; }
        try {
            var info = manager.getCameraCharacteristics(id);
            sensorAngle = info.get(CameraCharacteristics.SENSOR_ORIENTATION);
            var formats = info.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
            size = Arrays.stream(formats.getOutputSizes(SurfaceTexture.class))
                    .min(Comparator.comparingLong(v -> Math.abs((long)v.getWidth() * v.getHeight() - 1280 * 720))).orElseThrow(IllegalStateException::new);
            if (snapshot != null) prepareStills(info, attempt);
            manager.openCamera(id, new CameraDevice.StateCallback() {
                @Override public void onOpened(CameraDevice device) {
                    if (attempt != epoch || !isShowing()) { device.close(); return; }
                    camera = device;
                    stream(attempt);
                }
                @Override public void onDisconnected(CameraDevice device) { device.close(); failure(attempt); }
                @Override public void onError(CameraDevice device, int code) { device.close(); failure(attempt); }
                @Override public void onClosed(CameraDevice device) {
                    if (publish != null && confirmed && attempt == epoch && isShowing() && camera == device) {
                        dismiss();
                        publish.accept(rear);
                    }
                }
            }, ui);
        } catch (CameraAccessException | RuntimeException error) { failure(attempt); }
    }

    @SuppressWarnings("deprecation")
    private void stream(int attempt) {
        try {
            var texture = preview.getSurfaceTexture();
            if (texture == null) { failure(attempt); return; }
            texture.setDefaultBufferSize(size.getWidth(), size.getHeight());
            transform();
            surface = new Surface(texture);
            var capture = camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
            capture.addTarget(surface);
            List<Surface> outputs = stills == null ? List.of(surface) : List.of(surface, stills.getSurface());
            camera.createCaptureSession(outputs, new CameraCaptureSession.StateCallback() {
                @Override public void onConfigured(CameraCaptureSession ready) {
                    if (attempt != epoch || camera == null) { ready.close(); return; }
                    session = ready;
                    try {
                        ready.setRepeatingRequest(capture.build(), null, ui);
                    } catch (CameraAccessException | RuntimeException error) { failure(attempt); }
                }
                @Override public void onConfigureFailed(CameraCaptureSession failed) { failed.close(); failure(attempt); }
            }, ui);
        } catch (CameraAccessException | RuntimeException error) { failure(attempt); }
    }

    @SuppressWarnings("deprecation")
    private void capturePhoto() {
        int attempt = epoch;
        try {
            var display = preview.getDisplay();
            if (display == null || stills == null || session == null) { failure(attempt); return; }
            int rotation = display.getRotation() * 90;
            int angle = (sensorAngle + (rear ? -rotation : rotation) + 360) % 360;
            var request = camera.createCaptureRequest(CameraDevice.TEMPLATE_STILL_CAPTURE);
            request.addTarget(stills.getSurface());
            request.set(CaptureRequest.JPEG_ORIENTATION, angle);
            label.setText("Сохраняем снимок…");
            session.capture(request.build(), new CameraCaptureSession.CaptureCallback() {
                @Override public void onCaptureFailed(CameraCaptureSession session, CaptureRequest request,
                                                      android.hardware.camera2.CaptureFailure reason) {
                    failure(attempt);
                }
            }, ui);
            timeout = () -> failure(attempt);
            ui.postDelayed(timeout, 6000);
        } catch (CameraAccessException | RuntimeException error) { failure(attempt); }
    }

    private void photoReady(ImageReader reader, int attempt) {
        if (epoch != attempt || !confirmed || reader != stills || !isShowing()) return;
        byte[] jpeg;
        try (var image = reader.acquireLatestImage()) {
            if (image == null) return;
            var bytes = image.getPlanes()[0].getBuffer();
            if (bytes.remaining() < 128 || bytes.remaining() > 12 * 1024 * 1024) {
                throw new IllegalStateException("Недоступный снимок");
            }
            jpeg = new byte[bytes.remaining()];
            bytes.get(jpeg);
        } catch (RuntimeException error) { failure(attempt); return; }
        dismiss();
        snapshot.accept(jpeg);
    }

    // Match the preview aspect where possible. Do not allocate a full-resolution
    // sensor buffer for a chat photo which will be downscaled to a 1600 px edge.
    private void prepareStills(CameraCharacteristics info, int attempt) {
        var formats = info.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
        double aspect = (double)size.getWidth() / size.getHeight();
        var output = Arrays.stream(formats.getOutputSizes(ImageFormat.JPEG))
                .filter(v -> Math.max(v.getWidth(), v.getHeight()) <= 3072)
                .min(Comparator.comparingDouble(v ->
                        Math.abs((double)v.getWidth() / v.getHeight() - aspect) * 950 +
                        Math.abs(Math.max(v.getWidth(), v.getHeight()) - 1600))).orElseThrow(IllegalStateException::new);
        stills = ImageReader.newInstance(output.getWidth(), output.getHeight(), ImageFormat.JPEG, 2);
        stills.setOnImageAvailableListener(reader -> photoReady(reader, attempt), ui);
    }

    private void transform() {
        int w = preview.getWidth(), h = preview.getHeight();
        var display = preview.getDisplay();
        if (size == null || w == 0 || h == 0 || display == null) return;
        var crop = new PairPreview(w, h, size.getWidth(), size.getHeight(), sensorAngle, display.getRotation());
        var transform = new Matrix();
        transform.setScale(crop.scaleX, crop.scaleY, w / 2f, h / 2f);
        transform.postRotate(crop.rotation, w / 2f, h / 2f);
        preview.setTransform(transform);
    }

    @Override public void onSurfaceTextureAvailable(SurfaceTexture t, int w, int h) { open(); }
    @Override public void onSurfaceTextureSizeChanged(SurfaceTexture t, int w, int h) { transform(); }
    @Override public void onSurfaceTextureUpdated(SurfaceTexture t) {
        if (session != null && !streaming && !confirmed) {
            streaming = true;
            preview.setAlpha(1f);
            start.setAlpha(1f);
            start.setEnabled(true);
        }
    }
    @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture t) { release(); return true; }
    @Override public void onDisplayAdded(int id) { }
    @Override public void onDisplayRemoved(int id) { }
    @Override public void onDisplayChanged(int id) { transform(); }
}
