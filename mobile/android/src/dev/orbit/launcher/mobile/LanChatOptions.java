package dev.orbit.launcher.mobile;

import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.graphics.Typeface;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.GradientDrawable;
import android.text.InputFilter;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import java.util.ArrayList;
import java.util.function.Consumer;

final class LanChatOptions {
    private final MainActivity activity;
    private final LanMessenger messenger;
    private final Runnable changed;

    LanChatOptions(MainActivity activity, LanMessenger messenger, Runnable changed) {
        this.activity = activity;
        this.messenger = messenger;
        this.changed = changed;
    }

    void createGroup() {
        var available = messenger.contacts();
        available.removeIf(peer -> peer.blocked);
        if (available.size() < 2) {
            new AlertDialog.Builder(activity).setTitle("Новая группа")
                    .setMessage("Добавь хотя бы два контакта.").setPositiveButton("Закрыть", null).show();
            return;
        }
        var box = wrap();
        var title = editor("Название группы", "", 48);
        title.setSingleLine(true);
        box.addView(title);
        var options = activity.column();
        var scroll = new ScrollView(activity);
        scroll.addView(options);
        box.addView(scroll, new LinearLayout.LayoutParams(-1, activity.dp(220)));
        var chosen = new ArrayList<String>();
        for (var peer : available) {
            var check = new CheckBox(activity);
            check.setText(peer.displayName());
            check.setTextColor(MainActivity.PAPER);
            check.setOnCheckedChangeListener((view, checked) -> {
                if (!checked) { chosen.remove(peer.id); return; }
                if (chosen.size() >= LanGroup.CAPACITY - 1) check.setChecked(false);
                else chosen.add(peer.id);
            });
            options.addView(check);
        }
        var dialog = new AlertDialog.Builder(activity).setTitle("Новая группа").setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Создать", null).create();
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            try {
                messenger.createGroup(title.getText().toString(), chosen);
                dialog.dismiss();
                changed.run();
            } catch (Exception error) { title.setError(error.getMessage()); }
        });
    }

    void group(String chat, Runnable back) {
        try {
            var room = messenger.group(chat);
            if (room == null) return;
            var known = messenger.contacts();
            var overview = new ArrayList<String>();
            for (String id : room.members) {
                if (id.equals(messenger.id())) overview.add("Ты");
                else {
                    var peer = known.stream().filter(item -> item.id.equals(id)).findFirst().orElse(null);
                    overview.add(peer == null ? "Контакт не добавлен" : peer.displayName());
                }
            }
            var dialog = new AlertDialog.Builder(activity).setTitle(room.name)
                    .setItems(overview.toArray(new String[0]), null).setPositiveButton("Закрыть", null);
            if (room.state == LanGroup.JOINED) dialog.setNegativeButton("Выйти из группы", (window, button) ->
                    new AlertDialog.Builder(activity).setTitle("Выйти из группы?")
                            .setMessage("Ожидающие отправки сообщения в этой группе будут отменены.")
                            .setNegativeButton("Отмена", null).setPositiveButton("Выйти", (confirm, action) ->
                                    decide(chat, false, back)).show());
            dialog.show();
        } catch (Exception error) { showError("Не удалось открыть список участников."); }
    }

    void decide(String chat, boolean join, Runnable after) {
        try {
            messenger.decideGroup(chat, join);
            after.run();
        } catch (Exception error) { showError(error.getMessage()); }
    }

    private void showError(String message) {
        new AlertDialog.Builder(activity).setMessage(message).setPositiveButton("Закрыть", null).show();
    }

    private ScrollView scrollable(LinearLayout content) {
        var scroll = new ScrollView(activity);
        scroll.addView(content);
        return scroll;
    }

    private LinearLayout identity(String name, String id) {
        var card = activity.column();
        card.setBackground(activity.shape(0xFF1B363C, 16, MainActivity.STROKE));
        card.setPadding(activity.dp(10), activity.dp(10), activity.dp(10), activity.dp(10));
        var title = activity.label(name, 19, MainActivity.PAPER, true);
        title.setGravity(Gravity.CENTER);
        activity.add(card, title, 0);
        String shortId = id.substring(0, 4) + " " + id.substring(4, 8) + " " +
                id.substring(8, 12) + " " + id.substring(12, 16);
        var digits = activity.label("Отпечаток · " + shortId, 12, MainActivity.MINT, false);
        digits.setTextDirection(View.TEXT_DIRECTION_LTR);
        digits.setGravity(Gravity.CENTER);
        digits.setTypeface(Typeface.MONOSPACE);
        activity.add(card, digits, 4);
        return card;
    }

    void add() {
        var box = wrap();
        var scroll = scrollable(box);
        var dialog = new AlertDialog.Builder(activity).setTitle("Добавить контакт").setView(scroll)
                .setNegativeButton("Отмена", null).setPositiveButton("Добавить", null).create();
        var preview = activity.column();
        preview.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        box.addView(preview);
        var input = editor("Код контакта Orbit", "", 4096);
        input.setMaxLines(2);
        input.setTextDirection(View.TEXT_DIRECTION_LTR);
        input.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        var scan = activity.button("Сканировать QR", true, view -> activity.scanContact(code -> {
            if (dialog.isShowing()) input.setText(code);
        }));
        box.addView(scan, new LinearLayout.LayoutParams(-1, -2));
        var note = activity.label("Можно выбрать изображение с QR-кодом или вставить код вручную.",
                13, MainActivity.MUTED, false);
        activity.add(box, note, 10);
        activity.add(box, input, 10);
        var paste = activity.button("Вставить из буфера", false, view -> {
            var clipboard = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
            if (clipboard != null && clipboard.hasPrimaryClip()) {
                var clip = clipboard.getPrimaryClip();
                if (clip != null && clip.getItemCount() > 0) input.setText(clip.getItemAt(0).coerceToText(activity));
            }
        });
        activity.add(box, paste, 8);
        dialog.show();
        var confirm = dialog.getButton(AlertDialog.BUTTON_POSITIVE);
        confirm.setEnabled(false);
        Runnable review = () -> {
            if (!dialog.isShowing()) return;
            String value = input.getText().toString().trim();
            LanContact peer;
            try {
                peer = LanContact.fromCode(value);
            } catch (Exception invalid) {
                note.setText(value.isEmpty() ? "Сканируй QR-код или вставь код контакта."
                        : OrbitLink.isPairCode(value) ? "Это код подключения к ПК. Нужен код контакта."
                        : "Проверь код. Друг может найти его в локальных чатах в разделе «Мой код».");
                return;
            }
            if (peer.id.equals(messenger.id())) {
                note.setText("Это твой код. Попроси друга показать свой.");
                return;
            }
            var known = messenger.contacts().stream().filter(item -> item.id.equals(peer.id)).findFirst().orElse(null);
            activity.add(preview, identity(peer.name, peer.id), 0);
            note.setText(known == null ? "Сверь отпечаток с другом. Для общения добавьте коды друг друга."
                    : known.blocked ? "Контакт заблокирован. После обновления блокировка сохранится."
                    : "Этот контакт уже есть. Сверь отпечаток перед обновлением адресов.");
            scan.setVisibility(View.GONE);
            paste.setVisibility(View.GONE);
            confirm.setText(known == null ? "Добавить" : "Обновить");
            confirm.setOnClickListener(view -> {
                if (!value.equals(input.getText().toString().trim())) return;
                try {
                    messenger.addContact(value);
                    dialog.dismiss();
                    changed.run();
                } catch (Exception error) { note.setText("Не удалось сохранить контакт. Проверь код и повтори попытку."); }
            });
            scroll.post(() -> {
                if (!dialog.isShowing() || !value.equals(input.getText().toString().trim())) return;
                scroll.scrollTo(0, 0);
                confirm.setEnabled(true);
            });
        };
        // Camera, file picker, clipboard and manual entry all go through the same review.
        activity.watch(input, value -> {
            confirm.setEnabled(false);
            confirm.setText("Добавить");
            preview.removeAllViews();
            scan.setVisibility(View.VISIBLE);
            paste.setVisibility(View.VISIBLE);
            input.removeCallbacks(review);
            input.postDelayed(review, 90);
        });
    }

    void code() {
        String code;
        try { code = messenger.contactCode(); }
        catch (Exception error) {
            new AlertDialog.Builder(activity).setTitle("Мой код")
                    .setMessage("Включи сеть в настройках локальных чатов и подключись к Wi-Fi или VPN.")
                    .setPositiveButton("Настройки", (dialog, button) -> settings()).setNegativeButton("Закрыть", null).show();
            return;
        }
        var content = wrap();
        var scroll = scrollable(content);
        var profile = activity.column();
        activity.add(profile, identity(messenger.title(), messenger.id()), 0);
        var text = activity.label(code, 12, MainActivity.MUTED, false);
        text.setSingleLine(true);
        text.setTextDirection(View.TEXT_DIRECTION_LTR);
        text.setTextIsSelectable(true);
        text.setTypeface(Typeface.MONOSPACE);
        activity.add(profile, text, 8);
        var hint = activity.label("Покажи код другу и попроси его показать свой. Перед добавлением сверьте отпечатки.",
                13, MainActivity.MUTED, false);
        activity.add(profile, hint, 8);
        content.addView(profile, new LinearLayout.LayoutParams(-1, -2));
        var image = new ImageView(activity);
        var paper = new GradientDrawable();
        paper.setColor(0xFFFFFFFF);
        paper.setCornerRadius(activity.rawDp(16));
        image.setBackground(paper);
        int padding = activity.rawDp(6);
        image.setPadding(padding, padding, padding, padding);
        image.setScaleType(ImageView.ScaleType.FIT_CENTER);
        image.setVisibility(View.GONE);
        content.addView(image);
        var dialog = new AlertDialog.Builder(activity).setTitle("Мой код").setView(scroll)
                .setNegativeButton("Закрыть", null).setPositiveButton("Копировать", (window, button) -> {
                    var clipboard = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
                    if (clipboard != null) clipboard.setPrimaryClip(ClipData.newPlainText("Контакт Orbit", code));
                }).show();
        activity.renderContactCode(code, bitmap -> {
            if (!dialog.isShowing()) return;
            if (bitmap == null) {
                hint.setText("QR-код недоступен. Скопируй код и отправь его другу.");
                return;
            }
            image.setImageBitmap(bitmap);
            ((BitmapDrawable) image.getDrawable()).setFilterBitmap(false);
            image.setContentDescription("Мой QR-код контакта");
            Runnable resize = () -> {
                int width = scroll.getWidth() - content.getPaddingLeft() - content.getPaddingRight();
                if (width <= 0) return;
                boolean wide = width >= activity.dp(410) && width > scroll.getHeight();
                content.setOrientation(wide ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
                int max = Math.min(activity.rawDp(252), wide ? Math.min(width / 2,
                        Math.max(activity.rawDp(128), scroll.getHeight() - content.getPaddingTop() - content.getPaddingBottom())) : width);
                int modules = bitmap.getWidth();
                int size = Math.max(1, (max - 2 * padding) / modules) * modules + 2 * padding;
                var position = new LinearLayout.LayoutParams(size, size);
                position.gravity = Gravity.CENTER;
                if (wide) position.setMarginStart(activity.dp(12));
                else position.topMargin = activity.dp(12);
                profile.setLayoutParams(wide ? new LinearLayout.LayoutParams(0, -2, 1)
                        : new LinearLayout.LayoutParams(-1, -2));
                image.setLayoutParams(position);
                image.setVisibility(View.VISIBLE);
            };
            scroll.addOnLayoutChangeListener((view, left, top, right, bottom, oldLeft, oldTop, oldRight, oldBottom) -> {
                if (right - left != oldRight - oldLeft || bottom - top != oldBottom - oldTop) resize.run();
            });
            resize.run();
        });
    }

    void settings() {
        var content = wrap();
        var network = new android.widget.Switch(activity);
        network.setText("Локальная сеть");
        network.setTextColor(MainActivity.PAPER);
        network.setChecked(messenger.enabled());
        network.setOnCheckedChangeListener((button, checked) -> {
            messenger.setEnabled(checked);
            activity.syncLocalAvailability();
            changed.run();
        });
        activity.add(content, network, 0);
        var background = new android.widget.Switch(activity);
        background.setText("Входящие звонки в фоне");
        background.setTextColor(MainActivity.PAPER);
        background.setChecked(activity.localBackgroundCallsEnabled());
        background.setOnClickListener(view -> activity.setLocalBackgroundCalls(background.isChecked(), background::setChecked));
        activity.add(content, background, 6);
        activity.add(content, activity.label("Работает при включённой локальной сети. Orbit покажет уведомление, если позвонит контакт.",
                13, MainActivity.MUTED, false), 5);
        activity.add(content, activity.button("Имя профиля", false, view -> edit("Имя профиля", messenger.title(), name -> {
            messenger.rename(name);
            changed.run();
        })), 10);
        activity.add(content, activity.button("Обновления", false, view -> activity.showUpdates()), 8);
        TextView id = activity.label(messenger.id(), 11, MainActivity.MUTED, false);
        id.setTextIsSelectable(true);
        activity.add(content, id, 8);
        new AlertDialog.Builder(activity).setTitle("Локальные чаты").setView(scrollable(content))
                .setNeutralButton("Оформление", (dialog, button) -> activity.showAppearance())
                .setPositiveButton("Готово", null).show();
    }

    void contact(String id) {
        var contact = messenger.contacts().stream().filter(item -> item.id.equals(id)).findFirst().orElse(null);
        if (contact == null) return;
        new AlertDialog.Builder(activity).setTitle(contact.displayName())
                .setItems(new String[] { "Имя у меня…", contact.blocked ? "Разблокировать" : "Заблокировать", "Удалить контакт" },
                        (dialog, action) -> {
                            if (action == 0) edit("Имя у меня", contact.alias == null ? "" : contact.alias, name -> {
                                try { messenger.alias(id, name); changed.run(); }
                                catch (Exception error) { throw new IllegalStateException("Не удалось сохранить псевдоним.", error); }
                            });
                            else if (action == 1) {
                                try { messenger.block(id, !contact.blocked); changed.run(); }
                                catch (Exception error) { new AlertDialog.Builder(activity).setMessage("Не удалось обновить контакт.").setPositiveButton("Закрыть", null).show(); }
                            } else confirmRemove(contact);
                        }).show();
    }

    private void confirmRemove(LanContact contact) {
        new AlertDialog.Builder(activity).setTitle("Удалить контакт?")
                .setMessage("Неотправленные сообщения этому контакту будут удалены.")
                .setNegativeButton("Отмена", null).setPositiveButton("Удалить", (dialog, button) -> {
                    messenger.remove(contact.id);
                    changed.run();
                }).show();
    }

    private void edit(String title, String value, Consumer<String> save) {
        var box = wrap();
        var input = editor(title, value, 48);
        input.setSingleLine(true);
        box.addView(input);
        var dialog = new AlertDialog.Builder(activity).setTitle(title).setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Сохранить", null).create();
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            try { save.accept(input.getText().toString()); dialog.dismiss(); }
            catch (RuntimeException error) { input.setError(error.getMessage()); }
        });
    }

    private EditText editor(String hint, String initial, int length) {
        var input = new EditText(activity);
        input.setHint(hint);
        input.setText(initial);
        input.setTextColor(MainActivity.PAPER);
        input.setHintTextColor(MainActivity.MUTED);
        input.setFilters(new InputFilter[] { new InputFilter.LengthFilter(length) });
        input.setPadding(activity.dp(12), activity.dp(8), activity.dp(12), activity.dp(8));
        input.setBackground(activity.shape(0xFF17303A, 12, MainActivity.STROKE));
        input.setLayoutParams(new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return input;
    }

    private LinearLayout wrap() {
        var content = activity.column();
        content.setPadding(activity.dp(16), activity.dp(12), activity.dp(16), activity.dp(12));
        return content;
    }
}
