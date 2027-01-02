package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import android.view.View;
import android.view.Window;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONArray;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.URL;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import javax.net.ssl.HttpsURLConnection;

final class MobileUpdates implements AutoCloseable {
    private static final String API = "https://api.github.com/repos/BYlbyshik/orbit-launcher/releases?per_page=15";
    private static final long DAY = 86400000L;
    private final MainActivity owner;
    private final SharedPreferences preferences;
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final String version;
    private volatile boolean closed;
    private boolean foreground, busy, ready;
    private MobileRelease next;
    private String detail = "Проверка через GitHub. Установка только с вашего подтверждения.";
    private Dialog sheet;
    private TextView status, check, action;

    MobileUpdates(MainActivity activity) {
        owner = activity;
        preferences = owner.getSharedPreferences("mobile-updates", Context.MODE_PRIVATE);
        String current;
        try { current = owner.getPackageManager().getPackageInfo(owner.getPackageName(), 0).versionName; }
        catch (PackageManager.NameNotFoundException failure) { current = ""; }
        version = current == null ? "" : current;
        if (version.equals("3.0.14-preview.3"))
            detail = "Переход на стабильный канал. Установка сохранит ваши данные.";
    }

    void foreground(boolean visible) {
        foreground = visible;
        if (!visible) return;
        paint();
        long elapsed = version.equals(preferences.getString("checkedVersion", ""))
                ? System.currentTimeMillis() - preferences.getLong("attempt", 0) : DAY;
        if (preferences.getBoolean("daily", true) && (elapsed >= DAY || elapsed < 0)) check(false);
    }

    void show() {
        if (closed || sheet != null) return;
        var dialog = new Dialog(owner);
        sheet = dialog;
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        var page = owner.column();
        int pad = owner.dp(18);
        page.setPadding(pad, pad, pad, pad);
        var scroll = new ScrollView(owner);
        scroll.setBackground(MobileConnections.glass(owner, owner.connectionTheme(), 24, false));
        scroll.addView(page);
        page.addView(owner.label("Обновления", 22, MainActivity.PAPER, true));
        owner.add(page, owner.label(MobileEdition.CURRENT.label + "  ·  " + version, 14, MainActivity.MINT, true), 6);
        status = owner.label("", 14, MainActivity.PAPER, false);
        owner.add(page, status, 16);
        action = owner.button("", true, v -> {
            if (ready) install();
            else download();
        });
        owner.add(page, action, 12);
        check = owner.button("Проверить сейчас", false, v -> check(true));
        owner.add(page, check, 8);
        var toggle = new Switch(owner);
        toggle.setText("Автопроверка при входе");
        toggle.setTextColor(owner.themeColor(MainActivity.PAPER));
        toggle.setChecked(preferences.getBoolean("daily", true));
        toggle.setMinHeight(owner.rawDp(48));
        toggle.setOnCheckedChangeListener((view, enabled) -> preferences.edit().putBoolean("daily", enabled).apply());
        owner.add(page, toggle, 10);
        owner.add(page, owner.label("Раз в сутки при открытии Orbit. Файл загружается только по нажатию.", 12, MainActivity.MUTED, false), 2);
        owner.add(page, owner.button("Релизы на GitHub", false, v -> open("/releases")), 14);
        owner.add(page, owner.button("Сообщить об ошибке", false, v -> open("/issues/new?template=bug.yml")), 8);
        owner.add(page, owner.button("Готово", false, v -> dialog.dismiss()), 12);
        dialog.setContentView(scroll);
        dialog.setOnDismissListener(ignored -> { sheet = null; check = action = status = null; });
        paint();
        dialog.show();
        Window window = dialog.getWindow();
        if (window != null) {
            window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
            window.setLayout(owner.rawDp(Math.min(430, owner.getResources().getConfiguration().screenWidthDp - 24)), -2);
        }
    }

    private void paint() {
        if (sheet == null) return;
        status.setText(detail);
        check.setEnabled(!busy);
        check.setAlpha(busy ? .45f : 1f);
        action.setVisibility(next == null || busy ? View.GONE : View.VISIBLE);
        if (next != null) action.setText(ready ? owner.getPackageManager().canRequestPackageInstalls()
                ? "Установить " + next.version : "Разрешить установку в Android"
                : String.format(Locale.getDefault(), "Скачать %s  ·  %.1f МБ", next.version, next.bytes / 1048576d));
    }

    private void open(String path) {
        try { owner.startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(MobileRelease.HOME + path))); }
        catch (RuntimeException error) { notice("Не удалось открыть браузер."); }
    }

    private void notice(String text) {
        if (foreground && !closed) Toast.makeText(owner, text, Toast.LENGTH_LONG).show();
    }

    private void check(boolean manual) {
        if (busy || closed) return;
        MobileDiagnostics.note(MobileJournal.Event.UPDATE_CHECK, MobileJournal.Status.START);
        busy = true;
        detail = "Проверяем релизы на GitHub…";
        preferences.edit().putString("checkedVersion", version).putLong("attempt", System.currentTimeMillis()).apply();
        paint();
        worker.execute(() -> {
            try {
                MobileRelease release = latest();
                MobileDiagnostics.note(MobileJournal.Event.UPDATE_CHECK);
                owner.runOnUiThread(() -> {
                    if (closed) return;
                    busy = false;
                    ready = ready && release != null && next != null && release.sha.equals(next.sha) &&
                            MobileUpdateProvider.file(owner).isFile();
                    next = release;
                    detail = release == null ? "Установлена последняя версия." : "Доступно обновление " + release.version;
                    if (release != null && !manual && sheet == null && preferences.getBoolean("daily", true))
                        notice(detail + ". Откройте «Обновления».");
                    paint();
                });
            } catch (Exception failure) {
                MobileDiagnostics.failure(MobileJournal.Event.UPDATE_CHECK, failure);
                failed("Не удалось проверить GitHub. Проверьте сеть и повторите позже.");
            }
        });
    }

    private void failed(String reason) {
        owner.runOnUiThread(() -> {
            if (!closed) { busy = false; detail = reason; paint(); }
        });
    }

    private static HttpsURLConnection connect(URL url, boolean asset) throws IOException {
        for (int redirects = 0; redirects < 4; redirects++) {
            HttpsURLConnection http = (HttpsURLConnection) url.openConnection();
            http.setInstanceFollowRedirects(false);
            http.setUseCaches(false);
            http.setConnectTimeout(10000);
            http.setReadTimeout(18000);
            http.setRequestProperty("User-Agent", "Orbit-Mobile");
            http.setRequestProperty("Accept", asset ? "application/octet-stream" : "application/vnd.github+json");
            boolean keep = false;
            try {
                int code = http.getResponseCode();
                if (code == 200) { keep = true; return http; }
                if (!asset || code < 300 || code >= 400) throw new IOException();
                String location = http.getHeaderField("Location");
                if (location == null) throw new IOException();
                url = new URL(url, location);
                if (!MobileRelease.assetRedirect(url)) throw new IOException();
            } finally { if (!keep) http.disconnect(); }
        }
        throw new IOException();
    }

    private JSONArray releasePage(int page) throws Exception {
        var http = connect(new URL(API + "&page=" + page), false);
        JSONArray releases;
        try (var input = http.getInputStream(); var data = new ByteArrayOutputStream()) {
            byte[] buffer = new byte[16384];
            for (int n; (n = input.read(buffer)) != -1;) {
                if (data.size() + n > 1536 * 1024 || closed) throw new IOException();
                data.write(buffer, 0, n);
            }
            releases = new JSONArray(data.toString("UTF-8"));
        } finally { http.disconnect(); }
        return releases;
    }

    private MobileRelease latest() throws Exception {
        // Android and Windows share one feed. Scan older pages only if desktop releases
        // have pushed all Android packages off the first page.
        for (int page = 1; page <= 4 && !closed; page++) {
            var releases = releasePage(page);
            MobileRelease best = bestOnPage(releases);
            if (best != null) {
                if (MobileRelease.compare(best.version, MobileRelease.installedBase(version)) > 0) return best;
                return null;
            }
            if (releases.length() < 15) break;
        }
        throw new IOException("No stable Android package in the release feed");
    }

    private static MobileRelease bestOnPage(JSONArray releases) throws IOException, org.json.JSONException {
        MobileRelease best = null;
        for (int i = 0; i < releases.length(); i++) {
            var item = releases.getJSONObject(i);
            if (item.optBoolean("draft", true) || item.optBoolean("prerelease", true)) continue;
            String tag = item.optString("tag_name");
            if (!MobileRelease.stableTag(tag)) continue;
            var assets = item.optJSONArray("assets");
            if (assets == null) continue;
            for (int a = 0; a < assets.length(); a++) {
                var asset = assets.getJSONObject(a);
                if (!MobileRelease.ASSET.equals(asset.optString("name")) || !"uploaded".equals(asset.optString("state"))) continue;
                String url = asset.optString("browser_download_url"), digest = asset.optString("digest");
                long size = asset.optLong("size");
                var release = MobileRelease.parse(tag, url, digest, size);
                if (release == null) throw new IOException();
                if (best == null || MobileRelease.compare(release.version, best.version) > 0) best = release;
            }
        }
        return best;
    }

    @SuppressWarnings("deprecation")
    private void verifyPackage(File file, MobileRelease release) throws IOException {
        var manager = owner.getPackageManager();
        int flags = Build.VERSION.SDK_INT >= 28 ? PackageManager.GET_SIGNING_CERTIFICATES : PackageManager.GET_SIGNATURES;
        PackageInfo apk = manager.getPackageArchiveInfo(file.getAbsolutePath(), flags);
        PackageInfo installed;
        try { installed = manager.getPackageInfo(owner.getPackageName(), flags); }
        catch (PackageManager.NameNotFoundException failure) { throw new IOException(failure); }
        if (apk == null || !owner.getPackageName().equals(apk.packageName) ||
                !release.version.equals(apk.versionName)) throw new IOException();
        Signature[] previous, offered;
        if (Build.VERSION.SDK_INT >= 28) {
            if (apk.getLongVersionCode() <= installed.getLongVersionCode() || apk.signingInfo == null ||
                    installed.signingInfo == null || apk.signingInfo.hasMultipleSigners()) throw new IOException();
            previous = installed.signingInfo.getApkContentsSigners();
            offered = apk.signingInfo.getSigningCertificateHistory();
        } else {
            if (apk.versionCode <= installed.versionCode) throw new IOException();
            previous = installed.signatures;
            offered = apk.signatures;
        }
        if (previous == null || previous.length != 1 || offered == null ||
                !Arrays.asList(offered).contains(previous[0])) throw new IOException();
    }

    private void download() {
        if (closed || busy || next == null) return;
        MobileDiagnostics.note(MobileJournal.Event.UPDATE_DOWNLOAD, MobileJournal.Status.START);
        MobileRelease target = next;
        busy = true;
        ready = false;
        detail = "Загружаем обновление…";
        paint();
        worker.execute(() -> {
            File partial = null;
            try {
                partial = File.createTempFile("update-", ".apk", owner.getCacheDir());
                var http = connect(new URL(target.url), true);
                try (var input = http.getInputStream(); var output = new FileOutputStream(partial)) {
                    target.copy(input, output, percent -> owner.runOnUiThread(() -> {
                        if (closed) return;
                        detail = percent == 100 ? "Проверяем подпись…" : "Загрузка  ·  " + percent + "%";
                        paint();
                    }));
                } finally { http.disconnect(); }
                verifyPackage(partial, target);
                if (closed || !partial.renameTo(MobileUpdateProvider.file(owner))) throw new IOException();
                MobileDiagnostics.note(MobileJournal.Event.UPDATE_DOWNLOAD);
                owner.runOnUiThread(() -> {
                    if (closed) return;
                    busy = false;
                    ready = true;
                    detail = "Файл и подпись проверены. Перед установкой завершите звонок.";
                    paint();
                    if (sheet == null) notice("Обновление готово. Откройте «Обновления» для установки.");
                });
            } catch (Exception failure) {
                MobileDiagnostics.failure(MobileJournal.Event.UPDATE_DOWNLOAD, failure);
                failed("Не удалось скачать или проверить APK. Установка отменена.");
            } finally { if (partial != null) partial.delete(); }
        });
    }

    private void install() {
        if (closed || busy || !ready || next == null) return;
        if (!MobileUpdateProvider.file(owner).isFile()) {
            ready = false;
            detail = "Кэш очищен. Скачайте обновление ещё раз.";
            paint();
            return;
        }
        try {
            if (!owner.getPackageManager().canRequestPackageInstalls()) {
                try {
                    owner.startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                            Uri.parse("package:" + owner.getPackageName())));
                    detail = "Вернитесь в Orbit и подтвердите установку.";
                    paint();
                    return;
                } catch (android.content.ActivityNotFoundException unavailable) {
                    // Some builds handle the permission prompt in the package installer itself.
                }
            }
            owner.startActivity(new Intent(Intent.ACTION_VIEW)
                    .setDataAndType(MobileUpdateProvider.URI, MobileUpdateProvider.MIME)
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION));
        } catch (RuntimeException failure) {
            detail = "Android не открыл установщик. Откройте релиз на GitHub.";
        }
        paint();
    }

    @Override public void close() {
        closed = true;
        if (sheet != null) sheet.dismiss();
        worker.shutdownNow();
    }
}
