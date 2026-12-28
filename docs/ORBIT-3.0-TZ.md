# Orbit 3.0

## Goal

Orbit 3.0 brings calls, phone controls and a full-screen gaming environment together. The main app remains a lightweight background utility. Calls, Game Mode and the phone assistant all use the same PC settings and actions.

## Phase 1. Calls, chats and the island

- Redesign one-to-one and group calls around participants, the active speaker and microphone status. Let listeners adjust each person's volume locally and use a limiter to soften sudden peaks.
- Show the shared screen in a framed window covering about 85% of the work area. Only viewers who open the stream hear the selected source. Stop sending the stream to anyone who hides it. Keep the call alive when users change sources, resize the window or stop watching.
- Show accepted photos inline. Play voice messages and music attachments directly from the message.
- Add **Delete for me** to the message menu on PC and phone. In assistant mode, the phone edits the PC history. In standalone mode, it edits its own. Recipients keep delivered copies. Deleting a pending message stops retries.
- Enlarge the default chat window. Show the conversation list beside the thread on wide screens. On narrow screens show one pane and provide a way back to the list. Keep search, quick calling and the composer accessible.
- Support Ctrl+V for text, files from Explorer, pictures and screenshots. Let senders review attachments, add a caption or remove them from a draft. Keep recipient approval for files. Process and transfer files without interrupting chats or calls.
- Let users record, preview, send or discard a voice message. Recipients start playback manually. Release the microphone after recording and limit temporary storage and cache usage.
- Remove the chat icon beside the dock handle. Put Chats beside Windows, Sleep and Shut down in the main menu footer and add an entry on the island.
- Show favorite conversations, presence and unread messages in menu and desktop widgets. The call widget opens the active call, toggles the microphone and ends the call. The island provides favorite contacts, quick calling, answer and decline controls. With call priority enabled, the active call temporarily replaces music. Restore the player when the call ends.

Test two clients and a group of at least three. Cover voice, cameras, screen sharing, reconnection, attachments, voice messages, menu actions and island controls. Measure idle resource use with all windows closed, file transfers during calls and responsiveness alongside a full-screen game.

## Phase 2. Phone pairing and Orbit Mobile

### Assistant

- Require explicit approval on the PC. Orbit for Windows lists paired devices and provides panel settings, launch and media permissions, disconnect and revoke controls.
- In portrait mode, show a compact control panel. In landscape, fill the screen with large square shortcuts for apps, games and modpacks. Support one-tap launch, resizing and reordering. Optional widgets can span several cells. Save both layouts on the PC.
- In the PC settings, preview both orientations with actual tile sizes, icons and sample readings. Refresh the preview when users add, move or resize tiles. Respect the system's reduced motion preference.
- The panel can show PC CPU, GPU, memory, disk and network readings, AURA and call status. Keep common controls within thumb reach. Switch layouts on rotation without reconnecting.
- The PC owns the conversation and call. The phone reads and sends messages, takes photos, controls the call and forwards its microphone, camera or screen to the PC. The PC distributes media to participants and sends incoming audio and video back to the phone. Obtain capture consent on the device doing the capturing.

### Standalone client

- Give each installation a persistent ID, its own contacts and history. No cloud account is required.
- Connect directly to phones and PCs on the LAN. Support one-to-one and group chats, photos, voice messages, audio and video calls, screen sharing and viewing without an intermediary PC.
- Assistant mode uses permissions granted by the chosen PC. Standalone mode uses the phone's own contacts.
- With separate permission from the PC, let the phone control the active Windows player. Audio plays on the computer.
- Let users adjust wallpaper, transparency, colors and interface scale on the phone or in a large PC preview. The phone can follow the PC or use its own appearance. Make tiles draggable in both portrait and landscape previews.

Test rotation during an assistant session, one-tap app launch, access revocation and two-way calls through the PC. Test standalone phone-to-PC and phone-to-phone sessions separately.

## Phase 3. Full-screen Game Mode for PC

- Provide an optional console interface over the desktop. Support mouse, keyboard and controller input for main actions. An exit button and a dedicated hotkey restore the desktop. Recover state after a failure or restart.
- Include a large card for the selected game, a library and resizable widgets. Read the installed Steam library. Launch Steam games, regular programs, ImLauncher modpacks and their linked servers. Include AURA playback, queue and audio controls.
- Graphite, Aurora and Sunset define panel colors, charts and selection highlights. Let users customize highlights, sizes and layout. Let them edit the Minimal, Balanced and Detailed monitoring presets and save one per game. Allow more space between cards on the home screen.
- Provide chat, the voice overlay and call controls on the island and phone. Expand full panels on request. Reduce or stop polling and rendering hidden widgets and panels.
- Use the game profile to define reversible changes to background activity. Keep system services, security tools and user communications working.

Test a complete session from entering Game Mode through launching a game or app, chatting or calling, then exiting. Check Steam and ImLauncher, crash recovery, access to the exit controls, settings persistence and frame times under comparable loads.

### Windows Preview 1

Open Game Mode from the Orbit panel, system tray or standalone build. The library lists installed Steam games, Windows apps, ImLauncher modpacks and linked servers. Launching an item minimizes Orbit. Use **Exit to Windows**, **Esc** or the shortcut in the footer to leave. Navigate with the arrow keys and Enter, or the D-pad, left stick, A and B on an XInput controller.

Orbit saves the Graphite, Aurora and Sunset themes and monitoring presets. Polling for metrics and controller input stops on minimize or focus loss. The standalone build uses `%LOCALAPPDATA%\OrbitGamePreview`. Build it with `./Build-Network-Preview.ps1 -Game`.

Tests covered full-screen bounds on the current monitor, search, theme and preset persistence, a test Windows app, the ImLauncher join command and exiting. A physical controller, an installed Steam game and in-game measurements still need testing.

### Windows Preview 2

With AURA installed or an active player session available, Game Mode shows cover art, the current track and playback position. Open the queue beside the selected game to see previous and upcoming tracks. On a controller, X toggles playback, LB and RB change tracks, Y opens the queue and B returns to the library. While playing, the open queue visualizes AURA data and respects system animation settings. Player polling stops when the game window closes, minimizes or loses focus.

An isolated session verified metadata, cover art and queue reads, plus pause, play, skip and favorite commands on AURA's local channel. The test did not play audio.

### Windows Preview 3

Open **Metrics** to edit monitoring in Game Mode. In each preset, add or remove CPU, GPU, RAM, disk and network readings, reorder cards and choose the source, display style and width. Apply a preset by default or assign it to a Steam game, ImLauncher modpack or server. Card settings follow the preset wherever it is used.

Background history enables charts. Set polling frequency and history length per preset. Turning history off switches charts to bars until history is enabled again. While minimized, only enabled charts collect samples. Leaving Game Mode stops all Game Mode polling.

An isolated Windows session verified per-game preset persistence, reordering, width changes, adding and removing metrics, source selection and cancellation. RAM history had no gaps during the test interval. The CPU bar did not poll in the background. Tests also covered minimizing on Windows app launch, joining an ImLauncher server and exiting by hotkey. Layouts were reviewed at 1600×900 and 960×600. Performance in an actual game remains unmeasured.

### Windows Preview 4

**Chats** opens contacts, groups and the call panel. Contacts show local names, unread messages and connection status. Search, start a call or open the full conversation. The header shows incoming calls with answer and decline controls. During a call, mute or unmute, open the call window or hang up.

In Game Mode press **Ctrl+T** or the XInput **View** button. From a running game use the global shortcut shown in the footer, usually **Ctrl+Alt+F10**. **Esc** or **B** closes the current panel first. Game Mode checks presence only while the panel is open and active.

On short screens the panel takes the center area. The player and metrics rows make room for contacts and player polling pauses. Charts with background history keep sampling.

Two Windows test clients exchanged a message and bidirectional call signals over local connections. Tests covered declining an incoming call, routing answer and microphone commands, opening the selected chat, stopping presence checks when closing the panel and layouts at 1600×900 and 960×600. Voice streaming and a physical controller still need testing.

### Windows Preview 5

**Appearance** opens Game Mode settings with a preview. Showcase enlarges the cover, Library gives the list more room and TV shows a large horizontal carousel. On small screens the editor takes the center area. Navigate the TV carousel with arrow keys, the D-pad or mouse wheel.

Choose from three themes, use the theme or current cover as the accent source, or enter a custom HEX color. Adjust brightness, scale, edge padding and animations. **Cancel** and **Esc** restore the saved appearance. Animations respect Windows preferences. A static gradient provides background lighting, with a short transition when changing themes or covers.

Windows tests covered carousel navigation, reopening saved settings in a new window, canceling previews, validating HEX colors, disabling lighting and sampling cover colors. The carousel was reviewed at 1600×900 and the editor at 960×600. Testing on a physical TV with a controller is pending.


### Windows Preview 6

**Profile** beside Launch opens settings for a game, app or modpack. Save to apply changes or discard the draft with **Esc** or **B**. Steam games and ImLauncher modpacks default to quiet background operation and returning to Orbit. Regular apps start with all three options off.

- **Quiet background** hides the dock, desktop widgets and island. It pauses window scans, Steam library refreshes, automatic updates and player polling by desktop widgets. It also works while a windowed game has focus. Windows full-screen handling remains independent. Windows services, playback and calls continue.
- **Pause charts** temporarily suspends chart history. By default, continuous monitoring stays on if the metrics preset enables it. Collection resumes when you switch away from the game.
- **Return to Orbit** reopens the console when a recognized game exits, provided the game was recently active and the desktop now has focus. Orbit leaves other foreground apps alone.

Orbit identifies Steam games by the folder in the local installation manifest, ImLauncher games by the relationship between the Java window and launcher process, and Windows apps by executable or app ID. Tracking ends if no window matches within two minutes. Starting a separate ImLauncher server leaves the current game in place.

**Ctrl+Alt+F9** switches between the console and the recognized game window. If that shortcut is taken, Orbit tries **Ctrl+Alt+Shift+F9**. The footer shows the registered combination. A running game's card offers **Resume**. Use **Back to game** in another category or **Menu** on a controller in the console. Opening an ordinary app with no active profile options preserves the return path to the running game.

On short screens, TV layout fits the heading and buttons on one line. Layouts were checked at 800×560, 960×600, 1280×720 and 1600×900. An isolated session verified saving and canceling profiles, pausing and resuming memory sampling, returning without relaunching and opening and closing the console by hotkey. `tests/Check-GameConsole.ps1` uses a dedicated Windows test window to simulate focus changes, late detection, process and parent checks, timer suspension, exit and timeout. It never starts the user's games.

The standalone EXE uses the `OrbitGamePreview` profile and leaves the installed Orbit dock and widgets alone. The integrated version still needs in-game frame time measurements and tests for unexpected exits, focus recovery after third-party launches and physical controller navigation.

### Windows Preview 7

The bottom bar has a separate AURA volume control. The speaker button toggles mute and remembers the level. The mouse wheel and arrow keys change volume by two points. The queue shows track status and a favorite button beside the cover. Seek with the timeline below it. Arrow keys or the D-pad move the selected timeline by five seconds. Tracks with unknown duration have no timeline.

On short screens the queue temporarily replaces the metrics row. Hidden cards update only as required by background history. Below 860 UI units the queue spans the window. Return to the game with Close, Library, Esc or B.

Orbit matches the AURA output session by executable path, process start time and audio session ID. The slider appears only for a matching session. Windows master volume, game audio and call volume remain independent. Polling stops when Game Mode hides or loses focus. Orbit combines rapid slider changes, cancels pending commands for the previous track after a track change or player restart, and retries failed cover requests.

`./tests/Check-GameConsole.ps1` tests late artwork, track changes during seeking, invalid positions and stale sessions in a temporary folder. `-Audio` checks volume and mute on a dedicated silent Windows process, then restores its original level. `-InspectAura` only checks for an AURA session. It preserves playback and keeps track names private.

Windows detected a running AURA session. The test console covered player commands, rapid volume changes, delayed mixer responses, session changes, polling suspension and layouts at 1600×900, 960×600 and 800×560. Tests with actual audio still need to cover seeking and volume in a game, output device changes and a physical controller.

### Windows Preview 8

**Phone** or Ctrl+P opens Orbit Mobile settings in the console. The remote initially shows landscape layout. Change orientation, layout, size, appearance and allowed apps. **Add to remote** adds the selected Steam game or app to both orientations while preserving existing positions, sizes and widgets. Esc or B goes back. On small screens the button shows only a phone icon.

To pair, choose **Enable and pair**, scan the QR code in Orbit Mobile, compare all six digits and select permissions. Adding a tile grants no launch permission. Network and launch permissions are separate. All phones paired with this profile share its allowed apps. A phone command for a tracked game returns to it. The separate console uses `OrbitGamePreview` and requires its own pairing. Only one Orbit instance can accept connections on the same address and port.

When a temporary process closes soon after launch, Orbit briefly waits for the main window and blocks duplicate launches. The delay does not apply when a regular app or long-running game exits. Chat in the test console uses an available port to avoid conflicts with the stable release.

The main app saves the Windows taskbar shape before entering compact mode. Restoration verifies the window, owner and shape applied by Orbit. An older instance skips a replaced window or one restyled by another program. During games, hidden desktop widgets poll only when the next chart sample is due. With no eligible charts the timer stops. The standalone game EXE leaves the Windows taskbar and installed Orbit widgets untouched.

Tests covered windows in two Windows processes, switching from splash to main window, duplicate launches, saving both layouts, opening the phone panel repeatedly and rendering at 1600×900, 960×600 and 800×560. A background RAM chart at three-second intervals recorded two samples in two timer ticks. A hidden CPU bar stayed idle. A hidden stand-in window tested normal exit, owner termination without cleanup, an initially unclipped window, external shape changes, window replacement and loss of the recovery process. The real taskbar remained unchanged.

`tests/Check-GameConsole.ps1` also connects a test client to the production Orbit Mobile handler over TLS on one PC. It checks matching codes, rejection before approval, device status, both layouts, launch denial and approval, repeated commands, game resumption and revocation. This test substitutes counters for launch and resume. The UI scenario launches a separate Windows process. Tests with a physical phone on the same network, a controller and a running game remain pending.

### Windows Game Mode Preview 9 and Android Preview 34

Remote tiles show **Launching…** during handoff, **Resume** when Orbit finds the window and the normal launch action after it closes. The remote temporarily disables launch when disconnected and refreshes state on reconnect. Each orientation has a separate layout.

Status depends on the published shortcut and its launch permission. Changes travel over the existing panel subscription without images or file paths. A stale **Resume** command cannot restart a game that has already exited.

`tests/Check-GameMobile.ps1` pairs an Android 14 emulator with a Windows test instance over a local address. It checks six-digit verification, portrait launch, landscape resume to the same window, connection loss, automatic recovery, permission changes, window closure and unpairing. The test app restores its window without taking focus. Testing over a running game, Wi-Fi and VPN requires a physical phone and gaming PC.

### Windows Game Mode Preview 10

**Appearance → Background and glass** offers four options. Matte keeps a solid background. Silk uses Orbit artwork and is the default for new profiles. Game softens the selected game's cover. Wallpaper loads a local copy of the Windows background. Orbit falls back to Silk when the image is unavailable. Windows High Contrast disables glass. The Quick Launch footer shows the current card action after a short hover delay or immediately for keyboard and controller selection.

Open **Quick Launch** with its button, **Ctrl+K** or the left stick **L3**. Steam games, apps and ImLauncher items share one grid. The home button sets it as the start screen. Stars on the showcase and cards toggle favorites. Running items offer **Resume**. Starting a modpack and joining a linked server remain separate actions.

In the grid, **A** opens a card, **X** toggles a favorite, **LB/RB** change sections and **Y** opens the keyboard. While typing, **LB/RB** switch languages, **X** deletes a character and **Menu** inserts a space. **B** closes the keyboard first, then returns to the showcase. Physical keyboard shortcuts include **Ctrl+F**, **Insert**, **PgUp/PgDn** and **Esc** inside the console.

Search runs in the background. Each query cancels the last. Orbit matches favorite keys against the current library and builds cards only for one page. The shared image cache holds up to 512 entries with a 32 MiB limit on decoded pixels. Windows may retain images they already display.

`tests/Check-GameConsole.ps1 -QuickScreens` uses a test profile, 1,504 entries and simulated controller buttons. It checks persistence, paging, Russian and English input, search cancellation, missing favorites, server commands and window resumption. Screenshots were reviewed at 1280×720 and 720×480. Loading 112 images totaling 63 MiB left 31.5 MiB cached. Physical controller and demanding-game frame time tests remain pending.

### Windows Game Mode Preview 11

**Appearance → Theme and layout** offers six styles. Ruby pairs black with red, Amethyst with violet and Obsidian with neutral gray. Glass supports separate panel opacity and background brightness. Matte hides those controls. **Reset layout** restores default layout, scale, lighting, padding, background and animations while keeping the current theme colors.

Under **Appearance → Palette** choose accent, background, panels, buttons, selection, outline, glow, text or captions. Use the picker or paste a color such as `#CA3349`. Cover art can also supply the accent. Orbit previews changes live and adjusts brightness for contrast. **Reset color** restores one element. **Restore theme colors** clears the current palette. **Save** records changes per theme. **Cancel** restores everything as it was before opening the editor.

Open the switcher with **Windows**, **Ctrl+Tab** or **R3**. Select with arrows or the D-pad, switch with **Enter / A**, page with **PgUp / PgDn**, the wheel or **LB / RB** and go back with **Esc / B**. The close button asks the app to close that specific window normally. Orbit never restarts an app that exits on its own. The list excludes apps hidden in Orbit and windows minimized to the tray.

Windows renders up to eight live thumbnails at a time. Titles and selection remain available when previews are unavailable. Orbit releases previews on page changes, focus loss and closing the switcher. It saves no window images to disk. Desktop mode gained the same three dark presets and **Dock → Window thumbnails**. The separate game EXE runs only the console.

PC acceptance testing includes opening multiple documents in one app, choosing a window, responding to the system save prompt when closing a document, returning from a game, checking scaling across two monitors and navigating with a physical controller. Isolated tests use a temporary window from another process, a test library and simulated button presses. Performance in a running game and the actual dock on multiple monitors need a separate test run.

### Windows Game Mode Preview 12 and Android Preview 35

In the **ImLauncher** library, choose a modpack to launch, a linked server to join or a server of your own to start. Press **Ctrl+P** to open **Phone** and select **Add to remote**. The tile appears in both layouts. Selecting it again does not create a duplicate. **Choose tiles** has filters for **Modpacks**, **Join** and **My servers**. Each orientation still has its own tile order and sizes.

Orbit binds each action to an object ID and type. Launching a modpack, joining a server and starting your own server remain distinct commands even when their names match. At request time, Orbit checks device permissions and the PC catalog. It tells the user if the server or modpack has been removed. **Resume** brings back the window of a game Orbit is already tracking. A tile on the remote cannot run arbitrary commands. The phone receives only the tile ID, with no system paths or launch arguments.

**Phone appearance** on the PC and **Appearance → Phone** on Android now offer three dark palettes, **Ruby**, **Amethyst** and **Obsidian**. They change the background, panels and accent while preserving the wallpaper, opacity, dimming and scale. You can adjust colors individually. To use the PC theme, select **From computer** on the paired phone.

Tests on an Android 14 emulator and a temporary Windows profile cover pairing, reconnecting, changing orientation, revoking permissions, sending three actions for items with identical names to a test process and rejecting a request after server removal. Hardware acceptance tests still need to cover launching a real modpack and joining a server from a physical phone, controller navigation and in-game measurements.

### Windows Desktop Preview 13

**Launching Orbit.** Open `Orbit-3.0-Desktop-Preview.13-x64.exe` to see the standard menu. Open the game library with **Games** in the bottom bar, the tray icon or **Ctrl+Alt+F9**. If the shortcut is taken, Orbit tries **Ctrl+Alt+Shift+F9**. Check the tray menu or Game Mode for the active shortcut. **Exit to Windows** closes the game library and keeps chats, the remote and the standard menu available. Optionally enable **Settings → Menu → Start in Games**. To quit completely, choose **Quit Orbit 3.0** in the tray.

**Compatibility.** Version 3.0 reuses the previous Game Preview profile at `%LOCALAPPDATA%\OrbitGamePreview`. Only one process can open it at a time. Running the EXE again restores the current window. Stable 2.1 runs separately. While it runs, it retains its dock and the Windows key, and the second dock stays hidden. Once 2.1 closes, the 3.0 dock appears according to its auto-hide settings. A fresh profile uses **Ctrl+Alt+Shift+Space** for the standard menu and **Ctrl+Alt+Shift+M** for chats. If the shortcuts are taken, use the tray menu. This preview disables update installation, automatic startup, Windows key interception and system taskbar changes.

**One theme on three screens.** Under **Settings → Appearance**, choose **Ruby**, **Amethyst** or **Obsidian** to change the menu and dock. Orbit adjusts card, highlight, context menu and slider colors for dark backgrounds. For Game Mode and the remote, select **Apply** separately in the theme row. On Android choose **From computer**. Orbit copies the palette once. It preserves the phone wallpaper, dimming, opacity and scale, the game background and custom changes to each game theme. Later edits apply only to the selected screen.

**Resume a game.** Once Orbit detects a game window and you return to Windows, **Resume** appears in the standard menu and on the existing tile on the paired phone with launch permission. The action disappears when the process exits. A late tap cannot restart the game. Returning to the library selects the tracked game.

**Tests.** Build with `./Build-Network-Preview.ps1 -Desktop`. The `-Game` option keeps the standalone behavior of exiting when the library closes. With a temporary profile, `./tests/Check-GameConsole.ps1 -DesktopCycle` passed three transitions that included opening Phone and Chat. Tests covered applying a shared theme, hiding the second dock, stopping timers, releasing three closed windows, starting measurements after a delay and taking two samples three seconds apart for a hidden memory graph. The test build hides windows and simulates focus. In a reference run after the menu closed, the process used 766, 0 and 16 ms of CPU time over three consecutive four-second intervals. Its working set was 252 MiB in the last interval. Across repeated runs, the first four seconds took 0–953 ms of CPU time and the next two intervals each took 0–16 ms. Tests also covered switching from Ruby to the Windows light theme and back, and displaying the settings panel at widths of 685 and 1,000 points. This was a short measurement with the second dock disabled. Comparing performance during a real game requires another run.

The `./tests/Check-GameConsole.ps1 -Audio` tests use a separate Windows window and a secure local connection. They cover profile persistence, resuming a game, rejecting stale requests, switching among three dark themes, saving settings and restoring audio. Acceptance testing still requires a game under load, a physical phone, a controller and a live call with another participant during transitions.

### Windows Desktop Preview 14

**Launch and appearance.** Open `Orbit-3.0-Desktop-Preview.14-x64.exe` and select **Games** or press **Ctrl+Alt+F9**. Orbit retains the Desktop Preview 13 profile and pairings. Close the previous preview via its tray icon before launching. Stable 2.1 can stay open. In the game library, go to **Appearance → Theme and layout**. **Ruby**, **Amethyst** and **Obsidian** offer black and red, black and purple, and neutral dark backgrounds. Under **Palette** you can set nine colors for each of the six themes. Choose an element, pick a color on the scale or enter a hex value, then select **Save**. Chat and the keyboard follow the active palette.

**Chat while playing.** In the library, press **Ctrl+T** or select **Chats**. Open a one-to-one or group conversation. **Enter** sends text and **Shift+Enter** inserts a new line. A quick reply inserts a phrase and waits for confirmation. Orbit keeps a separate draft for each chat until you close the library. The window shows the latest 16 messages. Load up to 64, then open the full history in the standard chat. Orbit marks messages as read when they appear in the active panel. Offline messages wait in the send queue. The arrow in the header opens a separate window with attachments and more actions.

**Controller navigation.** Press **Y** to open the on-screen keyboard. Use the D-pad to select a key, **A** to press it, **LB/RB** to switch languages, **X** to delete a character and **B** to hide the keyboard, then return to the list. Outside the keyboard, **LB/RB** scroll through the conversation. Select the arrow button to send.

**Media and voice.** Select **Accept** for a photo, voice message or supported audio file. Each attachment requires separate consent. Once accepted, photos appear in chat and audio plays only on request. Playback stops when you leave the panel. Open other files in the full chat and choose a save location. The call bar shows participants and microphone status. You can answer a call, mute your microphone, open a separate call window or leave the conversation. The call continues when you leave the library.

**Acceptance tests.** Run `./tests/Check-GameConsole.ps1 -GameChat` to start three clients on this PC with temporary profiles and a synthetic signal. Tests covered individual and group replies, draining the queue after reconnection, blocking, accepting and declining attachments, byte-for-byte matches for photos and voice messages, photo rendering, no autoplay, a three-way call, leaving and reopening the library, a one-to-one call and rejection of a stale command. The lowest incoming audio packet count in the group rose from 36 to 171. Orbit rejected an unauthorized control request. The test supplied phone and controller commands. This run used no physical microphones or speakers.

All three transitions in `-DesktopCycle` passed without retaining closed windows. With a temporary profile and the second dock hidden, the process used 719, 0 and 16 ms of CPU time in three intervals of about four seconds each. The final working set was 255 MiB. The `-Audio -QuickScreens` run covered themes, window switching, returning to a process, the phone panel, launch permissions and quick search across 1,504 entries. Before a stable release, test a long game under load, voice from a second device, a controller, a microphone and a physical phone.

### Windows Desktop Preview 15

**Game Island.** Start `Orbit-3.0-Desktop-Preview.15-x64.exe`. If an earlier preview is running, quit it from the tray first. Press **Ctrl+Alt+F8** in the library or while playing a game launched from it. If the shortcut is taken, Orbit tries **Ctrl+Alt+Shift+F8**. The bottom of the library shows the current shortcut. The island opens on demand while the library or a recognized game window is in the foreground. Switching to another app closes it and releases its shortcuts. The chat, library and expand-call buttons move focus to their respective windows only when pressed.

**Controls.** Answer or decline an incoming call. During a call, the island shows the microphone status and the name of the other participant or group. With the voice overlay enabled, it also shows the active speaker. To leave a call, press the button twice within three seconds. The music note opens the AURA player and the handset brings back the call. A separate area shows the clock and unread message count. Select the cover art or audio bars to open the game library.

| Shortcut | Availability | Action |
| --- | --- | --- |
| Ctrl+Alt+F5 | Island open during a call | Switch between the call and music |
| Ctrl+Alt+F6 | AURA track visible with playback controls | Pause or play |
| Ctrl+Alt+F7 | Microphone button available on the island | Mute or unmute |
| Ctrl+Alt+F8 | Library or recognized game window | Show or hide the island |

Additional shortcuts work if Windows registers them successfully. In the library use **←/→**, **Enter** and **Esc**, or the controller D-pad and **A/B**. Orbit does not intercept controller input in the game itself. Under **Appearance → Island**, preview top or bottom placement, disable the island, or choose manual hiding or a 5, 10 or 20-second timeout. The default is top placement with a 10-second timeout. Hovering pauses the hide timer until the pointer leaves. The island uses the console palette and scale.

**Tests.** In `./tests/Check-GameConsole.ps1 -GameChat`, three clients with separate profiles exchanged synthetic audio over WebRTC. The test used a separate child-process window, simulated focus changes and hotkey events, and checked Windows shortcut registration, the island opening without taking focus, muting and unmuting, answering a one-to-one call, confirming hang-up, rejecting stale input, saving and canceling settings, stopping polling and timed closure. The lowest incoming audio packet count in the group rose from 44 to 508 across transitions. AURA tests used a mock state file and checked that a pause command carried the track ID. The player rechecks the session and track before acting. The tests used neither system audio nor the user's microphone.

In the `-Audio -QuickScreens` run, another full-screen window remained in front during three returns from console mode. Background polling paused. In each case, the test passed a normal-size window handle to the handler and verified that polling resumed. Other checks covered six themes, quick launch, the phone, ImLauncher, audio isolation and rejection of commands for a stale AURA track.

**Test limits.** The separate window has yet to be verified in exclusive full-screen games. Start with borderless windowed mode. Further tests require a real game that captures the pointer, a frame-time comparison under load, a physical controller, a phone and another caller.

### Windows Desktop Preview 16

**Appearance.** In Game Mode, open **Appearance → Palette → Accent**. For Ruby, Amethyst, Obsidian and the other three themes, choose the theme accent, a color from the cover art or background, or a custom color. **From background** uses the image already loaded in Game Mode. Orbit reads the wallpaper only when **Wallpaper** is the active background. It retains the theme color for matte backgrounds and images without a sufficiently saturated hue. Changing sources preserves the selected base color and all other manual adjustments. Thumbnails on **Theme and layout** reflect current colors, including unsaved edits to other themes. **Cancel** restores the saved palettes.

**Returning to a game.** When the library loses focus, it pauses search and card updates, cancels pending artwork requests and keeps the latest list. On return it restores the selection by game key and retries an unfinished search. The island accepts fresh player data and skips redrawing unchanged elements. Continuous sampling for graphs has a separate setting.

**Measurement.** On Windows with Visual C++ x64 and the Windows SDK, run `./tests/Check-GameConsole.ps1 -FrameTiming`. The temporary folder contains `frames.json` and `frame-summary.txt`. A Direct3D 11 scene renders to a 1280×720 offscreen texture at a target rate of 60 Hz. The test runs twice in opposite orders, measuring 120 frames per mode after warm-up. It measures GPU wait and readback time, frame intervals and UI queue latency. Scenarios cover a test process without an Orbit session, a minimized menu, an island with a test track and background catalog updates. The windows are transparent and the test sets game focus. This test does not measure a specific game's frame rate or verify that the monitor displays the overlay.

**Criteria.** The grid should redraw zero times during 12 updates of 1,504 entries while a game runs. On return, expect one refresh of the list and grid with the selected game preserved and its latest title displayed. Separate checks cover six theme thumbnails, nine colors, restoring the saved background, quick launch, three desktop transitions, a call between three local clients and island commands. Tests with a real game under load, a physical controller, a phone and a second PC are still pending.

### Windows Desktop Preview 17 and Android Preview 36

**Calls on the phone.** On the PC, grant the paired phone permission to control calls and transfer audio and video. Open a call and tap **Audio on phone**. **Video · 2** means two sources are available. Choose a screen or camera by name. To switch between sources, tap the name at the top left of the video. The PC stores its selection independently. Screen-sharing audio follows the selected screen and stops when you select a camera or tap **Hide video**. If a participant stops their video, the call continues on the phone without automatically switching to another person.

**Layout.** **Expand** enlarges the video, keeping the microphone and hang-up controls at the bottom. **Collapse** restores the other commands. Buttons and the participant list follow the phone theme. Choose **Ruby** for black and red, **Amethyst** for black and purple, or **From computer** to use the PC theme. On the PC, **Appearance → Palette** in Game Mode lets you change nine colors for each of the six themes.

**Test.** Run `./tests/Check-GameMobile.ps1 -Serial emulator-5554 -PhoneViewer -Screenshots` with the pairing form open on the specified emulator. The test uses three Windows clients on one PC and generated video streams. Grant microphone and notification permissions, start in portrait with auto-rotate off and enable rendering. Criteria include verifying the code, choosing a screen share with audio, seeing the Android image change when switching to the camera, revoking video access without ending the conversation and rejecting a repeat request for a stream that has ended. The Android 14 emulator passed in both orientations. The test compared frame colors from two sources on Android. The lowest received audio packet count rose from 993 to 2,883. This confirms audio delivery but does not measure perceived quality.

Another 38 automated checks passed, along with three desktop transitions, quick launch with 1,504 entries and palette persistence. No closed console windows remained in memory after the three transitions. Acceptance testing still requires a physical phone, a second PC, a controller, microphones and a game under load.

### Tests for 3.0.2

**Game panel.** **Appearance → Widgets** controls clock and photo width and the photo crop. To check the layout, run `./tests/Check-GameConsole.ps1 -Boards -FixtureCover <local-PNG>`. Tests covered six resolutions from 720×480 to 3440×1440 at 85%, 100% and 140% scale. At 800×540 and 100% scale, **Detailed** fits a photo, a clock and five metrics. With ten metrics, tests covered pagination, content width and height, saving settings and canceling edits. While the window is inactive, polling continues only for graphs with continuous sampling enabled and only if the game profile allows it.

**Calls and remote.** In `-GameChat`, three Windows clients on one PC exchanged messages and synthetic audio streams. Checks covered muting, island controls, queue recovery and accepting or declining attachments. On an Android 14 emulator, `Check-GameMobile.ps1 -PhoneViewer -Screenshots` covered selecting a screen with audio, switching to a camera, rotation, hiding the stream and revoking access. The lowest audio packet count rose from 869 to 2,649. A separate `-ImLauncher` test covered pairing, launching and restoring a single window, reconnecting, revoking permissions and three actions against a test catalog. Two standalone Android clients also answered a direct video call and resumed delivery after a network outage. See the [mobile test log](orbit-mobile-preview.md#standalone-delivery-checks-in-302) for measurements.

**Background behavior.** After three returns to Windows in `-DesktopCycle`, no closed console windows remained. In `-FrameTiming`, the D3D11 test scene rendered 240 frames in each of four modes. The p95 render times were 1.37 ms with the menu hidden, 1.90 ms with the island and 1.64 ms with catalog updates, compared with 1.19 ms in the control run. The hidden catalog did not rebuild. On return, Orbit applied only the latest update. The scene runs offscreen. Separate tests still need to cover a physical phone, microphones, a second PC, a controller, real games under load and external players. Game Mode retains the **Beta** label.

### Call tests after 3.0.2

The Windows test build `3.0.3-desktop-preview.19` uses the `OrbitGamePreview` profile with a separate contact list. The installed version continues to use its own profile.

The menu and desktop call widgets, the Chats tab in the island, the game panel and the bottom context menu check which call each action belongs to. If another client answers or changes the microphone state while a button is held down, Orbit cancels the old command. Buttons remain available when the speaker changes.

The `./tests/Check-GameConsole.ps1 -GameChat` run uses three temporary Windows profiles, synthetic WebRTC audio and mock player data. Tests covered both call priority settings for the island, returning to music, the incoming call indicator, unmuting via a simulated phone command, widget controls and removing subscriptions on close. The test simulates holding the mouse button or space bar, a late decline after answering and clicking a removed card after switching conversations.

During a call, one client sent another 8 MiB after approval. The test added 32 ms before each sender block write to keep the transfer active during the connectivity check. A text message between the same clients took 8 ms to acknowledge. The recipient's lowest incoming audio packet count rose from 190 to 204 during the test. The text arrived once and the file matched byte for byte. This was one local measurement. Real network latency and sound quality with physical microphones require separate tests.

Run `./tests/Check-GameConsole.ps1 -DesktopCycle` separately from the call test because both register Windows hotkeys. Three round trips to the game panel completed without retaining closed windows.

### Audio handoff in Preview 20

Build with `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. The Android test app is called Orbit Preview. It has separate settings, history, contact code and pairing. Update the test build manually. The installed Orbit Mobile keeps its own update channel.

Each time audio moves between devices, the PC changes the input ID. The phone returns that ID with microphone commands. After an input change, Orbit rejects stale commands. A late **Decline** action cannot end a call already answered on another device. A full test requires the new builds on both ends.

If the phone stops receiving call status replies, it keeps the conversation title, shows its own microphone state and still allows local muting. Hang-up controls remain disabled until control returns. The user must reopen the video stream. If the audio channel itself stays down, audio returns to the PC with the microphone muted.

An Android 14 emulator ran 3.0.2 and Preview 20 side by side under different application IDs. In `-PhoneViewer -Screenshots -Isolated`, three Windows clients on one PC joined a group call. The emulator received screen-sharing and camera frames. When call status replies stopped, controls became temporarily unavailable and video paused until the user chose to resume. Tests covered revoking video access and returning audio to the PC. The lowest incoming audio packet count on Windows rose from 858 to 3,900.

In a separate `-PhoneViewer -Isolated -PhoneRestart` run, the test force-closed the emulator app with the microphone on. The call continued on the PC with the microphone muted. Reopening the app on the same virtual device preserved the pairing. Audio moved back manually without camera or screen sharing. The packet count rose from 869 to 2,479. These tests do not measure performance on physical networks or audio quality with real microphones.

The `-Isolated -ImLauncher -Screenshots` remote test used a test catalog. After rotating the phone following launch, the same window could still be restored. Checks covered reconnecting to the host, temporarily disabling launch, three ImLauncher commands, removal of a deleted target and revoking access. The test does not launch the user's games or connect to game servers.

### Standalone calls in Android Preview 21

Run `tests/Check-GameMobile.ps1 -Serial emulator-5554 -Isolated -DirectPhone -AllowEmulatorProjection -Screenshots -VirtualCameras` on a clean Android 14 ATD emulator with two synthetic cameras. Substitute your emulator serial number. Grant microphone and camera permissions. Use only a disposable profile with no personal data. The test permits capture of the emulator screen. The PC shares a test image and keeps its desktop out of the stream.

The phone and Windows test client exchanged distinct local contact codes. The phone placed a direct call. Checks covered answering, hiding the Windows stream, sharing the phone screen with sound, rotating while visible and hidden, resuming video and ending the call. Before the fix, the first frame after returning to portrait was a stale landscape frame. The first frame is now 720 × 1280. During rotation with video hidden, the decoded frame count stayed at 15. It rose to 16 on reopening. The thumbnail received zero system audio packets before expansion and 97 after expansion. Once the view collapsed and the buffer drained, the audio count stopped rising.

After canceling the front camera preview and switching to the rear camera, the other participant decoded zero frames before the user tapped **Start sharing**. Video arrived after confirmation. Turning off the camera preserved the voice connection. Both Android call window layouts skip reapplying unchanged labels during status checks. These tests do not measure real network speed or audio quality on physical devices.

### Game Mode performance in Desktop Preview 21

Switching from the splash screen process to the main game window preserves the selected quiet mode and graph pause settings. Once Orbit confirms a switch to an unrelated app, it cancels automatic return until the game becomes active again. Tests with two Windows processes covered waiting for a second window, preventing duplicate launches, retaining settings and restoring timers.

In `./tests/Check-GameConsole.ps1 -Sampling`, three sets of widgets displayed CPU, GPU, network receive and network transmit metrics simultaneously. Over six updates after warm-up, Windows counter reads fell from 36 to 12 and adapter scans from 36 to 6. Temporary managed allocations on the sampling thread fell from about 880 KB to 43 KB per pass. Different sampling intervals retain separate histories. Other tests covered 12 simultaneous subscribers, closing and reopening, skipped background samples, the phone panel, zero load and aggregation across GPU engines.

The game island and console now use one timer per window only while animations run. Minimizing moves elements directly to their final positions. The `-FrameTiming` test interrupts menu entry three times and checks opacity, offset, scale and timer shutdown. Settings for disabling animations remain available.

In a 1280 × 720 Direct3D 11 scene targeting 60 Hz, WPF waits reached 279 ms with the island open and 383 ms on return to the console. After the change, maximum input-priority task delays across two runs were 0.56 and 1.46 ms for the island and 15.26 and 1.25 ms for the return. Each run covered 240 frames in each of five states, plus 180 frames for a separate comparison of two GPU widgets. Windows were hidden and the test supplied focus. These results measure the UI queue after the window opens. Physical input, total display latency and frame rate in an installed game require separate tests.

### Controller and library in Desktop Preview 22

Enable **Controller menu** in an individual game profile. For a game launched through Orbit with a confirmed foreground game window, hold View + Menu on one controller for one second to open the console. Release the buttons, then press Menu to return to the game. The shortcut is off by default. The game receives input normally. The switch is unavailable if the Steam folder is unknown. In-game polling stops when you switch apps or disable the feature.

On the home screen, LT and RT switch sections and preserve the selection until the console closes. In a profile, the D-pad moves focus across four settings and the Save and Cancel buttons. If cover art is missing, Orbit uses a vector image in the current theme colors. Matte mode and high contrast retain a plain background.

Tests use simulated data from four XInput slots. They cover connecting with a button held, switching the active controller, reconnecting, pausing polling, trigger jitter and input from two devices. The `-Boards` tests also check profiles at 1600×900, 1280×720 and 800×540. The `-FrameTiming` test uses a separate D3D11 process and simulated focus. With a physical controller, verify that Windows gives focus to the console, Menu resumes the game and holding the buttons does not reopen the console. Separately test Alt+Tab while holding the buttons and check for conflicts with in-game controls.

## Desktop Preview 23 and Android Preview 22 tests

- In standalone mode, two Android 14 devices with different IDs exchanged a message and answered calls in both directions. Both retained contacts and history after restart. Before sharing was confirmed, only the sender could see the camera frame.
- During a video call, each emulator in turn lost virtual Wi-Fi for at least 10 seconds. After reconnection, checks covered the timer, retaining the muted state for both participants, unmuting and receiving a frame on the viewer. Rotation, hiding video and hanging up all passed.
- In Assistant mode with three Windows clients, tests covered displaying and clearing the speaker name, switching between camera and screen sharing, loss of control, revoking video and returning audio to the PC with the microphone muted. The test supplied a speech event to the Windows handler. A separate test used a synthetic signal to check voice track analysis.
- In a Windows group call during an 8 MB file transfer, text arrived in 12 ms on one PC. The audio packet count kept rising during the transfer. Widget tests recorded 12 PDH reads and six network adapter scans over six ticks.
- Two test Steam libraries reproduced a game move. Checks covered choosing an existing folder, retaining the last launch time, filtering hidden games, search, cover art, the icon and selecting the correct game from the remote through to the launch command.
- Android and Windows shared video in both directions. A separate test build deliberately stopped receiving frames from the first screen. Reconnecting 2.1 seconds later under the existing permission restored video and audio. While hidden, the decoded frame count stayed at 12. On resume, the first frame matched the current 720 × 1280 orientation.
- Force-closing Assistant with the microphone on returned audio to the PC with the microphone muted. The same phone reconnected through a new audio channel without starting video automatically.

Emulators and synthetic sources make these scenarios repeatable. Separate checks still need to cover physical microphone quality, switching routers, launching a real game, transferring focus with a controller and on-device power use. See the [build notes](orbit-mobile-preview.md) for commands to repeat the tests.

## Desktop Preview 24 tests

- Tests covered leaving Game Mode with the primary shortcut and two fallbacks. If all three are taken, a hint suggests returning to the Orbit window. Three cycles with chat and the phone panel verified that windows closed and subscriptions were released. One cycle closed with chat still open.
- After moving the microphone or answering a call on the phone, a delayed A press no longer takes effect. A change of speaker still allows the action. Tests with a mock AURA player covered track, source and playback state changes, toggling **Like** and normal playback progress.
- Three clients in a group call on one PC transferred an 8 MiB file and verified it byte for byte. During the transfer, text arrived in 6 ms and the incoming audio packet count rose from 191 to 205.
- Fifteen hidden-window scenarios passed for restoring the original taskbar shape after a crash. After both processes exit, a new instance restores only its own window with the same region. Corrupt data, a new window or an external shape change prevents overwriting. If the owner is still running, a second launch leaves the window unchanged.

- A 1280 × 720 Direct3D 11 scene targeting 60 Hz ran for 240 frames in each of five modes. The library did not rebuild while hidden, while the island was open or during catalog updates. Returning refreshed the page once. In this run with the island open, the 95th percentile was 1.09 ms for rendering and 17.33 ms for frame intervals. These measurements cover an offscreen scene.
- All 48 JavaScript tests passed. The main Windows build and the standalone Preview 24 EXE used local dependencies.

Desktop Preview disables system taskbar changes. Recovery tests used mock windows in separate processes. Controller and hotkey tests used simulated input. Real Explorer behavior, a physical controller, phone calls during a game and actual in-game load still need verification on hardware. See the [build notes](orbit-mobile-preview.md#desktop-preview-24) for commands.

## Desktop Preview 25 and Android Preview 23 tests

- The phone sends text and attachments in parallel. The input field clears immediately and a late acknowledgment leaves the new draft intact. Below the message list, users can check queue status and upload progress, retry a send or remove a pending item. Text may arrive before a large file.
- The Android 14 assistant paired by code with approval on the test PC. During an 8 MiB upload, the PC stopped reading at 1,048,576 bytes. The second client received text in the same chat before the upload resumed. After disconnection the PC requested the remaining data from the same offset. The recipient received no file data before approving the transfer. The copies matched byte for byte.
- Tests simulated losing three consecutive text acknowledgments. After reading the chat successfully, the phone reused the request ID. Each history held one copy of the message and file. Removing an unconfirmed send while the phone was offline preserved the new draft in the input field.
- Two virtual phones on the same Wi-Fi tested standalone mode. The recipient disconnected, the sender removed the first queued message and the sender app restarted. After reconnecting, the recipient saw only the second message, once. Separate checks covered leaving a group, reopening SQLite and delaying retries according to recipient limits.
- Two standalone Android 14 clients made calls in both directions with a restart in between. Only the sender could see the camera before sharing. During a video call, each device lost Wi-Fi in turn for at least 10 seconds. After both outages, checks covered the timer, microphone state, unmuting and frames at the viewer. Rotation, hiding video and hanging up from the other device passed. The test now requires no fallback network because virtual cellular service stayed connected in the first run even with mobile data disabled.
- In Assistant mode, the user canceled the first voice recording and made a second. Only the offer went to the second client before approval. After acceptance, the test verified the WAV header and a byte-for-byte match across all 159,244 bytes. Host audio input and output were disabled on the emulator. This test does not assess physical microphone quality.
- In a separate group call on the PC during an 8 MiB transfer, text arrived in 7 ms and the audio packet count rose from 218 to 232. All 49 JavaScript tests and five Java test suites passed, covering the queue, cancellation, delivery delays and call recovery.
- The previous client can send a whole file. Resuming uploads requires both new builds. The PC holds up to four interrupted uploads for two minutes each and clears them when access is revoked or the service stops. Regular files support resuming at an offset. Photos, voice messages and music in cards transfer in full.

In Android Preview 23, the assistant held its queue in app memory until the PC acknowledged receipt. The PC then took responsibility for the queue. Copies already received by the other person remain intact. Tests used sample files and profiles without access to personal conversations. See the [build notes](orbit-mobile-preview.md#desktop-preview-25-and-android-preview-23) for instructions.

## Desktop Preview 26 and Android Preview 24 tests

- When the user taps **Send**, the assistant stores the message in the app's private directory. An Android Keystore key protects text, captions and attachment names. Documents move without an extra copy. The write completes before network transmission begins. If storage runs out, the user can retry while the app stays open.
- After an Android restart, the queue returns when the user opens **Chats** and the phone successfully reads from the same PC. Its IP address may change. Drafts that have yet to be sent last only for the current session. A day-old message or a permanent error requires a manual retry. Sending starts no background service.
- Keeping the cancellation dialog open pauses automatic retries for that message. After the PC acknowledges it, the local copy is deleted. During automatic history cleanup, the PC retains up to 4,096 recently deleted IDs. A group file uses the last outgoing copy.
- Unpairing and revoking access clear the queue. The PC issues a new ID when chat access is granted again. With both new builds this also protects against replay when access is revoked and restored while the phone is completely offline.
- To reproduce the four process stops with isolated profiles, see the [test procedure](orbit-mobile-preview.md#restart-and-permission-tests). A regular file resumes from the offset confirmed by the PC. Photos, audio and voice messages restart from the beginning.

### Results with isolated profiles

1. The Android 14 emulator completed four forced stops of Orbit. An 8 MiB file resumed at 1,048,576 bytes. A concurrent text message arrived before the upload resumed. After the recipient accepted, the file matched byte for byte.
2. After three lost text acknowledgments, the same request ID arrived after restart. Each history had one copy of the message. In two access revocation scenarios, old messages stayed unsent and new ones arrived exactly once. Separate checks covered canceling a recording and sending a new voice message with synthetic audio.
3. Windows tests covered permission persistence across restarts, an older profile without an ID, canceling a transfer on revocation, evicting records and conflicts between text and attachment IDs. A Game Mode scenario with three participants and an 8 MiB transfer passed with continuous audio packet reception. In this run, text arrived over the local connection in 6 ms.

These builds still require tests with a physical smartphone, Wi-Fi between devices, a hardware controller and a running game under load.

## Desktop Preview 27 and Android Preview 25 tests

1. The Windows chat list shows the latest message, time, contact availability and unread messages. Ctrl+F searches contacts, groups, text, captions and filenames. Tests covered rapid typing, jumping to a match older than the last 100 entries and saving a draft.
2. Both the standard chat and Game Mode showed attachment previews and offered to send either a photo or the original file. In a group, one recipient accepted the picture and another declined. Photo mode reduced a 1920 × 1080 image to 1600 × 900. File mode preserved every PNG byte. The paste test used synthetic data and left the personal clipboard untouched. A file preparation error preserved both the caption and new text typed during the send.
3. Three clients on one PC continued receiving audio while transferring 8 MiB. One control run delivered text in 12 ms. Separate tests covered resuming at 1 MiB, a lost acknowledgment, retrying and revoking phone access.
4. Two standalone Android 14 emulators completed a call with microphone access initially denied. Granting permission still required a separate command to start sending audio. Tests covered a private camera preview, switching cameras, publishing video, disabling Wi-Fi on each device in turn, restoring frames and mute states, rotating the screen, hiding video and letting the other caller hang up.

The tests used isolated profiles, virtual cameras and synthetic audio. Latency between physical devices, camera behavior on specific phones, hardware controller input and in-game load still need testing.

## Desktop Preview 28 and Android Preview 26 tests

1. After pairing, the phone reports its available display area, density and local scale. Windows keeps the most recent dimensions for each orientation and labels the preview as a sample until it gets a measurement. The measurements remain in memory until access is revoked or the connection stops. Users can preview a particular device while sharing a common layout.
2. On an Android 14 emulator at 480 × 960 and 240 dpi, every square in the top row matched the WPF grid. At 125% scale, portrait mode had two 196-pixel columns and landscape had four 215-pixel columns. At 100%, landscape had five 174-pixel columns. The header offers chats, calls, music, the PC name and its status. Tests updated tile 36 at the bottom of the panel, returned to it after rotation and verified independent scrolling in the editor.
3. At 720 × 1280, repeat tests covered pairing approval, opening and restoring the same window from the phone, disconnecting, restarting the host and revoking permission. A test ImLauncher handled modpack launch, connection and server startup commands.
4. In Game Mode chat, Y opens the search keyboard. Tests covered entering a name with the D-pad, switching languages, backspace, clearing an empty search, reopening search and keeping the reply draft independent. Three clients continued receiving audio during an 8 MiB transfer.
5. A Windows test process recreated its window after 130 seconds of simulated play. Orbit kept the profile and Resume action while the window was missing. It rejected an unrelated process and a reused PID. A simulated delay in an unused XInput slot did not block the active controller.
6. Android group tests simulated camera or microphone delivery failure for one participant, cancellation of late attempts and recovery without stopping the shared source.
7. In a separate Assistant call routed through the PC, both remote Windows clients received zero camera frames before the user chose Start sharing. Both decoded video after confirmation. During screen sharing with audio, the first viewer opened the stream and received 204 audio packets. The second hid it and received none. Both counters stopped when both viewers unsubscribed. The second viewer resumed video in the new orientation. Revoking permission on the PC stopped phone capture and all three stayed in the voice call.
8. In the other direction, the phone displayed the active participant, their screen with audio and their camera. Tests covered switching sources, hiding the viewer, losing the selected source and revoking video access. Media paused when the phone lost contact with the PC service. After explicitly resuming and returning the call to the PC, the microphone stayed muted.

The setup used isolated Windows profiles, an Android emulator, virtual cameras and test audio. Packet counts verify routing. Audibility, frame rate, battery use, physical controllers and load in a real game require separate measurements.

## Desktop Preview 29 with Android Preview 26

1. Liquid Glass can be selected independently for the desktop and Game Mode. The user's photo stays in place. Apply transfers the ruby glass appearance to Game Mode and sends the palette to the phone. Tests covered canceling and saving, pausing glints when minimized and recovering after three interrupted animations.
2. The Widgets button, Ctrl+I or Menu toggles the Quick Launch shelf. Tests covered five sizes from 720 × 480 to 3440 × 1440, an incoming call, keyboard control and returning from chats, the queue and metric settings. Background graphs kept tracking the active game when the user selected another tile or launched a game from the phone.
3. Background app tests restored the original window and opened a new window in the same process. They covered missing windows, repeated clicks, focus changes, missing icons, process exit and stale dock buttons. Path and name matching had separate checks. The process and windows were real. Test handlers simulated Explorer tray activation, focus changes and cold starts. Specific player builds and the Windows system tray still need tests.
4. In a group call between three WebView2 clients, minimizing the window stopped hidden video streams while voice continued. An Android emulator verified both directions through a minimized PC window, independent selection of screen audio and camera, access revocation and returning to the PC with the microphone muted.
5. In a standalone D3D11 scene at 1280 × 720 with glass and the widget shelf enabled, the hidden library skipped rebuilds. Deferred updates ran once on return. Across two runs of 120 frames, the 95th percentile delay for a test event in the UI queue on return was 0.88 ms. This result measures the test queue only. Game frame rate, physical input latency and phone power use require separate tests.

## Desktop Preview 30 with Android Preview 27

1. The dock, Game Mode and the phone restore a running application's window. If that window disappears, Resume looks for another window belonging to the same process ID and start time. Opening AURA from Game Mode uses the dock's window history and expands the compact tray.
2. On a separate desktop, real Windows UI Automation calls targeted test buttons in another process's visible and hidden panels. Orbit skips ambiguous icons and waits for temporary focus changes to settle. If it cannot restore a running app, it avoids starting a second instance. With initial startup delayed for more than two seconds, a repeated click still sent only one command.
3. The phone displays “Waiting for PC…” until the command returns. Tests covered repeated taps, a removed tile and permission revoked and granted again during the request. For a running app the phone confirms that the window returned. For a new app it confirms that Windows accepted the command.
4. An Android 14 emulator showed the other caller's indicator while the Windows window was minimized and the overlay disabled. A standalone call tested two-way screen sharing, muting audio in a collapsed viewer, stopping a hidden stream, rotating and choosing a camera. Closing with × or Back stopped the PC frame count while voice continued. Each resume required confirmation.
5. Further tests should cover real Explorer tray icons, installed players, exclusive fullscreen games, physical cameras and microphones, and phone power use.

## Desktop Preview 31 with Android Preview 28

1. Tapping a participant's card in an Android group call opens their local mixer. Volume ranges from 0% to 200% in 5% steps. Mute sets it to zero and Reset restores 100%. Settings follow the participant ID. Cards retain their positions after a reconnect. When the PC sends a name shared by two participants, Assistant leaves the cards unhighlighted.
2. When joining an active group call, Windows retries a lost request up to three times within 35 seconds. Android retries roughly every seven seconds for up to 40 seconds. Retries do not ring again. Tests simulated a message lost after delivery confirmation, both participants failing to answer a new join attempt and a delayed leave command from a previous session.
3. A standalone phone and two Windows profiles used three distinct local IDs. Each PC dropped the first phone join request. Only the test setup blocked reciprocal Windows requests. With Preview 27 each PC received one request and the phone kept waiting. With Preview 28 both PCs received the second request without another tap.
4. The emulator lost both virtual interfaces for at least ten seconds. Audio packets continued in both directions between PCs. After reconnection, both PCs decoded new phone camera frames. The microphone stayed muted until explicitly enabled. When the phone left, the PCs stayed in the call.
5. In Assistant mode, three Windows clients and a phone tested camera and screen sharing through a minimized PC window. When call control disconnected, the test dropped the first stop command. A retry ended the stream for both viewers while voice continued. A delayed stop for the first stream left a newer stream running. Revoking access stopped transmission.
6. These tests used isolated profiles, Android 14, virtual cameras and synthetic sound. Physical Wi-Fi changes, latency on real devices and battery load still need measurement.

## Desktop Preview 32 and Android Preview 29 tests

1. Orbit identifies installed Steam games by directory and executable. Tests covered a saved tile after restart, a new window title, an identically titled window outside the game directory and two processes inside it. Orbit asks the user to choose if the match is ambiguous. A separate desktop test restored a process with an empty dock list.
2. When starting Steam and ImLauncher games, the short launch transition finishes independently of the wait for the game window. Quick Launch and the phone cannot repeat the same action during loading. For a modpack, the sequence game → Windows → Game Mode → modpack server remained available. The widget rereads the catalog before launching and checks the saved process if the target is already open.
3. On Android 14 and Windows, the test held a request until the next widget reading. A second button showed that the PC response was pending. Revoking permission prevented both commands from starting. Restoring permission required a new tap. When a modpack window took more than two seconds to appear, its tile stayed busy while other actions became available again.
4. [Network update preparation](network-integration.md) covers the current v1 message format. Two C# and Java tests exchange Cyrillic text, emoji and attachment data, checking size boundaries and truncated messages. At this stage the new protocol specification was pending. Addresses, versions, authorization and WebRTC modes remained unchanged.
5. After the emulator lost both network interfaces during a group call, decoded frame counts rose from 52 to 133 and from 48 to 129 on the two Windows clients. The microphone remained muted until the user enabled it. In one local run with three Windows clients, a message arrived in 11 ms during an 8 MiB transfer. This tests concurrency only. It does not measure real network latency.
6. Assistant panel compatibility was checked in both directions. Windows Preview 31 with Android Preview 29 and Windows Preview 32 with Android Preview 28 passed pairing, scaling, scrolling, rotation and revocation tests. The preview matched the phone in both cases. Portrait mode showed three 206-pixel columns. Landscape showed six 192-pixel columns and six 196-pixel columns after resetting scale. This test did not cover mixed-version calls or file transfers.

Tests ran with isolated profiles, synthetic libraries and generated media sources. Physical devices, real Steam and ImLauncher installations with games, the Explorer tray and load in fullscreen gameplay still need verification.

## Desktop Preview 33 and Android Preview 30 tests

1. Two Android 14 emulators exchanged contacts without a PC. After importing a QR image, the name and first 16 ID characters matched. Both contacts were saved after explicit confirmation. Contact codes and phone pairing codes are handled separately.
2. Direct chat tests declined a photo, accepted and displayed the next one, and sent a voice message and a silent WAV in opposite directions. The saved 8 MiB file matched the SHA-256 checksum. After reconnection, a deleted queued message stayed deleted and the second arrived exactly once.
3. The same pair tested calling after a restart, joining without a microphone and manually enabling it after granting permission. Checks included camera preview, switching lenses, sending video, taking each phone offline, restoring the previous mute state, rotation, hiding the stream and hanging up.
4. Isolated Windows profiles tested simultaneous offers with nearly full queues, a temporary limit, an actual refusal and a cancellation received before the offer. Reserving an incoming slot applies to new transfers. If both queues were already full of reciprocal offers before the update, cancel one offer manually.
5. C# and Java verified the v1 format in both directions. The test simulated a voice download lasting over 18 seconds, stalled progress and the overall timeout. Separate checks retried audio and video track replacement for one viewer after a WebRTC error.
6. Android Previews 30 and 29 exchanged text codes and a message to check compatibility. Preview 30 withdrew an offer before acceptance, then sent a photo and a WAV. Preview 29 sent a voice message and an 8 MiB file. SHA-256 verified the saved bytes.

These tests used synthetic files, cameras and audio. Remaining physical-device checks include scanning a QR code with a camera, speech clarity, sustained transfers over weak Wi-Fi and switching VPNs. A [compatibility checklist](network-integration.md#baseline-for-the-incoming-protocol) is available for the next transport. These builds still use v1.

## Desktop Preview 34 and Android Preview 31 tests

1. In Android 14 chat, Assistant displayed an accepted photo even though the PC initially replied that it was busy. The displayed colors matched the test image. For a WAV transfer, the first request returned busy and the second response was lost. All three attempts shared one ID. The recipient received one byte-identical copy.
2. Users can select a camera and preview the frame before capture. On the emulator, the test selected the front camera, rotated the phone, took a photo and discarded the draft. The PC received no photo. After reopening the camera, the test sent a portrait image from the rear lens. The recipient received no data before accepting. The final JPEG decoded successfully with an image in portrait orientation.
3. In a group call a second simulated assistant could not switch the first phone's microphone. Checks covered current, stale and missing revision numbers. When the phone process stopped, audio returned to the PC with the microphone muted. Reconnection left both camera and microphone off.
4. Two participants received virtual camera video through the PC. Only the viewer who opened the screen share received its audio. Revoking screen sharing left the voice call active.
5. The phone opened and restored a minimized test window. Tests then disconnected, reconnected, changed permissions and revoked access. After choosing Forget this PC and restarting the process, Android remained on the pairing screen. A separate JVM test delayed a write of the old address until after pairing again and verified that the write was rejected.
6. After the app stopped, the call recovered in two combinations, Android Preview 30 with Desktop Preview 34 and Android Preview 31 with Desktop Preview 33. Checking microphone ownership on the PC requires Desktop Preview 34.
7. Android Preview 31 sent an 8 MiB file through Desktop Preview 33. A message arrived while the transfer was paused. The transfer resumed at byte 1,048,576. All bytes matched after acceptance. The next message arrived once despite three lost acknowledgments.

These checks used temporary Windows profiles, an Android 14 emulator, synthetic files and media sources. Physical phones still need tests for image rotation across cameras, sound quality and network changes during calls. The [Assistant test commands](orbit-mobile-preview.md#test-the-assistant) and [migration requirements](network-integration.md#assistant-invariants-for-the-next-protocol) are documented separately. These builds use v1.

## Direct connections in Desktop Preview 35 and Android Preview 32

Local builds open a dedicated Transport 3.0 dialog. Two people exchange a single-use invitation and response, then compare three groups of digits. Both must verify the code before calling, sharing files or exchanging text in the current pair. Tests with the 2.3 client covered text exchange and S1 counters. The existing contacts window, groups and Assistant pairing still use the previous channel at this stage.

Either participant can request a shared network from the dialog. Each participant separately approves the request and connects their adapter. Disconnecting resets permissions. Two test clients exchanged IP packets in both directions through simulated adapters. Tests covered address constraints, declining a network while keeping the chat open and closing devices on exit. Physical adapter connections and gameplay between two real devices still need verification.

See the [build instructions, scope and test procedure](../Transport/README.md). The repository includes the network core and integration source. Private test data and keys remain local.

## Game Mode in local Desktop Preview 35

- Cover art changes once the image loads. During rapid selection, late responses cannot replace the last selected game's artwork. Tests for covers and thumbnails covered a cold cache, 50 switches, a missing file, reduced motion and pause. An example library with fictional titles was saved in the local build directory.
- Percentage metrics can use rings. Narrow windows retain a bar. Graphs require continuous history. Tests covered 18 layouts. Hiding the menu did not rebuild the grid.
- Under a synthetic D3D11 load with GPU utilization at 94–95%, the 95th percentile WPF queue delay stayed below 1 ms. The 95th percentile frame time ranged from 44.69 to 47.23 ms against a 44.43 ms baseline. This test does not measure real game performance or smoothness on any specific monitor.
- Isolated profiles tested restoring a tray application after its window changed, switching tracks rapidly in a mock AURA client and rejecting an ImLauncher modpack with a matching name but a different ID. Personal libraries and physical controllers still require device tests.

### Version 3.0.3 tests

- The Windows and Android packages include compiled Transport modules. All core sources required to build them are in `Transport/core`. Builds without the network module are supported. Standalone direct connections and paired IP networking work on both platforms. Group networking and Telegram coordination are available on Windows.
- Windows tests in a temporary directory installed the previous package, updated it to 3.0.3, checked shortcuts and version registration, and uninstalled it while preserving an unrelated file. These tests used actual payloads from both installers and a shell with isolated paths. The working PC's startup settings stayed unchanged.
- Upgrading the official Android package from 3.0.2 to 3.0.3 on an Android 14 emulator preserved the local ID. Tests opened a direct connection, verified the code and received a voice message. The APK includes four ABIs. The signing chain was checked for Android 8, 9 and 14.
- Isolated profiles covered expired widget and island actions, handing off call controls from Game Mode to the desktop and adjusting AURA volume in the quick menu. In a local three-participant simulation, two participants remained connected after the creator left.
- Real VPN routes, Telegram bots, different NAT types, physical phones and a gaming PC under real load still require testing. Screen sharing frame rates depend on the device and network.

## Original release sequence

1. Update the call window and entry points. Then expand chats, attachments, widgets and the island.
2. Refine PC and phone pairing. Build Assistant and the standalone mobile client. Test them across devices.
3. Once the mobile modes and settings are ready, build the fullscreen gaming environment. Check load, returning to Windows and saving preferences.

The original plan kept Orbit 2.1 as the stable version until 3.0 was ready. Each stage records completed scenarios and outstanding tests. Use measurements to assess performance changes. The target screen sharing modes are 720p30 and 1080p60.
