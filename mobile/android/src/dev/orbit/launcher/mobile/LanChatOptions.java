package dev.orbit.launcher.mobile;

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
            new OrbitSheet.Builder(activity).setTitle("Новая группа")
                    .setMessage("Добавь хотя бы два контакта.").setPositiveButton("Закрыть", null).show();
            return;
        }
        var box = activity.column();
        var title = editor("Название группы", "", 48);
        title.setSingleLine(true);
        box.addView(title);
        var options = activity.column();
        activity.add(box, options, 6);
        var look = MobileConnections.theme(activity);
        var chosen = new ArrayList<String>();
        for (var peer : available) {
            var check = new CheckBox(activity);
            check.setText(peer.displayName());
            check.setTextColor(look.panelText());
            check.setMinHeight(activity.rawDp(48));
            check.setButtonTintList(android.content.res.ColorStateList.valueOf(look.accentOn(look.surface)));
            check.setOnCheckedChangeListener((view, checked) -> {
                if (!checked) { chosen.remove(peer.id); return; }
                if (chosen.size() >= LanGroup.CAPACITY - 1) check.setChecked(false);
                else chosen.add(peer.id);
            });
            options.addView(check);
        }
        var dialog = new OrbitSheet.Builder(activity).setTitle("Новая группа").setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Создать", null).create();
        dialog.show();
        dialog.getButton(OrbitSheet.BUTTON_POSITIVE).setOnClickListener(view -> {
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
            var dialog = new OrbitSheet.Builder(activity).setTitle(room.name)
                    .setItems(overview.toArray(new String[0]), null).setPositiveButton("Закрыть", null);
            if (room.state == LanGroup.JOINED) dialog.destructive(OrbitSheet.BUTTON_NEGATIVE, "Выйти из группы", (window, button) ->
                    new OrbitSheet.Builder(activity).setTitle("Выйти из группы?")
                            .setMessage("Ожидающие отправки сообщения в этой группе будут отменены.")
                            .setNegativeButton("Отмена", null).destructive(OrbitSheet.BUTTON_POSITIVE, "Выйти", (confirm, action) ->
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

    // Choose a route only after a deliberate tap or contact confirmation. Never send a LAN draft
    // to the Internet panel. A confirmed room route is handled by the inbox before this point.
    boolean open(String id, Runnable local) {
        var saved = messenger.savedContact(id);
        if (!activity.canOpenContact() || !messenger.coordinator.approved(saved)) return false;
        if (OrbitChatPeers.activeContact(id)) { activity.openDirect(); return true; }
        if (messenger.recentlyReached(id)) return false;
        if (!messenger.listening() || saved.routes.isEmpty()) {
            TransportActivity.openContact(activity, id);
            return true;
        }
        var wait = new OrbitSheet.Builder(activity).setTitle(saved.displayName())
                .setMessage("Проверяем локальную сеть…")
                .setNegativeButton("Отмена", null).show();
        TransportActivity.core.execute(() -> {
            boolean reached = messenger.listening() && !messenger.verifyCallAddresses(id, "").isEmpty();
            activity.runOnUiThread(() -> {
                if (!wait.isShowing()) return;
                wait.dismiss();
                if (!activity.canOpenContact() || !messenger.coordinator.current(saved)) return;
                if (reached && messenger.listening()) local.run();
                else TransportActivity.openContact(activity, id);
            });
        });
        return true;
    }

    void server(Runnable after) {
        var link = messenger.coordinator;
        if (!activity.directAvailable || link.locked()) {
            showError(link.locked() ? "Не удалось открыть ключ координатора. Разблокируй телефон и перезапусти Orbit."
                    : "В этой версии нет сетевого модуля.");
            return;
        }
        var content = activity.column();
        var address = editor("https://orbit.example.org", link.server(), 321);
        address.setInputType(android.text.InputType.TYPE_CLASS_TEXT | android.text.InputType.TYPE_TEXT_VARIATION_URI);
        address.setSingleLine(true);
        address.setTextDirection(View.TEXT_DIRECTION_LTR);
        address.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        activity.add(content, address, 0);
        var hint = activity.label("Оба участника указывают один сервер. Обменяйтесь кодами и откройте контакт. " +
                "Если локальная сеть недоступна, Orbit попробует прямую связь без VPN.", 14, MainActivity.PAPER, false);
        activity.add(content, hint, 10);
        activity.add(content, activity.label("Координатор получает зашифрованные данные подключения. " +
                "Координатор и STUN Google видят твой IP. Чат и звонки идут напрямую.", 13, MainActivity.MUTED, false), 8);
        var cancel = new java.util.concurrent.atomic.AtomicBoolean();
        var menu = new OrbitSheet.Builder(activity).setTitle("Координатор").setView(content)
                .setNegativeButton("Отмена", null).setPositiveButton("Проверить и сохранить", null)
                .setOnDismissListener(d -> cancel.set(true));
        var disable = activity.button("Отключить координатор", false, v -> {});
        if (link.enabled()) activity.add(content, disable, 10);
        var dialog = menu.show();
        var save = dialog.getButton(OrbitSheet.BUTTON_POSITIVE);
        Consumer<String> apply = origin -> {
            save.setEnabled(false);
            address.setEnabled(false);
            disable.setEnabled(false);
            hint.setText(origin.isEmpty() ? "Отключаем координатор…" : "Проверяем сервер…");
            link.configure(origin, cancel, error -> {
                if (!dialog.isShowing() || activity.isDestroyed() || activity.isFinishing()) return;
                if (!error.isEmpty()) {
                    hint.setText(error);
                    address.setEnabled(true);
                    save.setEnabled(true);
                    disable.setEnabled(true);
                    return;
                }
                dialog.dismiss();
                changed.run();
                android.widget.Toast.makeText(activity, origin.isEmpty() ? "Координатор отключён" : "Координатор доступен",
                        android.widget.Toast.LENGTH_SHORT).show();
                if (after != null) after.run();
            });
        };
        save.setOnClickListener(v -> {
            String origin;
            try { origin = InternetContact.origin(address.getText().toString()); }
            catch (Exception invalid) { address.setError("Нужен адрес HTTPS без пути и параметров."); return; }
            if (link.enabled() && !link.server().equals(origin)) {
                new OrbitSheet.Builder(activity).setTitle("Сменить координатор?")
                        .setMessage("Текущее подключение через координатор завершится. Для нового сервера обменяйтесь кодами ещё раз.")
                        .setNegativeButton("Отмена", null).setPositiveButton("Сменить", (d, b) -> apply.accept(origin)).show();
            } else apply.accept(origin);
        });
        disable.setOnClickListener(v -> new OrbitSheet.Builder(activity).setTitle("Отключить координатор?")
                .setMessage("Прямая связь через этот сервер завершится. Контакты и ключ устройства сохранятся.")
                .setNegativeButton("Отмена", null).destructive(OrbitSheet.BUTTON_POSITIVE, "Отключить",
                        (d, b) -> apply.accept("")).show());
    }

    private void showError(String message) {
        new OrbitSheet.Builder(activity).setMessage(message).setPositiveButton("Закрыть", null).show();
    }

    private LinearLayout identity(String name, String id) {
        var card = activity.column();
        card.setBackground(MobileConnections.glass(activity, MobileConnections.theme(activity), 16, false));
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

    void add() { add(""); }

    private void add(String initial) {
        var box = activity.column();
        var dialog = new OrbitSheet.Builder(activity).setTitle("Добавить контакт").setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Добавить", null).create();
        var scroll = dialog.viewport();
        var preview = activity.column();
        preview.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        box.addView(preview);
        var input = editor("Код контакта Orbit", "", InternetContact.LIMIT + 1);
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
        var confirm = dialog.getButton(OrbitSheet.BUTTON_POSITIVE);
        confirm.setEnabled(false);
        Runnable review = () -> {
            if (!dialog.isShowing()) return;
            String value = input.getText().toString().trim();
            InternetContact card;
            try {
                card = InternetContact.parse(value);
            } catch (Exception invalid) {
                note.setText(value.isEmpty() ? "Сканируй QR-код или вставь код контакта."
                        : OrbitLink.isPairCode(value) ? "Это код подключения к ПК. Нужен код контакта."
                        : "Проверь код. Друг может найти его в чатах в разделе «Мой код».");
                return;
            }
            LanContact peer = card.peer;
            if (peer.id.equals(messenger.id())) {
                note.setText("Это твой код. Попроси друга показать свой.");
                return;
            }
            var known = messenger.contacts().stream().filter(item -> item.id.equals(peer.id)).findFirst().orElse(null);
            activity.add(preview, identity(peer.name, peer.id), 0);
            var link = messenger.coordinator;
            if (known != null && known.blocked) {
                note.setText("Контакт заблокирован. Разблокируй его в меню чата.");
                return;
            }
            if (card.universal() && card.key.equals(link.key())) {
                note.setText("Это интернет-ключ твоего устройства.");
                return;
            }
            boolean configure = card.universal() && !link.accepts(card);
            boolean rekey = card.universal() && known != null && !known.internetKey.isEmpty() &&
                    !known.internetKey.equals(card.key);
            if (card.universal()) {
                activity.add(preview, internetDetails(card.server, card.key), 6);
                if (!peer.routes.isEmpty()) activity.add(preview, activity.button("Только локальная сеть", false, view -> {
                    if (!value.equals(input.getText().toString().trim())) return;
                    try {
                        String localCode = peer.code();
                        dialog.dismiss();
                        add(localCode);
                    } catch (Exception invalid) { note.setText("Не удалось получить локальный код."); }
                }), 4);
            }
            note.setText(known == null ? "Сверь отпечаток с другом. Для общения добавьте коды друг друга."
                    : "Этот контакт уже есть. Сверь отпечаток перед обновлением адресов.");
            if (card.universal()) note.setText(configure
                    ? (activity.directAvailable ? "Нужен общий координатор. Проверь адрес у друга и введи его вручную в настройках."
                    : "Для связи через интернет нужна версия Orbit с сетевым модулем.")
                    : rekey ? "Интернет-ключ изменился. Свяжись с другом и сверь оба отпечатка перед заменой."
                    : "Сверьте оба отпечатка по доверенному каналу. После подтверждения Orbit проверит локальную сеть и при необходимости подключится через интернет.");
            if (configure && !activity.directAvailable) return;
            scan.setVisibility(View.GONE);
            paste.setVisibility(View.GONE);
            confirm.setText(configure ? "Настроить" : rekey ? "Заменить ключ" :
                    card.universal() ? "Подтвердить" : known == null ? "Добавить" : "Обновить");
            confirm.setOnClickListener(view -> {
                if (!value.equals(input.getText().toString().trim())) return;
                if (configure) {
                    dialog.dismiss();
                    server(() -> add(value));
                    return;
                }
                try {
                    messenger.addContact(value);
                    dialog.dismiss();
                    changed.run();
                    if (card.universal()) open(peer.id, () -> android.widget.Toast.makeText(activity,
                            "Контакт доступен в локальной сети.", android.widget.Toast.LENGTH_SHORT).show());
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
        if (!initial.isEmpty()) input.setText(initial);
    }

    void code() {
        String lan = "";
        try { lan = messenger.contactCode(); } catch (Exception offline) { /* Internet-only is valid. */ }
        var link = messenger.coordinator;
        if (lan.isEmpty() && (!activity.directAvailable || !link.enabled())) {
            var options = new OrbitSheet.Builder(activity).setTitle("Мой код")
                    .setMessage("Для локального кода включи сеть в настройках чатов и подключись к Wi-Fi. Для связи из разных сетей укажите один координатор.")
                    .setNegativeButton("Закрыть", null);
            if (activity.directAvailable) options.add("Настроить координатор", OrbitSymbol.NETWORK, () -> server(this::code));
            options.add("Локальная сеть", OrbitSymbol.SETTINGS, this::settings);
            options.show();
            return;
        }
        showCode(lan, activity.directAvailable && link.enabled());
    }

    private View internetDetails(String server, String key) {
        var details = activity.label("Координатор\n" + server + "\nКлюч · " + InternetContact.fingerprint(key),
                13, MainActivity.MINT, false);
        details.setTextDirection(View.TEXT_DIRECTION_LTR);
        details.setGravity(Gravity.CENTER);
        return details;
    }

    private void showCode(String lan, boolean universal) {
        var link = messenger.coordinator;
        String code;
        try { code = universal ? InternetContact.export(messenger.id(), messenger.title(), link.key(), link.server(), lan) : lan; }
        catch (Exception error) {
            showError("Не удалось создать код. Проверь настройки чатов.");
            return;
        }
        var content = activity.column();
        var profile = activity.column();
        activity.add(profile, identity(messenger.title(), messenger.id()), 0);
        if (universal) activity.add(profile, internetDetails(link.server(), link.key()), 6);
        var text = activity.label(code, 12, MainActivity.MUTED, false);
        text.setSingleLine(true);
        text.setTextDirection(View.TEXT_DIRECTION_LTR);
        text.setTextIsSelectable(true);
        text.setTypeface(Typeface.MONOSPACE);
        activity.add(profile, text, 8);
        var hint = activity.label((universal ? lan.isEmpty() ? "Интернет" : "Локальная сеть и интернет" : "Локальная сеть")
                + " · Обменяйтесь кодами, сверьте отпечатки и откройте контакт на обоих устройствах.",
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
        var dialog = new OrbitSheet.Builder(activity).setTitle("Мой код").setView(content)
                .setNegativeButton("Закрыть", null).setPositiveButton("Копировать", (window, button) -> {
                    OrbitSheet.copy(activity, "Контакт Orbit", code);
                }).show();
        if (activity.directAvailable) activity.add(profile, activity.button(universal ? "Координатор" : "Связь через интернет",
                false, view -> { dialog.dismiss(); server(this::code); }), 8);
        if (universal && !lan.isEmpty()) activity.add(profile, activity.button("Показать локальный код", false, view -> {
            dialog.dismiss();
            showCode(lan, false);
        }), 6);
        var scroll = dialog.viewport();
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
                int width = content.getWidth() - content.getPaddingLeft() - content.getPaddingRight();
                if (width <= 0) return;
                var config = activity.getResources().getConfiguration();
                boolean wide = width >= activity.dp(380) && config.screenWidthDp > config.screenHeightDp;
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
        var menu = new OrbitSheet.Builder(activity).setTitle("Настройки чатов");
        var profile = menu.row(messenger.title(), OrbitSymbol.PERSON, "Изменить имя профиля");
        profile.setOnClickListener(v -> edit("Имя профиля", messenger.title(), value -> {
            messenger.rename(value);
            profile.title.setText(messenger.title());
            changed.run();
        }));

        var network = menu.toggle("Локальная сеть", messenger.enabled());
        var background = menu.toggle("Входящие звонки в фоне", activity.localBackgroundCallsEnabled());
        var hint = activity.label("Orbit покажет уведомление о звонке, пока включена локальная сеть.",
                13, MainActivity.MUTED, false);
        hint.setPadding(activity.dp(8), 0, activity.dp(8), activity.dp(4));
        menu.setView(hint);
        network.setOnCheckedChangeListener((button, checked) -> {
            messenger.setEnabled(checked);
            activity.syncLocalAvailability();
            changed.run();
        });
        background.setOnCheckedChangeListener((button, checked) -> {
            if (!button.isEnabled()) return;
            button.setEnabled(false);
            activity.setLocalBackgroundCalls(checked, applied -> {
                button.setChecked(applied);
                button.setEnabled(true);
            });
        });

        menu.divider();
        if (activity.directAvailable) menu.add("Координатор", OrbitSymbol.NETWORK, () -> server(null));
        menu.add("Оформление", OrbitSymbol.LOOK, activity::showAppearance);
        menu.add("Обновления", OrbitSymbol.UPDATE, activity::showUpdates);

        String id = messenger.id();
        var fingerprint = activity.column();
        fingerprint.setBackground(MobileConnections.glass(activity, MobileConnections.theme(activity), 16, false));
        int gap = activity.dp(10);
        fingerprint.setPadding(gap, gap, gap, gap);
        var value = activity.label(id, 13, MainActivity.PAPER, false);
        value.setTextDirection(View.TEXT_DIRECTION_LTR);
        value.setTypeface(Typeface.MONOSPACE);
        value.setTextIsSelectable(true);
        activity.add(fingerprint, value, 0);
        activity.add(fingerprint, activity.button("Скопировать ID", false,
                v -> OrbitSheet.copy(activity, "ID Orbit", id)), 8);
        fingerprint.setVisibility(View.GONE);
        var control = menu.row("Показать ID профиля", OrbitSymbol.CODE, null);
        control.setOnClickListener(v -> {
            boolean show = fingerprint.getVisibility() != View.VISIBLE;
            fingerprint.setVisibility(show ? View.VISIBLE : View.GONE);
            control.title.setText(show ? "Скрыть ID профиля" : "Показать ID профиля");
            if (show) fingerprint.post(() -> fingerprint.requestRectangleOnScreen(
                    new android.graphics.Rect(0, 0, fingerprint.getWidth(), fingerprint.getHeight())));
        });
        menu.setView(fingerprint);
        menu.setPositiveButton("Готово", null).show();
    }

    void contact(String id) { contact(id, null); }

    void contact(String id, Runnable history) {
        var contact = messenger.contacts().stream().filter(item -> item.id.equals(id)).findFirst().orElse(null);
        if (contact == null) return;
        var menu = new OrbitSheet.Builder(activity).setTitle(contact.displayName());
        if (history != null) menu.add("Открыть локальную историю", OrbitSymbol.CHAT, history);
        if (activity.directAvailable && messenger.coordinator.approved(contact))
            menu.add("Связаться через интернет", OrbitSymbol.NETWORK, () -> TransportActivity.openContact(activity, id));
        menu.add("Имя у меня", OrbitSymbol.EDIT, () -> edit("Имя у меня", contact.alias == null ? "" : contact.alias, name -> {
            try { messenger.alias(id, name); changed.run(); }
            catch (Exception error) { throw new IllegalStateException("Не удалось сохранить псевдоним.", error); }
        }));
        menu.add(contact.blocked ? "Разблокировать" : "Заблокировать", OrbitSymbol.BLOCK, () -> {
            try { messenger.block(id, !contact.blocked); changed.run(); }
            catch (Exception error) { showError("Не удалось обновить контакт."); }
        });
        menu.add("Удалить контакт", OrbitSymbol.DELETE, () -> confirmRemove(contact));
        menu.show();
    }

    private void confirmRemove(LanContact contact) {
        new OrbitSheet.Builder(activity).setTitle("Удалить контакт?")
                .setMessage("Неотправленные сообщения этому контакту будут удалены.")
                .setNegativeButton("Отмена", null).destructive(OrbitSheet.BUTTON_POSITIVE, "Удалить", (dialog, button) -> {
                    messenger.remove(contact.id);
                    changed.run();
                }).show();
    }

    private void edit(String title, String value, Consumer<String> save) {
        var box = activity.column();
        var input = editor(title, value, 48);
        input.setSingleLine(true);
        box.addView(input);
        var dialog = new OrbitSheet.Builder(activity).setTitle(title).setView(box)
                .setNegativeButton("Отмена", null).setPositiveButton("Сохранить", null).create();
        dialog.show();
        dialog.getButton(OrbitSheet.BUTTON_POSITIVE).setOnClickListener(view -> {
            try { save.accept(input.getText().toString()); dialog.dismiss(); }
            catch (RuntimeException error) { input.setError(error.getMessage()); }
        });
    }

    private EditText editor(String hint, String initial, int length) {
        var input = new EditText(activity);
        input.setHint(hint);
        input.setText(initial);
        OrbitSheet.styleInput(activity, input);
        input.setFilters(new InputFilter[] { new InputFilter.LengthFilter(length) });
        input.setLayoutParams(new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return input;
    }
}
