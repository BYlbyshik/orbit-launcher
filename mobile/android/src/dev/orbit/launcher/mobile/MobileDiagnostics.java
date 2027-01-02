package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.widget.Toast;

import java.io.File;
import java.io.IOException;
import java.util.concurrent.atomic.AtomicBoolean;

import org.json.JSONArray;
import org.json.JSONObject;

import static dev.orbit.launcher.mobile.MobileJournal.Event;
import static dev.orbit.launcher.mobile.MobileJournal.Status;

/** Local-only support bundle. The user chooses where Android saves the ZIP. */
final class MobileDiagnostics {
    private static final String SETTINGS = "orbit-diagnostics";
    private static final int EXPORT = 7640;
    private static final AtomicBoolean exporting = new AtomicBoolean();
    private static volatile MobileJournal journal;

    static synchronized void init(Context context) {
        if (journal != null) return;
        try {
            Context app = context.getApplicationContext();
            boolean enabled = app.getSharedPreferences(SETTINGS, Context.MODE_PRIVATE).getBoolean("enabled", true);
            String version = app.getPackageManager().getPackageInfo(app.getPackageName(), 0).versionName;
            String edition = app.getPackageName().endsWith(".preview") ? MobileEdition.CURRENT.name() : "CLASSIC";
            File home = app.getNoBackupFilesDir();
            if (home == null) return;
            journal = new MobileJournal(new File(home, SETTINGS), enabled, edition, version,
                    Build.VERSION.SDK_INT, MobileJournal.LIMIT);
            ContactApi.diagnostic = (reply, error) -> {
                if (reply != null) take(reply);
                else failure(Event.SERVER_CHECK, error);
            };
            MobileBotClient.diagnostic = MobileDiagnostics::bot;
            note(Event.APP_START);
        } catch (Exception offline) { /* Diagnostics never gate application startup. */ }
    }

    static void note(Event event) { note(event, Status.OK); }

    static void note(Event event, Status status) {
        MobileJournal log = journal;
        if (log != null && log.enabled()) log.event(event, status);
    }

    static void failure(Event event, Throwable error) { note(event, MobileJournal.classify(error)); }

    private static void bot(String method, String code) {
        Event event;
        switch (method) {
            case "getMe": event = Event.BOT_CHECK; break;
            case "getWebhookInfo": event = Event.BOT_WEBHOOK; break;
            case "getUpdates": event = Event.BOT_POLL; break;
            case "sendMessage": event = Event.BOT_SEND; break;
            default: return;
        }
        Status status;
        switch (code) {
            case "ok": status = Status.OK; break;
            case "token": case "denied": case "recipient": status = Status.DENIED; break;
            case "cancel": status = Status.CANCELLED; break;
            case "rate": status = Status.LIMITED; break;
            case "timeout": status = Status.TIMEOUT; break;
            case "proxy": case "proxyFields": case "proxyAuth": status = Status.PROXY; break;
            case "conflict": status = Status.CONFLICT; break;
            case "network": status = Status.UNREACHABLE; break;
            default: status = Status.FAILED;
        }
        note(event, status);
    }

    static void take(JSONObject reply) {
        Object batch = reply.remove("Diagnostics");
        MobileJournal log = journal;
        if (log == null || !log.enabled() || !(batch instanceof JSONArray)) return;
        var list = (JSONArray) batch;
        for (int i = 0; i < Math.min(list.length(), 96); i++) {
            var row = list.optJSONObject(i);
            if (row != null && row.opt("Event") instanceof String)
                log.transport(row.optLong("At", 0), row.optString("Event"), row.optInt("Code", 0));
        }
    }

    static void show(Activity host) {
        init(host);
        var log = journal;
        if (log == null) { toast(host, "Журнал недоступен. Проверьте свободное место на телефоне."); return; }
        var sheet = new OrbitSheet.Builder(host).setTitle("Диагностика");
        sheet.toggle("Локальный журнал", log.enabled()).setOnCheckedChangeListener((button, checked) -> {
            log.enable(checked);
            host.getSharedPreferences(SETTINGS, Context.MODE_PRIVATE).edit().putBoolean("enabled", checked).apply();
        });
        sheet.setMessage("Повторите сбой и сохраните архив на обоих устройствах. Передайте его вручную.\n\n" +
                "Внутри время, версия, этапы подключения и типы ошибок. Без переписки, адресов, имён и ключей. " +
                "Старые записи заменяются автоматически, максимум 512 КиБ. При отключении прежние записи остаются до очистки.");
        sheet.add("Собрать логи", OrbitSymbol.FILE, () -> choose(host));
        sheet.add("Очистить журнал", OrbitSymbol.DELETE, () ->
                new OrbitSheet.Builder(host).setTitle("Очистить журнал?")
                    .setMessage("Записи на этом устройстве будут удалены. Ранее сохранённые архивы останутся.")
                    .setNegativeButton("Отмена", null)
                    .destructive(OrbitSheet.BUTTON_POSITIVE, "Очистить", (d, i) ->
                            log.clear(ok -> toast(host, ok ? "Журнал очищен" : "Не удалось очистить журнал"))).show());
        sheet.setPositiveButton("Готово", null).show();
    }

    private static void choose(Activity host) {
        if (exporting.get()) { toast(host, "Архив уже сохраняется."); return; }
        try {
            host.startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT)
                    .addCategory(Intent.CATEGORY_OPENABLE).setType("application/zip")
                    .putExtra(Intent.EXTRA_TITLE, "Orbit-Android-" + System.currentTimeMillis() + ".zip"), EXPORT);
        } catch (RuntimeException unavailable) { toast(host, "Не удалось открыть приложение для сохранения файлов."); }
    }

    static boolean result(Activity host, int code, int result, Intent data) {
        if (code != EXPORT) return false;
        if (result != Activity.RESULT_OK) return true;
        var uri = data == null ? null : data.getData();
        var log = journal;
        if (log == null || uri == null || !"content".equals(uri.getScheme()) || uri.getAuthority() == null ||
                uri.getAuthority().startsWith(host.getPackageName() + ".")) {
            toast(host, "Выберите папку для сохранения архива.");
            return true;
        }
        if (!exporting.compareAndSet(false, true)) return true;
        Context app = host.getApplicationContext();
        log.archive(bytes -> {
            if (bytes == null) {
                exporting.set(false);
                toast(host, "Не удалось собрать журнал.");
                return;
            }
            // A slow user-selected document provider must not block network logging.
            new Thread(() -> {
                try (var stream = app.getContentResolver().openOutputStream(uri, "wt")) {
                    if (stream == null) throw new IOException();
                    stream.write(bytes);
                } catch (IOException | RuntimeException failure) {
                    toast(host, "Архив не сохранён. Проверьте свободное место и доступ к папке.");
                    return;
                } finally { exporting.set(false); }
                toast(host, "Архив сохранён. Его можно прикрепить к сообщению.");
            }, "Orbit ZIP export").start();
        });
        return true;
    }

    private static void toast(Activity host, String message) {
        host.runOnUiThread(() -> Toast.makeText(host.getApplicationContext(), message, Toast.LENGTH_LONG).show());
    }
}
