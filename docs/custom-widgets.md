# Build an Orbit widget

Orbit loads local widget folders from `%LOCALAPPDATA%\OrbitLauncher\Widgets`. You can open this folder from **Add → Widget library → Widget folder**. Each folder contains one `manifest.json`. To add a widget, reopen the library or click **Refresh**, then select its card.

## Example

Create a folder named `focus-timer` and save this UTF-8 file as `manifest.json`.

```json
{
  "schemaVersion": 1,
  "title": "Focus timer",
  "description": "Time remaining in your focus session",
  "columns": 2,
  "rows": 1,
  "text": "Ready for the next focus session",
  "value": "25:00",
  "progress": 0,
  "accent": "#B8F4D6"
}
```

| Field | Effect |
| --- | --- |
| `schemaVersion` | Required. Use the integer `1`. |
| `title` | Required. Display title, up to 48 characters. |
| `description` | Searchable library description, up to 180 characters. |
| `columns`, `rows` | Default footprint, from 1 to 3 cells on either axis. |
| `text`, `value` | Optional body and large value. Orbit displays up to 600 and 80 characters respectively. |
| `progress` | Optional progress meter from 0 to 1. |
| `accent` | Optional six-digit RGB color. |
| `link`, `linkLabel` | Optional HTTP or HTTPS link and the button label. The link opens on click. |

## Live data

An optional `state.json` in the same folder can provide `text`, `value`, `progress`, or `accent`. Omit a key to use its manifest default. Orbit reads the files about every two seconds while the widget is visible. Files may be up to 32 KiB each. Replace the state file atomically if your producer runs continuously.

```json
{"text":"Focus session in progress","value":"16:42","progress":0.33}
```

For example, any PowerShell script or desktop app can produce the state file. Here is a complete one-shot writer for the folder above.

```powershell
$widget = Join-Path $env:LOCALAPPDATA 'OrbitLauncher\Widgets\focus-timer'
$state = @{ text = 'Focus session in progress'; value = '16:42'; progress = 0.33 }
$temporary = Join-Path $widget ([Guid]::NewGuid().ToString('N') + '.tmp')
$target = Join-Path $widget 'state.json'
[IO.File]::WriteAllText($temporary, ($state | ConvertTo-Json -Compress))
if ([IO.File]::Exists($target)) { [IO.File]::Replace($temporary, $target, $null) }
else { [IO.File]::Move($temporary, $target) }
```

Folder names can have up to 63 lowercase letters, digits, or hyphens and must start with a letter or digit. Each widget runs as a declarative card. Its files have no script execution, browser context, or network permissions in Orbit. For a built-in widget implemented in C#, see [the library registrations](../WidgetLibrary.cs) and [the widget renderers](../MenuCustomization.cs).
