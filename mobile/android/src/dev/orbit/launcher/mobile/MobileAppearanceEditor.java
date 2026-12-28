package dev.orbit.launcher.mobile;

import android.app.AlertDialog;
import android.content.res.ColorStateList;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.InsetDrawable;
import android.graphics.drawable.RippleDrawable;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;

import java.util.ArrayList;
import java.util.function.IntConsumer;
import java.util.function.IntSupplier;

final class MobileAppearanceEditor {
    private final MainActivity activity;
    private final PhoneAppearance appearance;
    private final ArrayList<Runnable> updateControls = new ArrayList<>();
    private AlertDialog dialog;
    private FrameLayout preview;
    private LinearLayout controls;
    private RadioGroup source;
    private RadioButton phone, pc;
    private TextView notice, sourceHint;
    private TextView editorTitle;
    private MobileAppearance painted;
    private Button select, remove;
    private PhoneAppearance.Photo photo;
    private MobileAppearance own;
    private boolean useOwn, busy;

    MobileAppearanceEditor(MainActivity activity, PhoneAppearance appearance) {
        this.activity = activity;
        this.appearance = appearance;
        own = appearance.localStyle();
        useOwn = appearance.ownSelected();
    }

    void open() {
        var scroll = new ScrollView(activity);
        scroll.setFillViewport(false);
        var page = activity.column();
        page.setPadding(dp(20), dp(6), dp(20), dp(14));
        scroll.addView(page);
        source = new RadioGroup(activity);
        source.setOrientation(RadioGroup.HORIZONTAL);
        phone = new RadioButton(activity);
        phone.setId(View.generateViewId());
        phone.setText("Телефон");
        source.addView(phone, new RadioGroup.LayoutParams(0, dp(45), 1f));
        pc = new RadioButton(activity);
        pc.setId(View.generateViewId());
        pc.setText("С компьютера");
        source.addView(pc, new RadioGroup.LayoutParams(0, dp(45), 1f));
        page.addView(source);
        sourceHint = sample("", 12, MainActivity.MUTED, 100);
        sourceHint.setTypeface(Typeface.DEFAULT);
        sourceHint.setPadding(dp(4), 0, dp(4), dp(12));
        page.addView(sourceHint);
        source.check(useOwn ? phone.getId() : pc.getId());
        source.setOnCheckedChangeListener((group, id) -> { useOwn = id == phone.getId(); paint(); });

        preview = new FrameLayout(activity);
        preview.setClipToOutline(true);
        preview.setBackground(card(0xFF142930, 19, 0));
        preview.setContentDescription("Предпросмотр оформления");
        boolean wide = activity.getResources().getConfiguration().orientation == Configuration.ORIENTATION_LANDSCAPE;
        page.addView(preview, new LinearLayout.LayoutParams(-1, dp(wide ? 130 : 156)));

        controls = activity.column();
        page.addView(controls);
        var presets = new LinearLayout(activity);
        controls.addView(presets);
        preset(presets, "Рубин", 0xFF060406, 0xFF160D11, 0xFFFF465C);
        preset(presets, "Аметист", 0xFF060409, 0xFF140E1F, 0xFFB581FF);
        preset(presets, "Обсидиан", 0xFF020203, 0xFF101113, 0xFFE7E8EE);
        var colors = new LinearLayout(activity);
        controls.addView(colors);
        color(colors, "Фон", () -> own.background, value -> update(value, own.surface, own.accent));
        color(colors, "Панели", () -> own.surface, value -> update(own.background, value, own.accent));
        color(colors, "Акцент", () -> own.accent, value -> update(own.background, own.surface, value));

        range("Непрозрачность панелей", 45, 100, () -> own.opacity, value -> setRanges(value, own.shade, own.scale));
        range("Затемнение обоев", 0, 85, () -> own.shade, value -> setRanges(own.opacity, value, own.scale));
        range("Размер интерфейса", 85, 125, () -> own.scale, value -> setRanges(own.opacity, own.shade, value));

        var buttons = new LinearLayout(activity);
        controls.addView(buttons);
        select = action(buttons, "Выбрать обои", this::choose);
        remove = action(buttons, "Убрать обои", () -> setWallpaper(null));
        action(controls, "По умолчанию", () -> {
            photo = null;
            own = MobileAppearance.DEFAULT;
            paint();
        });

        notice = sample("", 12, MainActivity.MUTED, 100);
        activity.add(page, notice, 7);
        editorTitle = title("Оформление");
        dialog = new AlertDialog.Builder(activity).setCustomTitle(editorTitle).setView(scroll)
                .setNegativeButton("Отмена", null).setPositiveButton("Применить", null).create();
        dialog.setOnDismissListener(ignored -> { dialog = null; appearance.editorClosed(this); });
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> apply());
        paint();
    }

    void refreshComputer() { if (dialog != null) paint(); }
    void close() { if (dialog != null) dialog.dismiss(); }

    private TextView title(String text) {
        var heading = sample(text, 20, MainActivity.PAPER, 100);
        heading.setPadding(dp(20), dp(15), dp(20), dp(7));
        return heading;
    }

    private RippleDrawable surface(int fill, int edge, int ink) {
        return new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(ink, 18)), card(fill, 13, edge), null);
    }

    private void styleDialog(AlertDialog target, TextView heading, MobileAppearance look) {
        var window = target.getWindow();
        if (window == null) return;
        window.setBackgroundDrawable(new InsetDrawable(card(look.surface, 24, look.edge()), dp(10)));
        heading.setTextColor(look.panelText());
        var cancel = target.getButton(AlertDialog.BUTTON_NEGATIVE);
        var save = target.getButton(AlertDialog.BUTTON_POSITIVE);
        for (var button : new Button[]{cancel, save}) {
            button.setAllCaps(false);
            button.setMinHeight(dp(44));
            button.setPadding(dp(16), 0, dp(16), 0);
            button.setTextColor(button == save ? look.accentText() : look.panelText());
        }
        cancel.setBackground(surface(Color.TRANSPARENT, 0, look.panelText()));
        save.setBackground(surface(look.accent, 0, look.accentText()));
    }

    private void tint(SeekBar slider, int accent) {
        var tint = ColorStateList.valueOf(accent);
        slider.setProgressTintList(tint);
        slider.setThumbTintList(tint);
        slider.setProgressBackgroundTintList(ColorStateList.valueOf(own.edge()));
    }

    private Button action(LinearLayout row, String title, Runnable press) {
        var button = new Button(activity);
        button.setAllCaps(false);
        button.setText(title);
        button.setOnClickListener(view -> { if (!busy) press.run(); });
        boolean pair = row.getOrientation() == LinearLayout.HORIZONTAL;
        var layout = new LinearLayout.LayoutParams(pair ? 0 : -1, dp(46), pair ? 1f : 0f);
        layout.topMargin = dp(6);
        if (pair && row.getChildCount() != 0) layout.leftMargin = dp(6);
        button.setPadding(dp(3), 0, dp(3), 0);
        button.setTextSize(13);
        row.addView(button, layout);
        updateControls.add(() -> {
            button.setAlpha(button.isEnabled() ? 1f : .45f);
            if (painted == own) return;
            int fill = MobileAppearance.blend(own.surface, own.accent, .10);
            button.setTextColor(pair ? MobileAppearance.textOn(fill) : own.accentOn(own.surface));
            button.setBackground(surface(pair ? fill : Color.TRANSPARENT, pair ? own.edge() : 0, own.panelText()));
        });
        return button;
    }

    private void preset(LinearLayout row, String title, int background, int surface, int accent) {
        var chip = activity.button(title, false, view -> { if (!busy) update(background, surface, accent); });
        chip.setPadding(dp(2), 0, dp(2), 0);
        chip.setSingleLine();
        chip.setAutoSizeTextTypeUniformWithConfiguration(9, 13, 1, android.util.TypedValue.COMPLEX_UNIT_SP);
        chip.setTextColor(accent);
        var layout = new LinearLayout.LayoutParams(0, dp(48), 1f);
        layout.topMargin = dp(10);
        if (row.getChildCount() != 0) layout.leftMargin = dp(6);
        row.addView(chip, layout);
        updateControls.add(() -> {
            boolean selected = own.background == background && own.surface == surface && own.accent == accent;
            chip.setEnabled(!busy);
            chip.setSelected(selected);
            var plate = card(surface, 12, selected ? accent : 0xFF433E4B);
            if (selected) plate.setStroke(dp(2), accent);
            chip.setBackground(new RippleDrawable(ColorStateList.valueOf(MobileAppearance.alpha(accent, 24)), plate, null));
        });
    }

    private void color(LinearLayout row, String title, IntSupplier current, IntConsumer changed) {
        var chip = activity.button(title, false, view -> palette(title, current.getAsInt(), changed));
        var layout = new LinearLayout.LayoutParams(0, dp(44), 1f);
        layout.topMargin = dp(8);
        if (row.getChildCount() != 0) layout.leftMargin = dp(6);
        row.addView(chip, layout);
        updateControls.add(() -> {
            int value = current.getAsInt();
            chip.setTextColor(MobileAppearance.textOn(value));
            chip.setBackground(surface(value, own.edge(), MobileAppearance.textOn(value)));
        });
    }

    private void range(String title, int min, int max, IntSupplier current, IntConsumer changed) {
        var heading = sample("", 13, MainActivity.PAPER, 100);
        activity.add(controls, heading, 7);
        var slider = new SeekBar(activity);
        slider.setContentDescription(title);
        slider.setMax(max - min);
        controls.addView(slider, new LinearLayout.LayoutParams(-1, dp(35)));
        onSlide(slider, value -> changed.accept(value + min));
        updateControls.add(() -> {
            int value = current.getAsInt();
            heading.setText(title + "   " + value + "%");
            slider.setProgress(value - min);
            slider.setEnabled(!busy && (!title.startsWith("Затемнение") || own.wallpaper != null));
            heading.setTextColor(slider.isEnabled() ? own.panelText() : own.panelMuted());
            slider.setAlpha(slider.isEnabled() ? 1f : .5f);
            tint(slider, own.accentOn(own.surface));
        });
    }

    private void palette(String title, int original, IntConsumer changed) {
        if (busy) return;
        var body = activity.column();
        body.setPadding(dp(20), dp(9), dp(20), dp(8));
        var hex = new EditText(activity);
        hex.setSingleLine(true);
        hex.setText(MobileAppearance.hex(original));
        hex.setTextColor(own.panelText());
        hex.setBackgroundTintList(ColorStateList.valueOf(own.accentOn(own.surface)));
        hex.setContentDescription("Цвет HEX");
        hex.setFilters(new android.text.InputFilter[] { new android.text.InputFilter.LengthFilter(7) });
        var sample = sample("Предпросмотр", 14, MainActivity.PAPER, 100);
        sample.setGravity(Gravity.CENTER);
        body.addView(sample, new LinearLayout.LayoutParams(-1, dp(42)));
        body.addView(hex);
        int[] rgb = {Color.red(original), Color.green(original), Color.blue(original)};
        var sliders = new SeekBar[3];
        String[] channels = {"Красный", "Зелёный", "Синий"};

        for (int i = 0; i < rgb.length; i++) {
            final int channel = i;
            body.addView(sample(channels[i], 12, own.panelText(), 100));
            var bar = sliders[i] = new SeekBar(activity);
            tint(bar, new int[]{0xFFE95F74, 0xFF40BF93, 0xFF639CFF}[channel]);
            bar.setContentDescription(channels[i]);
            bar.setMax(255);
            bar.setProgress(rgb[i]);
            body.addView(bar, new LinearLayout.LayoutParams(-1, dp(32)));
            onSlide(bar, value -> {
                rgb[channel] = value;
                hex.setText(MobileAppearance.hex(Color.rgb(rgb[0], rgb[1], rgb[2])));
            });
        }
        Runnable update = () -> {
            String value = hex.getText().toString();
            if (!value.matches("#[0-9a-fA-F]{6}")) return;
            int color = Color.parseColor(value);
            rgb[0] = Color.red(color);
            rgb[1] = Color.green(color);
            rgb[2] = Color.blue(color);
            for (int i = 0; i < rgb.length; i++) sliders[i].setProgress(rgb[i]);
            sample.setBackground(card(color, 12, 0));
            sample.setTextColor(MobileAppearance.textOn(color));
        };
        hex.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence value, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence value, int start, int before, int count) { update.run(); }
            @Override public void afterTextChanged(android.text.Editable text) { }
        });
        update.run();
        var scroll = new ScrollView(activity);
        scroll.addView(body);
        var heading = title(title);
        var picker = new AlertDialog.Builder(activity).setCustomTitle(heading).setView(scroll)
                .setNegativeButton("Отмена", null).setPositiveButton("Выбрать", null).create();
        picker.show();
        styleDialog(picker, heading, own);
        picker.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String value = hex.getText().toString();
            if (!value.matches("#[0-9a-fA-F]{6}")) {
                hex.setError("Введите #RRGGBB");
                return;
            }
            changed.accept(Color.parseColor(value));
            picker.dismiss();
        });
    }

    private void update(int background, int surface, int accent) {
        own = new MobileAppearance(background, surface, accent, own.opacity, own.shade, own.scale, own.wallpaper);
        paint();
    }

    private void setRanges(int opacity, int shade, int size) {
        own = new MobileAppearance(own.background, own.surface, own.accent, opacity, shade, size, own.wallpaper);
        paint();
    }

    private void setWallpaper(PhoneAppearance.Photo image) {
        photo = image;
        own = new MobileAppearance(own.background, own.surface, own.accent, own.opacity, own.shade, own.scale,
                image == null ? null : image.id);
        paint();
    }

    private void choose() {
        if (busy) return;
        notice.setText("");
        if (!activity.pickChatPhoto(false, (uri, cleanup) -> {
            if (dialog == null || uri == null) { cleanup.run(); return; }
            busy = true;
            notice.setText("Открываем изображение…");
            paint();
            appearance.importWallpaper(uri, cleanup, image -> {
                if (dialog == null) return;
                busy = false;
                notice.setText("");
                setWallpaper(image);
            }, failure -> {
                if (dialog == null) return;
                busy = false;
                notice.setText("Не удалось открыть изображение.");
                paint();
            });
        })) notice.setText("Выбор изображения недоступен.");
    }

    private void apply() {
        if (busy) return;
        busy = true;
        dialog.setCancelable(false);
        dialog.getButton(AlertDialog.BUTTON_NEGATIVE).setEnabled(false);
        paint();
        appearance.save(own, photo, useOwn, this::close, failure -> {
            if (dialog == null) return;
            busy = false;
            dialog.setCancelable(true);
            dialog.getButton(AlertDialog.BUTTON_NEGATIVE).setEnabled(true);
            notice.setText("Не удалось сохранить оформление.");
            paint();
        });
    }

    private void paint() {
        boolean hasPc = appearance.computerStyle() != null;
        if (!hasPc && !useOwn) { source.check(phone.getId()); return; }
        source.setVisibility(hasPc ? View.VISIBLE : View.GONE);
        phone.setEnabled(!busy);
        pc.setEnabled(!busy);
        controls.setVisibility(useOwn ? View.VISIBLE : View.GONE);
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setEnabled(!busy);
        select.setEnabled(!busy);
        remove.setEnabled(!busy && own.wallpaper != null);
        var look = useOwn ? own : appearance.computerStyle();
        sourceHint.setVisibility(hasPc ? View.VISIBLE : View.GONE);
        sourceHint.setText(useOwn ? "Настройки телефона сохранятся при подключении к ПК." :
                "Тема ПК останется во всём приложении, даже без связи.");
        sourceHint.setTextColor(look.panelMuted());
        if (painted == null || painted.surface != look.surface || painted.accent != look.accent) {
            styleDialog(dialog, editorTitle, look);
            notice.setTextColor(look.panelMuted());
            for (var option : new RadioButton[]{phone, pc}) {
                option.setTextColor(look.panelText());
                option.setButtonTintList(ColorStateList.valueOf(look.accentOn(look.surface)));
            }
        }
        for (var repaint : updateControls) repaint.run();
        painted = look;
        var bitmap = useOwn
                ? photo != null ? photo.image : own.wallpaper != null ? appearance.localImage() : null
                : appearance.computerImage();
        var root = PhoneAppearance.background(activity, look, bitmap);
        var panel = activity.column();
        panel.setGravity(Gravity.CENTER_VERTICAL);
        panel.setPadding(dp(15), dp(9), dp(15), dp(9));
        root.addView(panel, new FrameLayout.LayoutParams(-1, -1));
        var heading = sample(activity.getApplicationInfo().loadLabel(activity.getPackageManager()).toString(),
                20, look.headerText(), look.scale);
        if (bitmap != null) heading.setShadowLayer(dp(4), 0, dp(1),
                look.headerText() == MainActivity.PAPER || look.headerText() == Color.WHITE ? Color.BLACK : Color.WHITE);
        panel.addView(heading);
        var row = new LinearLayout(activity);
        row.setPadding(0, dp(8), 0, 0);
        panel.addView(row);
        tile(row, MobileEdition.PANEL ? "Медиаплеер" : "Чаты", look.panelText(), look.material(0xFF172B34), look);
        tile(row, "Готово", look.accentText(), look.accent, look);
        preview.removeAllViews();
        preview.addView(root, new FrameLayout.LayoutParams(-1, -1));
    }

    private void tile(LinearLayout row, String text, int foreground, int background, MobileAppearance look) {
        var label = sample(text, 13, foreground, look.scale);
        label.setGravity(Gravity.CENTER);
        label.setBackground(card(background, 12, look.edge()));
        var cell = new LinearLayout.LayoutParams(0, dp(44 * look.scale / 100f), 1f);
        if (row.getChildCount() > 0) cell.leftMargin = dp(7);
        row.addView(label, cell);
    }

    private TextView sample(String value, int size, int foreground, int scale) {
        var label = new TextView(activity);
        label.setText(value);
        label.setTextSize(size * scale / 100f);
        label.setTextColor(foreground);
        label.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        return label;
    }

    private GradientDrawable card(int color, int radius, int stroke) {
        var result = new GradientDrawable();
        result.setColor(color);
        result.setCornerRadius(dp(radius));
        if (stroke != 0) result.setStroke(dp(1), stroke);
        return result;
    }

    private static void onSlide(SeekBar bar, IntConsumer update) {
        bar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override public void onProgressChanged(SeekBar control, int value, boolean fromUser) {
                if (fromUser) update.accept(value);
            }
            @Override public void onStartTrackingTouch(SeekBar control) { }
            @Override public void onStopTrackingTouch(SeekBar control) { }
        });
    }

    private int dp(float value) { return activity.rawDp(value); }
}
