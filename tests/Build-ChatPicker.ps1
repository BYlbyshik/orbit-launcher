# Disposable API 34 emulators without DocumentsUI only. Install manually with adb install -t.
# This script builds the fixture only. It never contacts a device.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [string]$Sdk = $env:ANDROID_SDK_ROOT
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

final class Payload {
    static final int SIZE = 8 * 1024 * 1024;
    static void send(OutputStream stream) throws IOException {
        byte[] chunk = new byte[32768];
        for (int start = 0; start < SIZE; start += chunk.length) {
            for (int j = 0; j < chunk.length; j++) {
                int i = start + j;
                chunk[j] = (byte)((i * 31 + (i >> 8) * 11 + (i >> 16) * 7) & 255);
            }
            stream.write(chunk);
        }
    }
}
'@ | Set-Content -LiteralPath "$work/Payload.java" -Encoding ASCII

@'
package dev.orbit.test.chatpicker;
import android.app.Activity;
import android.content.*;
import android.database.*;
import android.net.Uri;
import android.os.*;
import android.provider.OpenableColumns;
import java.io.*;

public final class Picker extends Activity {
    private static final String CLIENT = "dev.orbit.launcher.mobile.preview";
    private static final String NAME = "OrbitTest.bin";
    private static final String MIME = "application/octet-stream";
    private static final Uri ITEM = Uri.parse("content://dev.orbit.test.chatpicker/" + NAME);

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        Intent request = getIntent();
        if (CLIENT.equals(getCallingPackage()) && Intent.ACTION_OPEN_DOCUMENT.equals(request.getAction())
                && request.hasCategory(Intent.CATEGORY_OPENABLE)
                && ("*/*".equals(request.getType()) || MIME.equals(request.getType()))) {
            setResult(RESULT_OK, new Intent().setDataAndType(ITEM, MIME)
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION));
        }
        finish();
    }

    public static final class Source extends ContentProvider {
        @Override public boolean onCreate() { return true; }
        @Override public String getType(Uri uri) { return ITEM.equals(uri) ? MIME : null; }

        private void check(Uri uri) {
            if (!ITEM.equals(uri) || !CLIENT.equals(getCallingPackage())) throw new SecurityException();
        }

        @Override public Cursor query(Uri uri, String[] projection, String selection, String[] args, String order) {
            check(uri);
            String[] columns = projection != null ? projection :
                    new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE};
            MatrixCursor cursor = new MatrixCursor(columns, 1);
            MatrixCursor.RowBuilder row = cursor.newRow();
            for (String column : columns) {
                if (OpenableColumns.DISPLAY_NAME.equals(column)) row.add(NAME);
                else if (OpenableColumns.SIZE.equals(column)) row.add(Payload.SIZE);
                else row.add(null);
            }
            return cursor;
        }

        @Override public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
            check(uri);
            if (!"r".equals(mode)) throw new FileNotFoundException();
            return openPipeHelper(uri, MIME, null, null, (output, item, mime, options, args) -> {
                try (var stream = new ParcelFileDescriptor.AutoCloseOutputStream(output)) {
                    Payload.send(stream);
                } catch (IOException ignored) { /* Reader cancelled. */ }
            });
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
        var stream = new ByteArrayOutputStream();
        Payload.send(stream);
        var digest = MessageDigest.getInstance("SHA-256").digest(stream.toByteArray());
        var hash = new StringBuilder();
        for (byte b : digest) hash.append(String.format("%02x", b));
        if (stream.size() != 8388608 ||
            !hash.toString().equals("b04913bce07c1cb1665d33808f99711da3875a97df4baa6366d7102d03224790"))
            throw new AssertionError("Wrong binary fixture");
        System.out.println("OrbitTest.bin: " + stream.size() + " bytes, SHA-256 " + hash);
    }
}
'@ | Set-Content -LiteralPath "$work/Verify.java" -Encoding ASCII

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
