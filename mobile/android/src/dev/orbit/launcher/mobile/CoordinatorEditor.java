package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.text.InputFilter;
import android.text.InputType;
import android.view.View;
import android.widget.EditText;
import android.widget.Toast;

import java.util.concurrent.atomic.AtomicBoolean;

/** One editor for the coordinator screen and an interrupted contact-card exchange. */
final class CoordinatorEditor {
    private CoordinatorEditor() {}

    static void show(Activity host, ContactCoordinator.Settings settings, Runnable changed) {
        if (settings.locked()) {
            new OrbitSheet.Builder(host).setTitle("Профиль недоступен")
                    .setMessage("Разблокируйте телефон и перезапустите Orbit. Сохранённые ключи не изменены.")
                    .setPositiveButton("Закрыть", null).show();
            return;
        }
        var address = new EditText(host);
        OrbitSheet.styleInput(host, address);
        address.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        address.setHint("https://orbit.example.org");
        address.setSingleLine(true);
        address.setTextDirection(View.TEXT_DIRECTION_LTR);
        address.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        address.setSaveEnabled(false);
        address.setFilters(new InputFilter[]{new InputFilter.LengthFilter(321)});
        address.setText(settings.saved());
        var cancel = new AtomicBoolean();
        var menu = new OrbitSheet.Builder(host).setTitle("Сервер HTTPS")
                .setMessage("Укажите один адрес на обоих устройствах. Сервер видит IP и время подключения. " +
                        "Для прямых чатов используется STUN Google. Сообщения и звонки идут напрямую.")
                .setView(address)
                .setNegativeButton("Отмена", null).setPositiveButton("Проверить и сохранить", null)
                .setOnDismissListener(d -> cancel.set(true));
        var networks = menu.toggle("Восстанавливать сети Orbit", settings.networks());
        // A new server suggested during a contact exchange cannot inherit a
        // previous server's approval for the user's Orbit network profiles.
        NetworkCoordinationUi.watch(address, () -> networks.setChecked(false));
        var dialog = menu.show();
        var save = dialog.getButton(OrbitSheet.BUTTON_POSITIVE);
        java.util.function.Consumer<String> apply = origin -> {
            if (!dialog.isShowing() || !save.isEnabled()) return;
            save.setEnabled(false);
            address.setEnabled(false);
            networks.setEnabled(false);
            dialog.setMessage("Проверяем сервер…");
            settings.configure(origin, networks.isChecked(), cancel, error -> {
                if (!dialog.isShowing() || host.isDestroyed() || host.isFinishing()) return;
                if (!error.isEmpty()) {
                    dialog.setMessage(error);
                    address.setEnabled(true);
                    save.setEnabled(true);
                    networks.setEnabled(true);
                    return;
                }
                dialog.dismiss();
                Toast.makeText(host, "Сервер подключён", Toast.LENGTH_SHORT).show();
                changed.run();
            });
        };
        save.setOnClickListener(v -> {
            String origin;
            try { origin = InternetContact.origin(address.getText().toString()); }
            catch (Exception invalid) { address.setError("Нужен адрес HTTPS без пути и параметров."); return; }
            if (!settings.saved().isEmpty() && !settings.saved().equals(origin)) {
                new OrbitSheet.Builder(host).setTitle("Сменить сервер?")
                        .setMessage("Для прямых чатов обменяйтесь новыми кодами. Подтверждённые участники сетей сохранятся.")
                        .setNegativeButton("Отмена", null).setPositiveButton("Сменить", (d, b) -> apply.accept(origin)).show();
            } else apply.accept(origin);
        });
    }
}
