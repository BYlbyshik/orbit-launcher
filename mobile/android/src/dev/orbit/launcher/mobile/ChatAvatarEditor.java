package dev.orbit.launcher.mobile;

import android.content.res.ColorStateList;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.ScaleGestureDetector;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.SeekBar;
import android.widget.Toast;

import java.io.ByteArrayOutputStream;
import java.io.IOException;

final class ChatAvatarEditor {
    private final MainActivity host;
    private final LanMessenger account;

    ChatAvatarEditor(MainActivity host, LanMessenger account) {
        this.host = host;
        this.account = account;
    }

    private boolean alive() { return !host.isFinishing() && !host.isDestroyed(); }
    private void notice(String text) {
        if (alive()) Toast.makeText(host, text, Toast.LENGTH_SHORT).show();
    }

    void show() {
        var menu = new OrbitSheet.Builder(host).setTitle("Фото профиля");
        var preview = new ChatAvatarView(host, 32);
        preview.bind(account.title(), ChatAvatars.SELF);
        var row = new LinearLayout(host);
        row.setGravity(Gravity.CENTER_HORIZONTAL);
        row.addView(preview, host.dp(100), host.dp(100));
        menu.setView(row);
        var text = host.label("Фото видно подтверждённым собеседникам в локальной сети и Orbit Network. " +
                "Оригинал останется на телефоне.", 13, MainActivity.MUTED, false);
        text.setPadding(host.dp(8), host.dp(6), host.dp(8), host.dp(6));
        menu.setView(text);
        menu.add("Выбрать фото", OrbitSymbol.PHOTO, this::pick);
        var remove = menu.add("Удалить фото", OrbitSymbol.DELETE, () ->
                new OrbitSheet.Builder(host).setTitle("Удалить фото профиля?")
                        .setMessage("Вместо фотографии будут показаны инициалы. Изменение передастся при следующем подключении.")
                        .setNegativeButton("Отмена", null)
                        .destructive(OrbitSheet.BUTTON_POSITIVE, "Удалить", (d,b) -> save(null)).show());
        remove.setVisibility(View.GONE);
        menu.show();
        ChatAvatars.io.execute(() -> {
            boolean exists = !ChatAvatars.ownHash(host).isEmpty();
            if (exists) host.runOnUiThread(() -> remove.setVisibility(View.VISIBLE));
        });
    }

    private void pick() {
        if (!host.pickChatPhoto(false, (uri, cleanup) -> {
            if (uri == null) { cleanup.run(); return; }
            ChatAvatars.io.execute(() -> {
                try {
                    var image = ChatPhotoDraft.avatarSource(host.getContentResolver(), uri);
                    host.runOnUiThread(() -> {
                        if (alive()) crop(image);
                        else image.recycle();
                    });
                } catch (IOException | RuntimeException error) {
                    host.runOnUiThread(() -> notice("Не удалось открыть фото. Выберите другое изображение."));
                } finally { cleanup.run(); }
            });
        })) notice("Не удалось открыть галерею.");
    }

    private void crop(Bitmap image) {
        var body = host.column();
        body.setGravity(Gravity.CENTER_HORIZONTAL);
        var slider = new SeekBar(host);
        slider.setMax(400);
        slider.setContentDescription("Масштаб фотографии");
        var accent = ColorStateList.valueOf(host.themeColor(MainActivity.MINT));
        slider.setProgressTintList(accent);
        slider.setThumbTintList(accent);
        var crop = new CropView(image, slider);
        int height = host.getResources().getConfiguration().screenHeightDp;
        body.addView(crop, -1, host.rawDp(Math.min(304, Math.max(164, height - 315))));
        var row = new LinearLayout(host);
        row.setGravity(Gravity.CENTER_VERTICAL);
        var percent = host.label("100 %", 13, MainActivity.PAPER, true);
        percent.setGravity(Gravity.CENTER);
        row.addView(slider, new LinearLayout.LayoutParams(0, host.dp(46), 1));
        row.addView(percent, host.dp(62), -2);
        body.addView(row, -1, -2);
        slider.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override public void onProgressChanged(SeekBar bar, int value, boolean fromUser) {
                crop.selection.scale(1 + value / 100f);
                percent.setText((100 + value) + " %");
                crop.invalidate();
            }
            @Override public void onStartTrackingTouch(SeekBar bar) {}
            @Override public void onStopTrackingTouch(SeekBar bar) {}
        });
        new OrbitSheet.Builder(host).setTitle("Настройте фото")
                .setMessage("Перетащите фото и измените масштаб. В чате будет видна область внутри круга.")
                .setView(body).setNegativeButton("Отмена", null)
                .setPositiveButton("Сохранить", (d,b) -> save(crop.render())).show();
    }

    private void save(Bitmap square) {
        ChatAvatars.io.execute(() -> {
            boolean saved;
            try {
                byte[] data = square == null ? null : encode(square);
                saved = (square == null || data != null) && ChatAvatars.save(host, data);
            } catch (RuntimeException error) { saved = false; }
            finally { if (square != null) square.recycle(); }
            boolean ok = saved;
            host.runOnUiThread(() -> {
                if (!ok) { notice("Не удалось сохранить фото. Попробуйте другое изображение."); return; }
                account.avatarChanged();
                var network = NetworkSession.current();
                if (network != null) network.poll();
                notice(square == null ? "Фото удалено" : "Фото обновлено");
            });
        });
    }

    private static byte[] encode(Bitmap square) {
        var output = new ByteArrayOutputStream();
        for (int quality : new int[]{93, 88, 82, 74, 65, 55, 45, 35, 25, 16, 8}) {
            output.reset();
            if (square.compress(Bitmap.CompressFormat.JPEG, quality, output) &&
                    output.size() >= 128 && output.size() <= AvatarPolicy.LIMIT) return output.toByteArray();
        }
        return null;
    }

    private final class CropView extends View {
        private final Bitmap image;
        private final Paint brush = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
        private final ScaleGestureDetector pinch;
        private final RectF bounds = new RectF();
        private final Path shade = new Path();
        private final AvatarPolicy.Crop selection;
        private float x, y;

        CropView(Bitmap image, SeekBar slider) {
            super(host);
            this.image = image;
            selection = new AvatarPolicy.Crop(image.getWidth(), image.getHeight());
            pinch = new ScaleGestureDetector(host, new ScaleGestureDetector.SimpleOnScaleGestureListener() {
                @Override public boolean onScale(ScaleGestureDetector d) {
                    slider.setProgress(Math.round((selection.zoom * d.getScaleFactor() - 1) * 100));
                    return true;
                }
            });
            setContentDescription("Перетащите, чтобы изменить положение фото");
        }

        private void paintPhoto(Canvas canvas, RectF dest) {
            float scale = dest.width() / selection.side();
            int snapshot = canvas.save();
            canvas.translate(dest.left, dest.top);
            canvas.scale(scale, scale);
            canvas.drawBitmap(image, -selection.left(), -selection.top(), brush);
            canvas.restoreToCount(snapshot);
        }

        @Override protected void onDraw(Canvas canvas) {
            float half = Math.min(getWidth(), getHeight()) / 2f - host.dp(5);
            if (half <= 0) return;
            float cx = getWidth() / 2f, cy = getHeight() / 2f;
            bounds.set(cx-half,cy-half,cx+half,cy+half);
            canvas.drawColor(0xff141820);
            paintPhoto(canvas, bounds);
            shade.rewind();
            shade.setFillType(Path.FillType.EVEN_ODD);
            shade.addRect(0,0,getWidth(), getHeight(), Path.Direction.CW);
            shade.addOval(bounds, Path.Direction.CW);
            brush.setColor(0x98000000);
            canvas.drawPath(shade, brush);
            brush.setColor(Color.WHITE);
            brush.setStrokeWidth(host.dp(2));
            brush.setStyle(Paint.Style.STROKE);
            canvas.drawOval(bounds, brush);
            brush.setStyle(Paint.Style.FILL);
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            if (bounds.isEmpty()) return false;
            pinch.onTouchEvent(event);
            int action = event.getActionMasked();
            if (action == MotionEvent.ACTION_DOWN) getParent().requestDisallowInterceptTouchEvent(true);
            if (action == MotionEvent.ACTION_MOVE && event.getPointerCount() == 1 && !pinch.isInProgress()) {
                selection.move((event.getX() - x) / bounds.width(), (event.getY() - y) / bounds.height());
                invalidate();
            }
            int next = action == MotionEvent.ACTION_POINTER_UP && event.getActionIndex() == 0 ? 1 : 0;
            x = event.getX(next);
            y = event.getY(next);
            if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL)
                getParent().requestDisallowInterceptTouchEvent(false);
            return true;
        }

        Bitmap render() {
            int side = AvatarPolicy.SIDE;
            Bitmap square = Bitmap.createBitmap(side, side, Bitmap.Config.ARGB_8888);
            var canvas = new Canvas(square);
            canvas.drawColor(0xff141820);
            paintPhoto(canvas, new RectF(0, 0, side, side));
            return square;
        }
    }
}
