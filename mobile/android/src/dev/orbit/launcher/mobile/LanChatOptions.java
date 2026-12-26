package dev.orbit.launcher.mobile;

import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.text.InputFilter;
import android.view.ViewGroup;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.CheckBox;
import android.widget.ScrollView;

import java.util.ArrayList;
import android.widget.TextView;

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

    void add() {
        var box = wrap();
        var input = editor("Код контакта Orbit", "", 4096);
        input.setMaxLines(5);
        box.addView(input);
        var paste = activity.button("Вставить из буфера", false, view -> {
            var clipboard = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
            if (clipboard != null && clipboard.hasPrimaryClip()) {
                var clip = clipboard.getPrimaryClip();
                if (clip != null && clip.getItemCount() > 0) input.setText(clip.getItemAt(0).coerceToText(activity));
            }
        });
        activity.add(box, paste, 8);
        var dialog = new AlertDialog.Builder(activity).setTitle("Добавить контакт").setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Добавить", null).create();
        dialog.show();
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            try {
                messenger.addContact(input.getText().toString());
                dialog.dismiss();
                changed.run();
            } catch (Exception error) { input.setError("Проверь код контакта и его локальный адрес."); }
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
        TextView text = activity.label(code, 12, MainActivity.PAPER, false);
        text.setTextIsSelectable(true);
        text.setMaxLines(8);
        activity.add(content, activity.label("Отправь код человеку, которому доверяешь, и добавь его код в Orbit.", 14, MainActivity.MUTED, false), 0);
        activity.add(content, text, 9);
        new AlertDialog.Builder(activity).setTitle("Мой код").setView(content)
                .setNegativeButton("Закрыть", null).setPositiveButton("Копировать", (dialog, button) -> {
                    var clipboard = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
                    if (clipboard != null) clipboard.setPrimaryClip(ClipData.newPlainText("Контакт Orbit", code));
                }).show();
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
        new AlertDialog.Builder(activity).setTitle("Локальные чаты").setView(content)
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
