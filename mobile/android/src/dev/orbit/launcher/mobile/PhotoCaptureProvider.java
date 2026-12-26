package dev.orbit.launcher.mobile;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.util.UUID;

public final class PhotoCaptureProvider extends ContentProvider {
    private static final String AUTHORITY = "dev.orbit.launcher.mobile.capture";

    static Uri create(Context context) throws IOException {
        var folder = new File(context.getCacheDir(), "camera");
        if (!folder.isDirectory() && !folder.mkdirs()) throw new IOException("Не удалось открыть папку камеры.");
        File[] oldFiles = folder.listFiles();
        if (oldFiles != null) {
            for (File old : oldFiles) {
                if (old.getName().matches("[0-9a-f-]{36}\\.jpg") && System.currentTimeMillis() - old.lastModified() > 900000)
                    old.delete();
            }
        }
        String id = UUID.randomUUID().toString();
        if (!new File(folder, id + ".jpg").createNewFile()) throw new IOException("Не удалось подготовить снимок.");
        return new Uri.Builder().scheme("content").authority(AUTHORITY).appendPath(id).build();
    }

    static void remove(Context context, Uri uri) {
        try { locate(context, uri).delete(); }
        catch (FileNotFoundException ignored) { }
    }

    private static File locate(Context context, Uri uri) throws FileNotFoundException {
        if (!"content".equals(uri.getScheme()) || !AUTHORITY.equals(uri.getAuthority()) ||
                uri.getPathSegments().size() != 1) throw new FileNotFoundException();
        String id = uri.getLastPathSegment();
        if (id == null || !id.matches("[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}")) throw new FileNotFoundException();
        var file = new File(new File(context.getCacheDir(), "camera"), id + ".jpg");
        if (!file.isFile()) throw new FileNotFoundException();
        return file;
    }

    @Override public boolean onCreate() { return true; }

    @Override public String getType(Uri uri) { return "image/jpeg"; }

    @Override public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        File file = locate(getContext(), uri);
        int flags;
        switch (mode) {
            case "r": flags = ParcelFileDescriptor.MODE_READ_ONLY; break;
            case "w": case "wt": flags = ParcelFileDescriptor.MODE_WRITE_ONLY | ParcelFileDescriptor.MODE_TRUNCATE; break;
            case "rw": flags = ParcelFileDescriptor.MODE_READ_WRITE; break;
            case "rwt": flags = ParcelFileDescriptor.MODE_READ_WRITE | ParcelFileDescriptor.MODE_TRUNCATE; break;
            default: throw new FileNotFoundException();
        }
        return ParcelFileDescriptor.open(file, flags);
    }

    @Override public Cursor query(Uri uri, String[] projection, String selection, String[] args, String order) {
        String[] columns = projection != null ? projection : new String[] { OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE };
        var cursor = new MatrixCursor(columns);
        try {
            File file = locate(getContext(), uri);
            Object[] row = new Object[columns.length];
            for (int i = 0; i < columns.length; i++) {
                if (OpenableColumns.DISPLAY_NAME.equals(columns[i])) row[i] = "Orbit.jpg";
                else if (OpenableColumns.SIZE.equals(columns[i])) row[i] = file.length();
            }
            cursor.addRow(row);
        } catch (FileNotFoundException ignored) { }
        return cursor;
    }

    @Override public Uri insert(Uri uri, ContentValues values) { throw new UnsupportedOperationException(); }
    @Override public int update(Uri uri, ContentValues values, String selection, String[] args) { throw new UnsupportedOperationException(); }
    @Override public int delete(Uri uri, String selection, String[] args) { throw new UnsupportedOperationException(); }
}
