# IsleOverlay

A personal in-game HUD for **The Isle: Evrima** — your own stats, a minimap
with your live position, a fullscreen map, and a skin editor, drawn on top of
the running game.

This is a *player-side* tool and a sibling to `IsleServerLauncher/`, not part
of it. It is a second client of the IsleWebControl backend that the launcher
already runs; it adds no server-side code of its own and changes nothing about
the mod, the backend, or the admin dashboard.

---

## Requirements

| | |
|---|---|
| **Game display mode** | **Borderless Windowed** (or Windowed) — see below |
| **Backend** | IsleWebControl backend running and reachable (default `127.0.0.1:8787`) |
| **Mod** | The UE4SS mod running on the server you're connected to |
| **Runtime** | WebView2 Runtime (preinstalled on current Windows 11; same dependency as the launcher's dashboard tab) |

### Borderless Windowed is a hard requirement

The overlay is an ordinary topmost window. It does **not** inject into the
game client — no DirectX swap-chain hook, no code in the game process. That's
a deliberate choice: the UE4SS mod injects into the *dedicated server*, which
is your own machine; doing the same to your game client would risk anti-cheat
action for no real benefit here.

The trade-off is the well-known one for every non-injecting overlay: in **true
Exclusive Fullscreen**, Windows lets the game's swap chain present without
compositing other windows on top, so the overlay will be invisible or flicker.
Set the game to **Borderless Windowed** and it works normally. This is not a
bug to be fixed short of injecting.

---

## First run

1. **Start the backend.** Easiest path is the launcher's **IsleWebControl** tab
   (Start Backend). The overlay does not start it and will just show
   `connecting...` until it's up.
2. **Launch `IsleOverlay.exe` once.** It writes a settings file with defaults
   and then has nothing useful to show — that's expected. Close it.
3. **Edit the settings file:**

   ```
   %LOCALAPPDATA%\IsleOverlay\overlay_settings.ini
   ```

   ```ini
   SteamId64=76561198000000000
   BackendHost=127.0.0.1
   BackendPort=8787
   AdminToken=isle_your-personal-overlay-token
   ToggleHudHotkey=Ctrl+Alt+H
   ToggleInteractiveHotkey=Ctrl+Alt+I
   ToggleFullscreenMapHotkey=Ctrl+Alt+M
   ```

4. **Start the game**, join the server, then start the overlay.

Settings live under `%LOCALAPPDATA%`, not next to the exe — unlike the
launcher's `launcher_settings.ini`, which belongs to a specific server install.
This is a personal client tool and follows you across servers.

### `SteamId64` — required

The overlay is deliberately **self-only**: it shows *your* stats, not the
roster. (Seeing everyone is the dashboard's job, and it keeps that job.) It
finds "you" by matching this ID against the online players in the same `/ws`
feed the dashboard consumes. Without it the HUD just reads
`SteamId64 not configured`.

Use your **SteamID64** (the 17-digit `7656119…` form), not a vanity URL name.
`steamid.io` or the launcher's player list will both give you it.

### `AdminToken` — now required

This used to be optional, needed only for the skin panel, because the backend's
read path was unauthenticated. It isn't any more: with player accounts, the
roster feed is scoped per-viewer and every read requires a caller. Without a
token the overlay's WebSocket is refused and the HUD sits at `connecting...`
forever.

The field takes either of two things:

- **Your personal overlay token** — what a player should use. Sign in at the
  dashboard, open the *Overlay token* panel on your own page, and create one.
  It carries *your* permissions: your own stats, your own position, your own
  colors, and nothing about anyone else.
- **The shared `ADMIN_TOKEN`** (the launcher's `WebControlAdminToken`) — the
  operator's own key. Grants admin. Don't hand this out; that's what personal
  tokens are for.

Only a hash of a personal token is stored, so a lost one is replaced, never
recovered. See `docs/accounts.md` in the mod repo.

---

## Hotkeys

Registered globally, so they fire while the game has focus.

| Default | Action |
|---|---|
| `Ctrl+Alt+H` | Show / hide the HUD and minimap |
| `Ctrl+Alt+I` | Interactive mode — makes the map clickable and shows the skin panel |
| `Ctrl+Alt+M` | Fullscreen map (forces interactive mode on while active) |

Defaults are `Ctrl+Alt+`-prefixed on purpose: The Isle binds bare and
single-modifier keys, so plain `H`/`M` or `Alt+M` would collide with gameplay.
Rebind in the settings file if you like — the parser accepts
`Ctrl`/`Alt`/`Shift`/`Win` plus a single letter or digit (`Ctrl+Shift+7`).
Function keys and named keys are not supported yet.

**If a binding is already taken by another app** (Discord, GeForce Experience,
an IME), `RegisterHotKey` fails and that action becomes unreachable — the
overlay has no window chrome, tray icon or menu to click instead. The overlay
tells you at startup with a single dialog listing the failed bindings and the
path to the settings file. Pick a different combination and restart it.

---

## The map needs two things you must supply

The minimap will render as an empty grey grid until both are done. Neither
ships in this repo.

**1. The map image.** `Assets/Maps/` here holds the stitched
`gateway-basemap.png` and its source tiles as reference/calibration material
only. It is **gitignored** — the tiles came from a community map site and
aren't ours to redistribute. The image the overlay actually loads is served by
the backend from the web project:

```
<the-isle-mod>/web/frontend/public/maps/gateway-basemap.jpg
```

(also gitignored, same reason). It must be the 8192×8192 stitched image;
`MAP_IMAGE_SIZE` in `mapCalibration.ts` assumes that.

**2. Calibration.** `web/frontend/src/api/mapCalibration.ts` currently ships
**placeholder reference points**. Until you replace them your marker will move
in the right *direction* but land in the wrong *place*. To calibrate: stand at
two easily-identifiable landmarks far apart (opposite corners of the map, not
two nearby spots), note each one's raw `pos` from the dashboard or
`events.ndjson`, find the same two spots' pixel coordinates on the 8192×8192
image, and put those two pairs into `REF_A` / `REF_B`. The transform is a plain
north-up affine fit — uniform scale and offset per axis, no rotation.

---

## How it works

Two borderless windows track the game window's position and size, and hide
themselves when the game isn't foreground:

- **`MainWindow`** — the stat HUD. Always click-through; it has nothing to click.
- **`MapWindow`** — the minimap, and the skin panel stacked below it. Leaves
  click-through only in interactive mode.

Each hosts a WebView2 pointed at `overlay.html?panel=hud|map` served by the
backend, so the HUD, map and skin editor are the **same React/TS code as the
dashboard** (`SkinEditor`, `colorConvert`, `client`, `styles.css` are shared
verbatim) rather than a second UI written in XAML. C# handles only what a web
runtime can't: window shaping, click-through, global hotkeys, window tracking.

Why *two* windows: `SetWindowRgn` takes a single rectangle, so one window can't
carve out two separate floating boxes with a real gap between them. The gap
between HUD and minimap shows the game because there is genuinely no window
there. See the class comments in `MapWindow.xaml.cs` and `WindowRegionService.cs`
— several of those comments record bugs that were confirmed live, not
speculation.

The C# side never guesses panel sizes: the page measures its own rendered
content with a `ResizeObserver` and posts the size across the WebView2
boundary, and the window region is set to exactly that. The constants in
`MainWindow`/`MapWindow` are placeholders for the moment before the first
report lands.

---

## Building

```powershell
dotnet build IsleServerLauncher.slnx
```

The frontend it loads is built separately in the mod repo:

```powershell
cd <the-isle-mod>\web\frontend
npm install
npm run build
```

The backend serves `dist/` statically, so a rebuild is picked up on the next
overlay launch — no C# rebuild needed for UI changes.

---

## Regression checklist

The overlay shares the backend with the dashboard and the launcher, so changes
here should be checked against those too. Verified at build level: the
dashboard and overlay compile to separate bundles with no overlay-only code
(leaflet, HUD, map) in the dashboard's chunks, `styles.css` changes are purely
additive, and no backend or mod file is touched by this project.

Verify by hand, with the server and game running:

- [ ] `dotnet build IsleServerLauncher.slnx` succeeds for both projects.
- [ ] Launcher starts, all tabs work, and the **IsleWebControl** tab's embedded
      dashboard still loads while the overlay is running.
- [ ] Dashboard in a browser still shows the full roster, and vitals/growth/
      mutation controls still work while the overlay is connected.
- [ ] Overlay HUD shows your own live stats and updates about once a second.
- [ ] Each hotkey works while the game has focus; a deliberately-conflicting
      binding produces the startup warning dialog rather than silence.
- [ ] Minimap marker tracks your movement; fullscreen map pans and zooms.
- [ ] Skin panel applies a change in-game, and the dashboard's own skin editor
      still works for the same player afterwards.
- [ ] Alt-tab out: both overlay windows hide, and don't sit on top of the
      desktop.
- [ ] Close the overlay mid-session: backend, dashboard and launcher are
      unaffected.

---

## Known limits

- Borderless Windowed / Windowed only (see above).
- Self-only by design — no roster view; use the dashboard for that.
- One game window; multi-monitor is fine, but the overlay follows whichever
  window `GameWindowTracker` finds.
- Hotkey parser handles modifiers plus one letter or digit only.
- No settings UI — the `.ini` is the settings UI.
