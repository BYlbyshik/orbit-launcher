package dev.orbit.launcher.mobile;

import android.content.Intent;
import android.net.Uri;
import android.text.Editable;
import android.text.InputType;
import android.text.TextWatcher;
import android.view.View;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.TextView;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashMap;
import java.util.Locale;
import java.time.Instant;
import java.time.ZoneId;
import java.time.format.DateTimeFormatter;

import static dev.orbit.launcher.mobile.NetworkActivity.*;

/** One sheet per edit. Connection events redraw the cards behind a sheet without
 * copying sensitive inputs into the page state, accessibility labels or intents. */
final class NetworkCoordinationUi {
    private final NetworkActivity a;
    private final NetworkSession session;
    private Runnable updateSetup;
    private boolean changingServer;
    private String serverNote = "";
    private final HashMap<String,RecoveryRow> recoveryRows=new HashMap<>();
    private static final DateTimeFormatter CLOCK=DateTimeFormatter.ofPattern("HH:mm:ss", Locale.ROOT);
    private static final DateTimeFormatter DATED=DateTimeFormatter.ofPattern("dd.MM HH:mm:ss", Locale.ROOT);

    // Update two existing labels on the normal network snapshot. No countdown
    // timer and no page rebuild when only one friend's delivery state changes.
    private final class RecoveryRow {
        final TextView message, times;
        MobileResume.Progress progress;
        String current;
        long due;
        RecoveryRow(LinearLayout card) {
            message=a.label("",14,PAPER,false);
            times=a.label("",13,MUTED,false);
            card.addView(message);
            card.addView(times);
        }
        String time(long stamp,long now) {
            var zone=ZoneId.systemDefault();
            var today=Instant.ofEpochMilli(System.currentTimeMillis()).atZone(zone);
            var when=today.plusNanos((stamp-now)*1000000L);
            return (today.toLocalDate().equals(when.toLocalDate()) ? CLOCK : DATED).format(when);
        }
        void update(MobileCoordination c,String id) {
            String text=c.recoveryStatus(id);
            long now=c.clock(), next=c.nextAttempt(id);
            if (next<=now) next=0;
            var p=c.progress(id);
            if (progress==p && due==next && text.equals(current)) return;
            current=text;
            progress=p;
            due=next;
            message.setVisibility(text.isEmpty() ? View.GONE : View.VISIBLE);
            message.setText(text);
            var detail=new StringBuilder();
            if (p!=null && !text.isEmpty()) {
                detail.append(p.bot ? "Telegram" : "Локальный чат");
                detail.append("  ·  Попытка ").append(time(p.attempt,now));
                if (p.reply>=0) detail.append("\nПоследний ответ ").append(time(p.reply,now));
            }
            if (next>0) {
                if (detail.length()>0) detail.append("\n");
                detail.append("Повтор не раньше ").append(time(next,now));
            }
            times.setVisibility(detail.length()==0 ? View.GONE : View.VISIBLE);
            times.setText(detail.toString());
        }
    }

    NetworkCoordinationUi(NetworkActivity activity, NetworkSession session) {
        this.a = activity;
        this.session = session;
    }

    private boolean current(MobileCoordination c) {
        return a.valid() && c != null && c == session.coordination && !session.state().optBoolean("Revoked");
    }

    private boolean same(MobileCoordination c, JSONObject old, boolean binding) {
        var item = c.member(old.optString("ID"));
        boolean ok = current(c) && item != null && item.optBoolean("Approved") &&
                old.optString("Ticket").equals(item.optString("Ticket")) &&
                (!binding || (item.optBoolean("Linked") && item.optString("Binding").equals(old.optString("Binding"))));
        if (!ok) a.notice("Состояние участника изменилось. Откройте его карточку заново.");
        return ok;
    }

    boolean automaticTicket(JSONObject pending) {
        return pending != null && (pending.optBoolean("Coordinated") ||
                session.coordination != null && session.coordination.owns(pending.optString("Ticket")));
    }

    private boolean networkServer() {
        return session.server != null && !session.server.networkServer().isEmpty();
    }

    void signature(StringBuilder signature) {
        if (updateSetup!=null) updateSetup.run();
        if (!a.coordinationVisible()) recoveryRows.clear();
        if (session.server != null) signature.append("/server/").append(session.server.enabled())
                .append(session.server.networks()).append(changingServer)
                .append(session.state().optString("Coordination"));
        var c = session.coordination;
        if (c == null) return;
        signature.append("/bot/").append(c.connected()).append(c.enabled()).append(c.hasToken())
                .append(c.autoBind()).append(c.automatic()).append(c.username()).append(c.status());
        if (a.coordinationVisible()) signature.append('/').append(c.botHealth());
        var pending = session.state().optJSONObject("Pending");
        if (automaticTicket(pending)) signature.append("/retry/").append(pending.optString("Ticket"));
    }

    void memberSignature(StringBuilder signature, JSONObject device) {
        var c = session.coordination;
        if (c == null) return;
        // Avoid parsing every member's binding at each polling interval. The
        // original value is always checked before accepting a request.
        String id = device.optString("ID");
        var row=recoveryRows.get(id);
        if (row!=null) row.update(c,id);
        signature.append('|').append(c.bound(id)).append(c.savedContact(id)).append(c.paused(id)).append(c.waiting(id))
                .append(device.optString("Binding").hashCode());
    }

    void summary(LinearLayout card) {
        var c = session.coordination;
        if (c == null) return;
        var pending = session.state().optJSONObject("Pending");
        if (automaticTicket(pending)) {
            boolean server = pending.optBoolean("Coordinated");
            card.addView(a.label(server ? "Восстанавливаем связь через HTTPS…" : "Восстанавливаем связь…", 14, MINT, true));
            card.addView(a.button("Приостановить", false, () -> {
                if (server) {
                    var now = session.state().optJSONObject("Pending");
                    if (current(c) && now != null && now.optBoolean("Coordinated")
                            && now.optString("Ticket").equals(pending.optString("Ticket")))
                        c.pause(now.optString("Peer"), true);
                    return;
                }
                if (!current(c) || !c.owns(pending.optString("Ticket"))) return;
                session.send(session.command("cancel", "Ticket", pending.optString("Ticket"),
                        "Peer", pending.optString("Peer"), "Session", pending.optString("Session")), null);
            }));
            return;
        }
        int requests = 0;
        var members = NetworkSession.array(session.state(), "Members");
        for (int i = 0; i < members.length(); i++) {
            var m = members.optJSONObject(i);
            if (m != null && c.requested(m.optString("ID"))) requests++;
        }
        if (requests > 0) card.addView(a.label("Запросы на привязку   ·   " + requests, 14, MINT, true));
        if (c.automatic() && networkServer() && !session.state().optString("Coordination").isEmpty())
            card.addView(a.hint(session.state().optString("Coordination")));
        if (c.enabled() || c.botFailed()) card.addView(a.label(c.botFailed() ? c.botHealth() : c.status(),
                13, c.connected() && !c.botFailed() ? MINT : MUTED, false));
    }

    void startup(LinearLayout card) {
        var c = session.coordination;
        if (c == null) return;
        var start = a.option(card, "Возвращаться в сеть при запуске и после обрыва", c.automatic());
        start.setOnClickListener(v -> {
            if (current(c)) {
                c.automatic(start.isChecked());
                start.setChecked(c.automatic());
            }
        });
        card.addView(a.hint("Сначала Orbit проверит локальную сеть, затем включённые способы связи. VPN включается вручную."));
    }

    void memberNote(LinearLayout card, JSONObject m) {
        var c = session.coordination;
        if (c == null || !m.optBoolean("Approved")) return;
        String id = m.optString("ID");
        if (c.requested(id)) card.addView(a.button("Запрос на привязку", false, () -> a.navigate("coordination")));
        else if (c.waiting(id)) card.addView(a.hint("Ждём подтверждения привязки"));
        else if (c.paused(id)) card.addView(a.hint("Автосвязь на паузе"));
        else if (c.bound(id) && (c.enabled() || c.botFailed()))
            card.addView(a.hint(c.botFailed() || !c.connected() ? c.botHealth() : "Боты привязаны"));
        else if (c.savedContact(id)) card.addView(a.hint("Сохранён локальный контакт"));
    }

    void memberActions(LinearLayout card, JSONObject m) {
        var c = session.coordination;
        if (c == null) return;
        if (networkServer() || c.paused(m.optString("ID")) || c.bound(m.optString("ID"))
                || c.savedContact(m.optString("ID"))) pauseButton(card, c, m);
        card.addView(a.button("Координация", false, () -> a.navigate("coordination")));
    }

    private void pauseButton(LinearLayout card, MobileCoordination c, JSONObject m) {
        String id = m.optString("ID");
        boolean paused = c.paused(id);
        card.addView(a.button(paused ? "Возобновить автосвязь" : "Приостановить автосвязь", false, () -> {
            a.dismiss();
            if (same(c, m, false) && c.paused(id) == paused) c.pause(id, !paused);
        }));
    }

    private void updateServer(String origin, boolean networks) {
        if (!a.valid() || changingServer) return;
        changingServer = true;
        serverNote = origin.isEmpty() ? "Отключаем сервер…" : "Сохраняем настройки…";
        session.refresh();
        session.server.configure(origin, networks, new java.util.concurrent.atomic.AtomicBoolean(), error -> {
            changingServer = false;
            serverNote = error;
            if (a.valid()) session.refresh();
        });
    }

    private void serverCard(LinearLayout body) {
        var s = session.server;
        var card = a.spotlight();
        body.addView(card);
        var c = MobileCoordination.managed(session.state()) ? session.coordination : null;
        if (c != null && !c.loading() && !c.storageFailed()) {
            String ways = networkServer() ? c.enabled() ? "HTTPS и Telegram" : "HTTPS" :
                    c.enabled() ? "Telegram" : "Только локальная сеть";
            a.heading(card, "Автосвязь  ·  " + session.state().optString("Name"),
                    c.automatic() ? ways : "На паузе");
        } else a.heading(card, "Чаты и сети Orbit", "Способы связи");
        card.addView(a.hint("Выберите один или оба способа для подтверждённых участников. Для прямых чатов через интернет нужен HTTPS."));
        if (s == null || s.locked()) {
            card.addView(a.hint("Не удалось открыть ключ сервера. Разблокируйте телефон и перезапустите Orbit."));
            return;
        }
        Runnable edit = () -> {
            if (a.valid() && !changingServer) CoordinatorEditor.show(a, s, () -> {
                serverNote = "";
                session.refresh();
            });
        };
        var toggle = a.toggle(card, "Сервер HTTPS", s.enabled());
        toggle.setEnabled(!changingServer);
        toggle.setOnClickListener(v -> {
            toggle.setChecked(s.enabled());
            if (s.saved().isEmpty()) edit.run();
            else if (!s.enabled()) updateServer(s.saved(), s.networks());
            else a.ask("Отключить сервер?", "Прямое соединение через этот сервер завершится. Адрес и ключи сохранятся. Настройки Telegram не изменятся.",
                    "Отключить", () -> updateServer("", s.networks()));
        });
        if (!s.saved().isEmpty()) {
            var origin = a.label(s.saved(), 14, MUTED, false);
            origin.setTextDirection(View.TEXT_DIRECTION_LTR);
            origin.setTextIsSelectable(true);
            card.addView(origin);
        }
        if (s.enabled()) {
            var networks = a.option(card, "Восстанавливать сети Orbit", s.networks());
            networks.setEnabled(!changingServer);
            networks.setOnClickListener(v -> updateServer(s.server(), networks.isChecked()));
            if (s.networks()) {
                if (c != null && !session.automatic())
                    card.addView(a.hint("Автосвязь этой сети выключена. Включите её ниже."));
                else if (c != null) {
                    if (session.state().optString("Stun").isEmpty())
                        card.addView(a.hint("Для связи через интернет включите STUN в настройках сети на обоих устройствах."));
                    if (!session.state().optString("Coordination").isEmpty())
                        card.addView(a.hint(session.state().optString("Coordination")));
                }
            } else card.addView(a.hint("Сейчас сервер используется только для прямых чатов."));
        }
        if (!serverNote.isEmpty()) card.addView(a.label(serverNote, 14, PAPER, true));
        if (!changingServer) card.addView(a.button(s.saved().isEmpty() ? "Указать адрес" : "Адрес и проверка",
                s.saved().isEmpty(), edit));
    }

    void show(LinearLayout body) {
        recoveryRows.clear();
        serverCard(body);
        var c = MobileCoordination.managed(session.state()) ? session.coordination : null;
        var back = a.button(a.coordinationOnly() ? "Вернуться в чаты" : "К сети", false, a::onBackPressed);
        if (c == null || c.loading() || c.storageFailed()) {
            var info = a.card();
            info.addView(a.title("Telegram"));
            info.addView(a.hint(c == null ? "Telegram настраивается для каждой сети отдельно. Создайте сеть или подтвердите участие по коду." : c.status()));
            if (c != null && c.storageFailed()) {
                info.addView(a.danger("Сбросить профиль сети", () -> a.ask("Сбросить настройки автосвязи?",
                        "Будут удалены привязки, прокси, паузы и токен бота для этой сети. Адрес сервера сохранится.",
                        "Сбросить", () -> { if (current(c) && c.storageFailed()) c.disable(true); })));
            }
            info.addView(back);
            body.addView(info);
            return;
        }
        var card = a.card();
        boolean saved = c.hasToken();
        var telegram = a.toggle(card, "Telegram  ·  " + session.state().optString("Name"),
                c.enabled() || c.checking());
        telegram.setOnClickListener(v -> {
            telegram.setChecked(c.enabled() || c.checking());
            if (!current(c)) return;
            if (c.enabled() || c.checking()) c.disable(false);
            else if (!c.hasToken()) setup(c);
            else c.enable("", c.proxy());
        });
        if (saved && !c.username().isEmpty()) {
            a.person(card, "@" + c.username(), c.botHealth(), c.connected() && !c.botFailed());
            if (!c.botFailed() && !c.checking() && c.connected() && !c.status().startsWith("Подключён @"))
                card.addView(a.hint(c.status()));
        } else {
            card.addView(a.hint("Для этой сети можно дополнительно связать ботов. Каждый участник подключает своего бота."));
            if (c.checking() || c.botFailed()) card.addView(a.label(c.botHealth(), 14, MUTED, true));
        }
        var configure = a.button("Настроить бота", false, () -> {
            if (!current(c)) return;
            if (c.hasToken()) manage(c); else setup(c);
        });
        String mode = c.proxy().optString("mode");
        String title = mode.equals("socks5") ? "SOCKS5" : mode.equals("direct") ? "Напрямую" : "Система";
        var route = a.button("Прокси  ·  " + title, false, () -> new NetworkProxyUi(a, session, c).show());
        route.setContentDescription("Прокси");
        card.addView(a.row(configure, route));
        body.addView(card);

        var options = a.card();
        options.addView(a.label("Автосвязь", 17, PAPER, true));
        startup(options);
        if (saved) {
            var auto = a.option(options, "Автопривязка подтверждённых устройств", c.autoBind());
            auto.setOnClickListener(v -> { if (current(c)) c.autoBind(auto.isChecked()); });
            options.addView(a.hint("Для автоматической привязки включите её у обоих участников. Для отдельных друзей отправляйте запросы вручную."));
        }
        body.addView(options);

        var members = NetworkSession.array(session.state(), "Members");
        var list = new ArrayList<JSONObject>();
        for (int i = 0; i < members.length(); i++) {
            var device = members.optJSONObject(i);
            if (device != null) list.add(device);
        }
        list.sort(Comparator.comparingInt(m -> c.requested(m.optString("ID")) ? 0 : m.optBoolean("Linked") ? 1 : 2));
        body.addView(a.label("Связь с друзьями", 18, PAPER, true));
        if (list.isEmpty()) body.addView(a.hint("Пригласите друга в сеть и сверьте код. Дальше Orbit сможет восстанавливать связь автоматически."));
        else if (list.stream().anyMatch(m -> c.bound(m.optString("ID"))))
            body.addView(a.hint("Telegram подтверждает отправку. Время ответа появится, когда Orbit проверит ответ устройства друга."));
        for (var m : list) person(body, c, m);
        if (saved) body.addView(a.hint("Telegram видит время и объём служебного обмена. Звонки, файлы и игровой трафик идут напрямую."));
        body.addView(back);
    }

    private void person(LinearLayout body, MobileCoordination c, JSONObject m) {
        String id = m.optString("ID");
        boolean requested = c.requested(id), waiting = c.waiting(id), bound = c.bound(id);
        boolean linked = m.optBoolean("Linked"), approved = m.optBoolean("Approved");
        var card = requested ? a.spotlight() : a.card();
        String bot = c.peerName(id);
        String detail = !approved ? "Нужна повторная сверка" :
                requested ? "Запрос на привязку" : waiting ? "Ждём согласия" :
                linked ? "На связи" :
                bound ? "Привязка сохранена" : c.savedContact(id) ? "Локальный контакт" : "Нет соединения";
        a.person(card, m.optString("Name"), detail + "   ·   ID " + tag(id), linked);
        if (!bot.isEmpty()) card.addView(a.label(bot.startsWith("@") ? bot : "@" + bot, 14, MINT, true));
        if (approved && (bound && c.enabled() || c.savedContact(id))) {
            var row=new RecoveryRow(card);
            recoveryRows.put(id,row);
            row.update(c,id);
        }
        if (approved && linked && c.connected() && requested) {
            card.addView(a.hint("После подтверждения боты смогут восстанавливать соединение. Права VPN останутся прежними."));
            card.addView(a.button("Принять привязку", true, () -> {
                if (same(c, m, true) && c.requested(id) && !c.bound(id)) c.bind(id);
            }));
            card.addView(a.button("Отклонить", false, () -> {
                if (same(c, m, true) && c.requested(id) && !c.bound(id)) c.unbind(id);
            }));
        } else if (waiting) {
            card.addView(a.button("Отменить запрос", false, () -> {
                if (same(c, m, false) && c.waiting(id) && !c.bound(id)) c.unbind(id);
            }));
        } else if (approved && bound) {
            pauseButton(card, c, m);
            card.addView(a.danger("Отвязать", () -> a.ask("Отвязать ботов?",
                    "Прямая связь и доступ по VPN сохранятся. Для восстановления через Telegram понадобится новая привязка.",
                    "Отвязать", () -> { if (same(c, m, false) && c.bound(id)) c.unbind(id); })));
        } else if (approved && linked && c.connected()) {
            card.addView(a.button("Запросить привязку", true, () -> {
                if (same(c, m, true) && !c.bound(id) && !c.waiting(id) && !c.requested(id)) c.bind(id);
            }));
        } else if (approved && !c.savedContact(id) && !networkServer()) {
            card.addView(a.hint(linked ? "Для привязки подключите своего бота." :
                    "Для автосвязи подключитесь через локальный чат или свяжите ботов, пока друг в сети."));
        }
        if (approved && (c.savedContact(id) || c.paused(id) || networkServer()) && !bound) {
            if (linked && c.savedContact(id)) card.addView(a.hint("Для возврата через локальный чат включите его на обоих устройствах."));
            pauseButton(card, c, m);
        }
        if (approved && (linked || session.messages.containsKey(id)))
            card.addView(a.button("Написать", false, () -> { if (same(c, m, false)) a.openChat(id); }));
        body.addView(card);
    }

    private void manage(MobileCoordination c) {
        var card = a.card();
        card.addView(a.title("Ваш бот"));
        if (!c.username().isEmpty()) card.addView(a.label("@" + c.username(), 16, MINT, true));
        if (c.botId() > 0) card.addView(a.button("Копировать ID бота", false, () -> {
            if (current(c) && c.botId() > 0) a.copy(Long.toString(c.botId()));
        }));
        card.addView(a.hint("Отключение сохраняет токен и привязки на телефоне. Для перехода на другого бота потребуется заново связать устройства."));
        card.addView(a.button("Сменить токен", false, () -> a.ask("Заменить бота?",
                "При замене потребуется повторно привязать друзей.", "Продолжить", () -> setup(c))));
        card.addView(a.danger("Забыть бота", () -> a.ask("Забыть бота?",
                "Удалить сохранённый токен, настройки прокси и привязки с этого телефона? Повторное подключение потребует токен.",
                "Забыть", () -> { if (current(c)) c.disable(true); })));
        card.addView(a.button("Отмена", false, a::dismiss));
        a.present(card);
    }

    private void setup(MobileCoordination c) {
        if (!current(c)) return;
        var card = a.card();
        card.addView(a.title("Подключить Telegram"));
        card.addView(a.label("1   Создайте своего бота", 16, PAPER, true));
        card.addView(a.hint("Отправьте команду /newbot в @BotFather. На каждом устройстве нужен отдельный бот."));
        card.addView(a.row(a.button("Открыть BotFather", false, () -> {
            try { a.startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse("https://t.me/BotFather"))); }
            catch (RuntimeException unavailable) { a.notice("Откройте @BotFather в Telegram."); }
        }), a.button("Копировать /newbot", false, () -> a.copy("/newbot"))));
        card.addView(a.label("2   Разрешите связь между ботами", 16, PAPER, true));
        card.addView(a.hint("В настройках бота включите Bot-to-Bot Communication Mode. Попросите друга сделать то же самое."));
        card.addView(a.label("3   Вставьте токен", 16, PAPER, true));
        card.addView(a.hint("Токен хранится на этом телефоне. Никому его не отправляйте."));
        var token = a.field(card, "Токен бота", "Из @BotFather", "", 160);
        mask(token);
        var feedback = a.label("", 14, PAPER, true);
        feedback.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        card.addView(feedback);
        var enable = a.button("Подключить", true, () -> {});
        var hide = a.button("Отмена", false, a::dismiss);
        card.addView(a.row(enable, hide));
        var sheet=a.present(card);
        class Check implements Runnable {
            boolean submitted, invalid;
            @Override public void run() {
                if (!sheet.isShowing() || !current(c)) return;
                if (submitted && c.connected() && !c.botFailed()) { sheet.dismiss(); return; }
                boolean busy=c.checking();
                boolean ready=!busy && token.length()>0;
                String text=invalid ? "Проверьте формат токена. Скопируйте его целиком из @BotFather." :
                        busy || c.botFailed() || c.storageFailed() ? c.botHealth() : "";
                if (!text.contentEquals(feedback.getText())) feedback.setText(text);
                feedback.setVisibility(text.isEmpty() ? View.GONE : View.VISIBLE);
                token.setEnabled(!busy);
                enable.setEnabled(ready);
                enable.setAlpha(ready ? 1f : .5f);
                enable.setText(busy ? "Проверяем…" : submitted ? "Повторить" : "Подключить");
                hide.setText(busy ? "Скрыть" : "Отмена");
            }
        }
        var check=new Check();
        updateSetup=check;
        enable.setOnClickListener(v -> {
            if (!current(c) || c.checking()) return;
            String value=token.getText().toString().trim();
            check.invalid=!MobileBotClient.validToken(value);
            if (!check.invalid) {
                check.submitted=true;
                c.enable(value,c.proxy());
            }
            check.run();
        });
        watch(token, () -> { check.invalid=false; check.run(); });
        sheet.setOnDismissListener(dialog -> {
            if (updateSetup==check) updateSetup=null;
            token.getText().clear();
        });
        check.run();
    }

    static void mask(EditText input) {
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD |
                InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        input.setSaveEnabled(false);
        input.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
    }

    static void watch(EditText input, Runnable changed) {
        input.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence value, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence value, int start, int before, int count) {}
            @Override public void afterTextChanged(Editable value) { changed.run(); }
        });
    }
}
