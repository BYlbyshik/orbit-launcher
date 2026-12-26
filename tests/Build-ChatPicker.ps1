# Disposable API 34 emulators without DocumentsUI only. Install manually with adb install -t.
# This script builds the fixture only. It never contacts a device.
# -Transport uses a 17 MiB + 257 byte pipe. In its private fixture files
# directory, marker files unknown-size, deny-save and regular-output exercise
# unknown stream lengths, picker cancellation and rollback on a seekable target.
# In the picker's own external files directory, qr.png overrides the gallery
# fixture until removed. export-status.txt records only the binary test verdict.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [string]$Sdk = $env:ANDROID_SDK_ROOT,
    [switch]$Transport
)

$ErrorActionPreference = 'Stop'
if (!$Sdk) { $Sdk = $env:ANDROID_HOME }
if (!$Sdk) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$androidJar = Join-Path $Sdk 'platforms/android-34/android.jar'
$tools = Get-ChildItem (Join-Path $Sdk 'build-tools') -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$key = Join-Path $HOME '.android/debug.keystore'
if (!$tools -or !(Test-Path $androidJar) -or !(Test-Path $key)) { throw 'Android SDK 34, Build Tools and a debug keystore are required.' }
$apk = [IO.Path]::GetFullPath($Output)
if ([IO.Path]::GetExtension($apk) -ne '.apk' -or (Test-Path -LiteralPath $apk)) { throw 'Specify a new test APK path.' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('orbit-picker-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path "$work/classes","$work/check","$work/dex",([IO.Path]::GetDirectoryName($apk)) | Out-Null
function Invoke-PickerTool([string]$Program, [string[]]$ToolArgs) {
    & $Program @ToolArgs
    if ($LASTEXITCODE) { throw "$Program exited with code $LASTEXITCODE." }
}

@'
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="dev.orbit.test.chatpicker">
    <application android:label="Orbit synthetic fixture" android:allowBackup="false" android:testOnly="true">
        <activity android:name=".Picker" android:exported="true" android:theme="@android:style/Theme.NoDisplay">
            <intent-filter>
                <action android:name="android.intent.action.OPEN_DOCUMENT"/>
                <category android:name="android.intent.category.DEFAULT"/>
                <category android:name="android.intent.category.OPENABLE"/>
                <data android:mimeType="application/octet-stream"/>
                <data android:mimeType="image/*"/>
                <data android:mimeType="audio/*"/>
            </intent-filter>
            <intent-filter>
                <action android:name="android.intent.action.CREATE_DOCUMENT"/>
                <category android:name="android.intent.category.DEFAULT"/>
                <category android:name="android.intent.category.OPENABLE"/>
                <data android:mimeType="application/octet-stream"/>
            </intent-filter>
        </activity>
        <provider android:name=".Picker$Source" android:authorities="dev.orbit.test.chatpicker"
                  android:exported="false" android:grantUriPermissions="true"/>
    </application>
</manifest>
'@ | Set-Content -LiteralPath "$work/AndroidManifest.xml" -Encoding ASCII

@'
package dev.orbit.test.chatpicker;
import java.io.*;
import java.nio.*;
import static java.nio.charset.StandardCharsets.US_ASCII;

final class Payload {
    static final boolean LARGE = /*TRANSPORT*/false;
    static final int SIZE = LARGE ? 17 * 1024 * 1024 + 257 : 8 * 1024 * 1024;
    static final String HASH = LARGE
            ? "ec14aecef5f9700ff6f311645482b24b82b14bb8d92f10ebf95ffafbe2de5bea"
            : "b04913bce07c1cb1665d33808f99711da3875a97df4baa6366d7102d03224790";

    static String hex(byte[] digest) {
        var hash = new StringBuilder();
        for (byte b : digest) hash.append(String.format(java.util.Locale.ROOT, "%02x", b));
        return hash.toString();
    }

    // Three seconds of silent mono PCM at 16 kHz, 16 bits per sample.
    static byte[] silence() {
        int rate = 16000, bytes = rate * 3 * 2;
        var wave = ByteBuffer.allocate(44 + bytes).order(ByteOrder.LITTLE_ENDIAN);
        wave.put("RIFF".getBytes(US_ASCII)).putInt(bytes + 36).put("WAVEfmt ".getBytes(US_ASCII));
        wave.putInt(16).putShort((short)1).putShort((short)1).putInt(rate).putInt(rate * 2);
        wave.putShort((short)2).putShort((short)16).put("data".getBytes(US_ASCII)).putInt(bytes);
        return wave.array();
    }

    static void send(OutputStream stream) throws IOException {
        byte[] chunk = new byte[32768];
        for (int start = 0; start < SIZE; start += chunk.length) {
            for (int j = 0; j < chunk.length; j++) {
                int i = start + j;
                chunk[j] = (byte)((i * 31 + (i >> 8) * 11 + (i >> 16) * 7) & 255);
            }
            stream.write(chunk, 0, Math.min(chunk.length, SIZE - start));
        }
    }
}
'@ | Set-Content -LiteralPath "$work/Payload.java" -Encoding ASCII

@'
package dev.orbit.test.chatpicker;
import android.app.Activity;
import android.content.*;
import android.database.*;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.net.Uri;
import android.os.*;
import android.provider.OpenableColumns;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;

public final class Picker extends Activity {
    private static final String CLIENT = "dev.orbit.launcher.mobile.preview";
    private static final String NAME = "OrbitTest.bin";
    private static final String MIME = "application/octet-stream";
    private static final String BASE = "content://dev.orbit.test.chatpicker/";
    private static final Uri ITEM = Uri.parse(BASE + NAME);
    private static final Uri PHOTO = Uri.parse(BASE + "OrbitTest.jpg");
    private static final Uri AUDIO = Uri.parse(BASE + "OrbitTest.wav");
    private static final Uri QR = Uri.parse(BASE + "qr.png");
    private static final Uri EXPORT = Uri.parse(BASE + "export/" + NAME);

    private static boolean fixture(Context context, String flag) {
        File folder = context.getExternalFilesDir(null);
        return Payload.LARGE && folder != null && new File(folder, flag).isFile();
    }

    private static String type(Uri uri) {
        if (ITEM.equals(uri) || EXPORT.equals(uri)) return MIME;
        if (PHOTO.equals(uri)) return "image/jpeg";
        if (AUDIO.equals(uri)) return "audio/wav";
        if (QR.equals(uri)) return "image/png";
        return null;
    }

    private static File qr(Context owner) {
        File root = owner.getExternalFilesDir(null);
        if (root == null) return null;
        File file = new File(root, "qr.png");
        return file.isFile() && file.length() > 0 && file.length() <= 16 * 1024 * 1024 ? file : null;
    }

    private static boolean report(Context owner, String status) {
        File root = owner.getExternalFilesDir(null);
        if (root == null) return false;
        try (var stream = new FileOutputStream(new File(root, "export-status.txt"))) {
            stream.write((status + "\n").getBytes(StandardCharsets.US_ASCII));
            return true;
        } catch (IOException error) { return false; }
    }

    private static final class Photo {
        static final byte[] JPEG = draw();
        private static byte[] draw() {
            Bitmap bitmap = Bitmap.createBitmap(640, 360, Bitmap.Config.ARGB_8888);
            try {
                var canvas = new Canvas(bitmap);
                var paint = new Paint(Paint.ANTI_ALIAS_FLAG);
                canvas.drawColor(0xFF00AAB5);
                paint.setColor(0xFFFF543F);
                canvas.drawRect(320, 0, 640, 360, paint);
                paint.setColor(0xFF10204A);
                canvas.drawCircle(320, 180, 130, paint);
                paint.setColor(0xFFFFFFFF);
                paint.setStyle(Paint.Style.STROKE);
                paint.setStrokeWidth(18);
                canvas.drawCircle(320, 180, 86, paint);
                paint.setStyle(Paint.Style.FILL);
                paint.setColor(0xFFFFD341);
                canvas.drawCircle(381, 119, 26, paint);
                var bytes = new ByteArrayOutputStream();
                if (!bitmap.compress(Bitmap.CompressFormat.JPEG, 94, bytes)) throw new IllegalStateException();
                return bytes.toByteArray();
            } finally { bitmap.recycle(); }
        }
    }

    private static final class Audio { static final byte[] WAV = Payload.silence(); }

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        Intent request = getIntent();
        if (CLIENT.equals(getCallingPackage()) && request.hasCategory(Intent.CATEGORY_OPENABLE)) {
            String mime = request.getType();
            if (Intent.ACTION_OPEN_DOCUMENT.equals(request.getAction())) {
                Uri item = null;
                if ("*/*".equals(mime) || MIME.equals(mime)) item = ITEM;
                else if ("image/*".equals(mime)) item = qr(this) == null ? PHOTO : QR;
                else if ("audio/*".equals(mime)) item = AUDIO;
                if (item != null) setResult(RESULT_OK, new Intent().setDataAndType(item, type(item))
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION));
            } else if (Intent.ACTION_CREATE_DOCUMENT.equals(request.getAction()) && MIME.equals(mime)
                    && !fixture(this, "deny-save") && NAME.equals(request.getStringExtra(Intent.EXTRA_TITLE)) && report(this, "PENDING")) {
                setResult(RESULT_OK, new Intent().setDataAndType(EXPORT, MIME)
                        .addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION));
            }
        }
        finish();
    }

    public static final class Source extends ContentProvider {
        @Override public boolean onCreate() { return true; }
        @Override public String getType(Uri uri) { return type(uri); }

        private void check(Uri uri) {
            if (type(uri) == null || !CLIENT.equals(getCallingPackage())) throw new SecurityException();
        }

        @Override public Cursor query(Uri uri, String[] projection, String selection, String[] args, String order) {
            check(uri);
            String[] columns = projection != null ? projection :
                    new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE};
            MatrixCursor cursor = new MatrixCursor(columns, 1);
            MatrixCursor.RowBuilder row = cursor.newRow();
            File source = QR.equals(uri) ? qr(getContext()) : null;
            long size = ITEM.equals(uri) ? Payload.SIZE : PHOTO.equals(uri) ? Photo.JPEG.length :
                    AUDIO.equals(uri) ? Audio.WAV.length : source != null ? source.length() : 0;
            for (String column : columns) {
                if (OpenableColumns.DISPLAY_NAME.equals(column)) row.add(uri.getLastPathSegment());
                else if (OpenableColumns.SIZE.equals(column)) row.add(ITEM.equals(uri) && fixture(getContext(), "unknown-size") ? null : Long.valueOf(size));
                else row.add(null);
            }
            return cursor;
        }

        @Override public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
            check(uri);
            if (EXPORT.equals(uri)) {
                if (!"wt".equals(mode) && !"w".equals(mode)) throw new FileNotFoundException();
                if (fixture(getContext(), "regular-output")) {
                    File folder = getContext().getExternalFilesDir(null);
                    if (folder == null) throw new FileNotFoundException();
                    return ParcelFileDescriptor.open(new File(folder, "synthetic-output.bin"),
                            ParcelFileDescriptor.MODE_CREATE | ParcelFileDescriptor.MODE_WRITE_ONLY |
                            ParcelFileDescriptor.MODE_TRUNCATE);
                }
                return receive();
            }
            if (!"r".equals(mode)) throw new FileNotFoundException();
            if (QR.equals(uri)) {
                File file = qr(getContext());
                if (file == null) throw new FileNotFoundException();
                return ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY);
            }
            return openPipeHelper(uri, type(uri), null, null, (output, item, mime, options, args) -> {
                try (var stream = new ParcelFileDescriptor.AutoCloseOutputStream(output)) {
                    if (PHOTO.equals(item)) stream.write(Photo.JPEG);
                    else if (AUDIO.equals(item)) stream.write(Audio.WAV);
                    else Payload.send(stream);
                } catch (IOException ignored) { /* Reader cancelled. */ }
            });
        }

        private ParcelFileDescriptor receive() throws FileNotFoundException {
            final ParcelFileDescriptor[] pipe;
            try { pipe = ParcelFileDescriptor.createPipe(); }
            catch (IOException error) { throw new FileNotFoundException(); }
            // Verify in a stream; never store the received data or expose it for reading.
            new Thread(() -> {
                String verdict = "FAILED";
                try (var input = new ParcelFileDescriptor.AutoCloseInputStream(pipe[0])) {
                    var digest = MessageDigest.getInstance("SHA-256");
                    byte[] buffer = new byte[32768];
                    int count, total = 0;
                    while ((count = input.read(buffer)) != -1) {
                        total += count;
                        if (total > Payload.SIZE) throw new IOException("Excess data");
                        digest.update(buffer, 0, count);
                    }
                    if (total == Payload.SIZE && Payload.HASH.equals(Payload.hex(digest.digest())))
                        verdict = "OK " + total + " " + Payload.HASH;
                } catch (Exception ignored) { /* Failed or cancelled export. */ }
                report(getContext(), verdict);
            }, "orbit-export-check").start();
            return pipe[1];
        }

        @Override public Uri insert(Uri uri, ContentValues values) { throw new UnsupportedOperationException(); }
        @Override public int delete(Uri uri, String where, String[] args) { throw new UnsupportedOperationException(); }
        @Override public int update(Uri uri, ContentValues values, String where, String[] args) { throw new UnsupportedOperationException(); }
    }
}
'@ | Set-Content -LiteralPath "$work/Picker.java" -Encoding ASCII

@'
package dev.orbit.test.chatpicker;
import java.io.*;
import java.security.*;

final class Verify {
    public static void main(String[] args) throws Exception {
        var digest = MessageDigest.getInstance("SHA-256");
        try (var stream = new DigestOutputStream(OutputStream.nullOutputStream(), digest)) { Payload.send(stream); }
        var hash = Payload.hex(digest.digest());
        if (!Payload.HASH.equals(hash)) throw new AssertionError("Wrong binary fixture");
        System.out.println("OrbitTest.bin: " + Payload.SIZE + " bytes, SHA-256 " + hash);
        var wave = java.nio.ByteBuffer.wrap(Payload.silence()).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        if (wave.capacity() != 96044 || wave.getInt(24) != 16000 || wave.getInt(40) != 96000)
            throw new AssertionError("Wrong audio fixture");
        for (int i = 44; i < wave.capacity(); i++)
            if (wave.get(i) != 0) throw new AssertionError("Non-silent audio fixture");
    }
}
'@ | Set-Content -LiteralPath "$work/Verify.java" -Encoding ASCII

if ($Transport) {
    $payload = Join-Path $work 'Payload.java'
    [IO.File]::WriteAllText($payload, [IO.File]::ReadAllText($payload).Replace('/*TRANSPORT*/false', 'true'))
}
Invoke-PickerTool javac @('--release','11','-classpath',$androidJar,'-d',"$work/classes","$work/Payload.java","$work/Picker.java")
Invoke-PickerTool javac @('--release','11','-classpath',"$work/classes",'-d',"$work/check","$work/Verify.java")
Invoke-PickerTool java @('-classpath',"$work/check;$work/classes",'dev.orbit.test.chatpicker.Verify')
Invoke-PickerTool jar @('cf',"$work/classes.jar",'-C',"$work/classes",'.')
Invoke-PickerTool "$($tools.FullName)/d8.bat" @('--min-api','34','--lib',$androidJar,'--output',"$work/dex","$work/classes.jar")
Invoke-PickerTool "$($tools.FullName)/aapt2.exe" @('link','-I',$androidJar,'--manifest',"$work/AndroidManifest.xml",
    '--min-sdk-version','34','--target-sdk-version','34','--version-code','1','--version-name','test','-o',"$work/raw.apk")
Invoke-PickerTool jar @('uf',"$work/raw.apk",'-C',"$work/dex",'classes.dex')
Invoke-PickerTool "$($tools.FullName)/zipalign.exe" @('4',"$work/raw.apk","$work/aligned.apk")
Invoke-PickerTool "$($tools.FullName)/apksigner.bat" @('sign','--ks',$key,'--ks-key-alias','androiddebugkey',
    '--ks-pass','pass:android','--key-pass','pass:android','--v4-signing-enabled','false','--out',$apk,"$work/aligned.apk")
Invoke-PickerTool "$($tools.FullName)/apksigner.bat" @('verify','--verbose',$apk)
$permissions = Invoke-PickerTool "$($tools.FullName)/aapt2.exe" @('dump','permissions',$apk)
if ($permissions -match 'uses-permission') { throw 'Unexpected permission in test APK.' }
Write-Output $apk
