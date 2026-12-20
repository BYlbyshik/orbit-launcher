# Local HTML widgets

Create one UTF-8 `.html` file with your markup, inline CSS, and inline JavaScript. In Orbit, open **Add → Widget library → HTML widget** and choose the file. The widget menu can rename it, replace it, resize it, or copy it to the desktop.

Use CSS for layout and animation. A mini-game can use a canvas, pointer events, keyboard events, and browser timers. Keep the page responsive so it works in a small card and in a resized desktop widget. The file can include images or fonts as data URLs.

Orbit imports a local copy. To update the card, use **Replace HTML**. The limit is 512 KiB per file. The renderer uses Microsoft Edge WebView2 Runtime. It runs each page in a sandboxed frame with inline scripts enabled and blocks external requests, navigation, downloads, host access, and browser permissions. Widget descriptions and settings stay on the PC.
