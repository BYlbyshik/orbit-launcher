package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.text.InputFilter;
import android.util.TypedValue;
import android.view.View;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.util.Locale;

import static dev.orbit.launcher.mobile.NetworkActivity.*;
import static dev.orbit.launcher.mobile.NetworkCoordinationUi.mask;
import static dev.orbit.launcher.mobile.NetworkCoordinationUi.watch;

/** Only the local Telegram bot uses this route. The password stays out of
 * the Android text editor until the user actually chooses to replace it. */
final class NetworkProxyUi {
    private final NetworkActivity a;
    private final NetworkSession session;
    private final MobileCoordination coordination;
    private final String[] modes = {"system", "direct", "socks5"};
    private final String[] titles = {"Система", "Напрямую", "SOCKS5"};
    private Dialog sheet;
    private LinearLayout tabs, fields;
    private TextView hint, state, test, save;
    private EditText address, user, password;
    private String mode, savedPassword;
    private Thread probe;

    NetworkProxyUi(NetworkActivity a, NetworkSession session, MobileCoordination coordination) {
        this.a = a;
        this.session = session;
        this.coordination = coordination;
    }

    private boolean current() {
        return a.valid() && session.coordination == coordination && sheet != null && sheet.isShowing();
    }

    void show() {
        if (!a.valid() || session.coordination != coordination) return;
        var proxy = coordination.proxy();
        mode = proxy.optString("mode", "system");
        String host = proxy.optString("address");
        if (host.regionMatches(true, 0, "socks5://", 0, 9)) host = host.substring(9);
        savedPassword = proxy.optString("password");
        var card = a.card();
        card.addView(a.title("Прокси Telegram"));
        card.addView(a.hint("Только для бота этой сети. Чаты, звонки и VPN сохранят свои маршруты."));
        tabs = a.vertical();
        card.addView(tabs);
        hint = a.hint("");
        card.addView(hint);
        fields = a.vertical();
        address = a.field(fields, "Адрес SOCKS5", "127.0.0.1:1080", host, 2048);
        user = a.field(fields, "Логин SOCKS5", "Необязательно", proxy.optString("user"), 255);
        password = a.field(fields, "Пароль SOCKS5", savedPassword.isEmpty() ? "Необязательно" : "Пароль сохранён", "", 255);
        mask(password);
        fields.addView(a.hint("Без авторизации оставьте логин и пароль пустыми. Адрес 127.0.0.1 ведёт на этот телефон."));
        card.addView(fields);
        state = a.hint("");
        state.setPadding(0, a.dp(12), 0, a.dp(6));
        state.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        card.addView(state);
        test = a.button("Проверить", false, this::check);
        save = a.button("Сохранить", true, this::submit);
        card.addView(a.row(test, save));
        card.addView(a.button("Отмена", false, a::dismiss));

        for (var input : new EditText[]{address, user, password}) {
            InputFilter guard = (source, start, end, dest, from, to) -> {
                if (end == start) return null;
                String value = source.subSequence(start, end).toString().toLowerCase(Locale.ROOT);
                if (value.contains("tg://") || value.contains("t.me/proxy") || value.contains("secret=") ||
                    input == address && (value.contains("@") || value.contains("?") || value.contains("#") ||
                            value.contains("://") && !value.trim().startsWith("socks5://"))) {
                    a.notice("Вставьте адрес и порт SOCKS5. Данные для входа вводятся отдельно.");
                    return dest.subSequence(from, to);
                }
                return null;
            };
            input.setFilters(new InputFilter[]{guard, input.getFilters()[0]});
        }
        watch(address, this::resetPassword);
        watch(user, this::resetPassword);
        watch(password, () -> { savedPassword = ""; password.setHint("Необязательно"); changed(); });
        choose(mode);
        sheet = a.present(card);
        sheet.setOnDismissListener(dialog -> {
            stop();
            savedPassword = "";
            password.getText().clear();
        });
    }

    private void resetPassword() {
        savedPassword = "";
        password.setHint("Необязательно");
        if (password.length() != 0) password.getText().clear();
        changed();
    }

    private void choose(String next) {
        mode = next;
        tabs.removeAllViews();
        var buttons = new TextView[modes.length];
        for (int i = 0; i < modes.length; i++) {
            String key = modes[i];
            var button = a.button(titles[i], mode.equals(key), () -> choose(key));
            button.setSelected(mode.equals(key));
            button.setSingleLine(true);
            button.setPadding(a.dp(3), a.dp(6), a.dp(3), a.dp(6));
            button.setAutoSizeTextTypeUniformWithConfiguration(10, 14, 1, TypedValue.COMPLEX_UNIT_SP);
            buttons[i] = button;
        }
        tabs.addView(a.row(buttons));
        fields.setVisibility(mode.equals("socks5") ? View.VISIBLE : View.GONE);
        hint.setText(mode.equals("socks5") ? "Все запросы бота пойдут только через этот прокси." :
                mode.equals("direct") ? "Подключаться к Telegram без системного прокси." :
                "Использовать системные настройки прокси Android.");
        changed();
    }

    private MobileBotClient.Route draft() throws MobileBotClient.Failure {
        return new MobileBotClient.Route(mode, address.getText().toString(), user.getText().toString(),
                savedPassword.isEmpty() ? password.getText().toString() : savedPassword);
    }

    private void enable(TextView button, boolean enabled) {
        button.setEnabled(enabled);
        button.setAlpha(enabled ? 1f : .45f);
    }

    private void stop() {
        if (probe != null) probe.interrupt();
        probe = null;
    }

    private void changed() {
        stop();
        boolean valid;
        try {
            draft();
            valid = true;
            state.setText("Проверка выполняется без токена бота.");
        } catch (MobileBotClient.Failure e) {
            valid = false;
            state.setText(e.getMessage());
        }
        enable(test, valid);
        enable(save, valid);
    }

    private void check() {
        if (probe != null || !current()) return;
        MobileBotClient.Route route;
        try { route = draft(); }
        catch (MobileBotClient.Failure e) { state.setText(e.getMessage()); return; }
        enable(test, false);
        state.setText("Проверяем соединение с Telegram…");
        probe = new Thread(() -> {
            var owner = Thread.currentThread();
            String message;
            try {
                MobileBotClient.probe(route);
                message = "Telegram доступен. Нажмите «Сохранить», чтобы применить настройки.";
            } catch (MobileBotClient.Failure e) { message = e.getMessage(); }
            String result = message;
            a.runOnUiThread(() -> {
                if (probe != owner) return;
                probe = null;
                if (sheet.isShowing()) {
                    enable(test, true);
                    state.setText(result);
                }
            });
        }, "Orbit bot route check");
        probe.start();
    }

    private void submit() {
        if (!current()) return;
        try {
            var proxy = draft().json();
            stop();
            a.dismiss();
            coordination.proxy(proxy);
        } catch (MobileBotClient.Failure e) { state.setText(e.getMessage()); }
    }
}
