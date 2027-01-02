package dev.orbit.launcher.mobile;

import android.app.Activity;
import android.content.Context;
import android.content.res.Configuration;
import android.content.Intent;
import android.os.Bundle;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/** The independent direct-contact page. A verified room conversation instead
 * attaches the same media host to its existing native chat. */
public class TransportActivity extends Activity {
    static final ExecutorService core = Executors.newSingleThreadExecutor();
    static String panelRoot; // Accessed only from core.
    private TransportController controller;

    static boolean available(Context context) { return TransportController.available(context); }
    static void openContact(MainActivity host, String id) { TransportController.openContact(host, id); }
    static void checkPin() { TransportController.checkPin(); }
    static void revoke(String id) { TransportController.revoke(id); }
    boolean visible() { return controller != null && controller.visible(); }
    void notice(String message) { controller.notice(message); }
    void showChats() { controller.showChats(); }
    void showNetworks() { controller.showNetworks(); }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        MobileDiagnostics.init(this);
        controller = new TransportController(this, null);
        controller.initialize(null);
    }
    @Override public void onBackPressed() { controller.leave(); }
    @Override protected void onStart() { super.onStart(); controller.onStart(); }
    @Override protected void onResume() { super.onResume(); controller.onResume(); }
    @Override protected void onStop() { controller.onStop(); super.onStop(); }
    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (controller != null) controller.resize();
    }
    @Override public void onRequestPermissionsResult(int code, String[] names, int[] results) {
        super.onRequestPermissionsResult(code, names, results);
        if (controller != null) controller.permissionResult(code, names, results);
    }
    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (controller != null) controller.activityResult(request, result, data);
    }
    @Override public void finish() {
        if (controller != null) controller.finishing();
        super.finish();
    }
    @Override protected void onDestroy() {
        if (controller != null) controller.dispose();
        super.onDestroy();
    }
}
