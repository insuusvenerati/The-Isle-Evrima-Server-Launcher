using System.Windows;
using IsleOverlay.Services;
using Microsoft.Web.WebView2.Core;

namespace IsleOverlay
{
    /// <summary>
    /// The stat HUD panel (+ skin panel when interactive), and the app's
    /// coordinator: owns the game-window tracker, hotkeys, and config, and
    /// drives the separate MapWindow (see MapWindow.xaml.cs for why the map
    /// is its own window rather than a section of this one).
    /// </summary>
    public partial class MainWindow : Window
    {
        // Placeholder only, used until the page's own size report arrives
        // (see OverlayApp.tsx's usePanelSizeRef / OnHudSizeReported below) -
        // a hand-guessed constant like this is exactly what caused three
        // separate visible bugs already (wrong HUD height, misaligned map
        // content, a clipped skin panel), so it's no longer the source of
        // truth for the real region, just what's shown for the brief window
        // before WebView2 finishes navigating and JS's first report lands.
        private static readonly Rect HudRegion = new(0, 0, 290, 190);

        private readonly GameWindowTracker _tracker = new();
        private readonly OverlayConfigService _configService = new();
        private readonly MapWindow _mapWindow = new();

        // Passive corner panels. Built once the config is loaded, since their
        // query strings carry values from it - see BuildPanels.
        private PanelWindow? _shortcutsWindow;
        private PanelWindow? _readoutsWindow;
        private IEnumerable<PanelWindow> Panels =>
            new[] { _shortcutsWindow, _readoutsWindow }.Where(w => w != null)!;
        private GlobalHotkeyService? _hotkeys;
        private TrayIconService? _tray;
        private OverlayConfiguration _config = new();

        /// <summary>Last rect the tracker reported, for windows created after it started.</summary>
        private Rect? _lastGameRect;

        private bool _interactive;
        private bool _fullscreenMap;
        private bool _manuallyHidden;
        private bool _gameForeground;

        public MainWindow()
        {
            InitializeComponent();

            // Sensible default so the window is visible/testable even before the
            // game is running - GameWindowChanged repositions it once found.
            Left = 100;
            Top = 100;
            Width = 480;
            Height = 200;

            SourceInitialized += (_, _) => ClickThroughService.ApplyNoActivate(this);
            Loaded += OnLoaded;
            Closed += (_, _) =>
            {
                _tracker.Stop();
                _hotkeys?.Dispose();
                _tray?.Dispose();
                _mapWindow.Close();
                foreach (PanelWindow panel in Panels) panel.Close();
                // MapWindow is a second top-level window, so WPF's default
                // OnLastWindowClose shutdown mode would keep the process
                // alive if it outlived this one. Being explicit also covers
                // the tray "Exit" path, where nothing else would.
                Application.Current.Shutdown();
            };
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            WindowRegionService.SetRegion(this, HudRegion);
            // The HUD box has no clickable content of its own (stats +
            // meters only - the skin panel lives on MapWindow now, see its
            // comment), so unlike MapWindow it never needs to leave
            // click-through mode.
            ClickThroughService.SetClickThrough(this, clickThrough: true);

            _tracker.GameWindowChanged += OnGameWindowChanged;
            _tracker.GameForegroundChanged += OnGameForegroundChanged;
            _tracker.Start();

            _config = _configService.Load();

            _hotkeys = new GlobalHotkeyService(this);
            _hotkeys.Initialize();
            List<string> failedHotkeys = RegisterConfiguredHotkeys();

            // Created before the WebView2 work below, which can fail or hang:
            // the way to quit should exist even when the overlay itself never
            // manages to display anything.
            _tray = new TrayIconService(_configService.SettingsPath, Close, ToggleHudVisibility);

            // One environment, shared by both windows' WebView2 controls, and
            // initialised one after the other rather than concurrently.
            //
            // EnsureCoreWebView2Async(null) makes each control build its *own*
            // CoreWebView2Environment over the same default user data folder
            // (IsleOverlay.exe.WebView2). A single folder may only back one
            // environment, so two of them racing on it is a genuine conflict -
            // and it presented exactly as you'd expect a race to: fine in
            // Debug, but in a published Release build the HUD's WebView2
            // failed to create and its window sat there blank white while the
            // map window, having won the race, rendered normally.
            CoreWebView2Environment? environment = null;
            try
            {
                environment = await CoreWebView2Environment.CreateAsync();
            }
            catch (Exception ex)
            {
                ReportWebViewFailure(ex);
                return;
            }

            // Must be visible while its WebView2 is created, or the control
            // never establishes a rendering surface and the window shows the
            // WPF default white forever - the document loads and its JS runs
            // (it even reports its size back), so the only symptom is a blank
            // white box over the game.
            //
            // MapWindow and PanelWindow always got this right by accident:
            // both Show() as the first line of their own initialisers. This
            // window doesn't, and the tracker will already have hidden it if
            // the game isn't the foreground window when the overlay starts.
            // UpdateVisibility below puts it back under the tracker's control
            // once every WebView2 exists.
            Visibility = Visibility.Visible;

            await EnsureContentLoadedAsync(environment);
            await _mapWindow.InitializeAsync(_config, environment);

            BuildPanels();
            foreach (PanelWindow panel in Panels)
            {
                // Seeded with the tracker's last rect before loading: these
                // windows did not exist when it first fired, and it only
                // fires again when the game window actually changes.
                if (_lastGameRect is Rect rect) panel.UpdateGameRect(rect);
                await panel.InitializeAsync(_config, environment);
            }

            // MapWindow.InitializeAsync has to Show() to get its WebView2 to
            // render, but the tracker may already have decided both windows
            // should be hidden (game not foreground) while that was in flight -
            // leaving the map on screen over the desktop with no HUD beside it.
            // Reconcile once both are up.
            UpdateVisibility();

            // Reported after the content loads, not immediately after
            // registering: MessageBox.Show is modal and blocks this handler,
            // so warning first would leave both WebView2s un-navigated (two
            // blank windows over the game) behind the dialog until it's
            // dismissed.
            ReportHotkeyFailures(failedHotkeys);
        }

        /// <summary>
        /// Creates the passive corner panels. Each is the same PanelWindow
        /// differing only by query string, since the page decides what it
        /// draws and where; the config values they need are passed through
        /// rather than restated in the page.
        /// </summary>
        private void BuildPanels()
        {
            _shortcutsWindow = new PanelWindow(
                "panel=shortcuts"
                + $"&hud={Uri.EscapeDataString(_config.ToggleHudHotkey)}"
                + $"&interactive={Uri.EscapeDataString(_config.ToggleInteractiveHotkey)}"
                + $"&map={Uri.EscapeDataString(_config.ToggleFullscreenMapHotkey)}"
                + $"&exit={Uri.EscapeDataString(_config.ExitHotkey)}");

            _readoutsWindow = new PanelWindow(
                $"panel=readouts&right={_config.ReadoutRightPx}&bottom={_config.ReadoutBottomPx}");
        }

        /// <summary>Returns the bindings that could not be registered, for <see cref="ReportHotkeyFailures"/>.</summary>
        private List<string> RegisterConfiguredHotkeys()
        {
            var failed = new List<string>();
            if (_hotkeys == null) return failed;

            TryRegister(_config.ToggleHudHotkey, ToggleHudVisibility, "toggle HUD", failed);
            TryRegister(_config.ToggleInteractiveHotkey, () => SetInteractive(!_interactive), "toggle interactive mode", failed);
            TryRegister(_config.ToggleFullscreenMapHotkey, ToggleFullscreenMap, "toggle fullscreen map", failed);
            TryRegister(_config.ExitHotkey, Close, "quit the overlay", failed);
            return failed;
        }

        /// <summary>
        /// Failures are reported once, together, rather than per-key:
        /// RegisterHotKey fails when another running app already owns the
        /// combination, and that's usually one app grabbing several - three
        /// separate popups for one root cause would be worse than one
        /// listing all of them.
        /// </summary>
        private void ReportHotkeyFailures(List<string> failed)
        {
            if (failed.Count == 0) return;

            // A hotkey is the ONLY way to reach interactive mode and the
            // fullscreen map - this window is click-through with no chrome,
            // no taskbar entry and no menu. A silent Debug.WriteLine (which
            // doesn't exist in a Release build anyway) would leave the user
            // with a HUD that appears to have no other features at all,
            // rather than a fixable config collision.
            MessageBox.Show(
                "These overlay hotkeys could not be registered, most likely because another "
                + "running application already uses them:\n\n"
                + string.Join("\n", failed)
                + "\n\nThose actions are unavailable until you pick different bindings in:\n"
                + _configService.SettingsPath
                + "\n\nThe rest of the overlay works normally.",
                "IsleOverlay",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        private void TryRegister(string hotkeyString, Action action, string description, List<string> failed)
        {
            if (_hotkeys != null && !_hotkeys.Register(hotkeyString, action))
            {
                failed.Add($"  {hotkeyString}  ({description})");
            }
        }

        /// <summary>
        /// Same token-injection pattern as the launcher's dashboard tab
        /// (AddScriptToExecuteOnDocumentCreatedAsync, not ExecuteScriptAsync
        /// after navigation - the page's own React app reads localStorage on
        /// mount, before a post-navigation script would ever run) plus the
        /// overlay's own SteamId64 so OverlayApp knows which roster entry is you.
        /// </summary>
        private async Task EnsureContentLoadedAsync(CoreWebView2Environment environment)
        {
            try
            {
                await webOverlay.EnsureCoreWebView2Async(environment);
            }
            catch (Exception ex)
            {
                ReportWebViewFailure(ex);
                return;
            }

            await webOverlay.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"localStorage.setItem('isle-overlay-steamid', {JsonStringLiteral(_config.SteamId64)});" +
                $"localStorage.setItem('isle-admin-token', {JsonStringLiteral(_config.AdminToken)});");

            webOverlay.CoreWebView2.WebMessageReceived += OnHudSizeReported;
            webOverlay.CoreWebView2.Navigate($"http://{_config.BackendHost}:{_config.BackendPort}/overlay.html?panel=hud");
        }

        private static string JsonStringLiteral(string value)
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        /// <summary>
        /// Shown, not logged. This used to be a Debug.WriteLine, which does
        /// not exist in a Release build - so the one failure mode that leaves
        /// the overlay completely useless (no WebView2, therefore a blank
        /// white box over the game and nothing else) was also the one that
        /// gave the user no indication of what happened. Same reasoning as
        /// ReportHotkeyFailures.
        /// </summary>
        private static void ReportWebViewFailure(Exception ex)
        {
            MessageBox.Show(
                "The overlay could not start its web view, so it cannot display anything.\n\n"
                + ex.Message
                + "\n\nThe most likely cause is a missing WebView2 Runtime. It ships with "
                + "Windows 11, but can be installed from Microsoft's Evergreen WebView2 page.",
                "IsleOverlay",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        /// <summary>
        /// The exact-fit counterpart to HudRegion's placeholder - see
        /// usePanelSizeRef's comment on the frontend side for why.
        /// </summary>
        private void OnHudSizeReported(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (WindowRegionService.TryParseSize(e.TryGetWebMessageAsString(), out Size size))
            {
                WindowRegionService.SetRegion(this, new Rect(0, 0, size.Width, size.Height));
            }
        }

        private void OnGameWindowChanged(Rect gameRect)
        {
            // The window itself always matches the full game window - WebView2
            // needs that much room to render into. SetWindowRgn is what
            // actually limits what's visible to the small HUD corner;
            // resizing the window doesn't reset a previously-set region, it
            // stays anchored in the window's own coordinate space, so no
            // need to reapply it here.
            Left = gameRect.Left;
            Top = gameRect.Top;
            Width = gameRect.Width;
            Height = gameRect.Height;

            // Cached because the tracker only fires on *change*. The panels
            // are built after it starts, so if the game window happens not to
            // move again they would otherwise never learn the rect at all and
            // would sit at their constructor default - which is exactly what
            // happened: HUD and map filled the screen while both corner
            // panels anchored themselves inside a stale 480x480 box.
            _lastGameRect = gameRect;

            _mapWindow.UpdateGameRect(gameRect);
            foreach (PanelWindow panel in Panels) panel.UpdateGameRect(gameRect);
        }

        private void OnGameForegroundChanged(bool isForeground)
        {
            _gameForeground = isForeground;
            UpdateVisibility();
        }

        /// <summary>
        /// Three independent inputs decide visibility: the game must be
        /// foreground (don't cover the desktop when tabbed out), the user
        /// must not have manually hidden the HUD, and a fullscreen map view
        /// forces visible regardless (see ToggleFullscreenMap). Both windows
        /// always show/hide together.
        /// </summary>
        private void UpdateVisibility()
        {
            Visibility visibility = (_gameForeground || _fullscreenMap) && !_manuallyHidden
                ? Visibility.Visible
                : Visibility.Hidden;

            Visibility = visibility;
            _mapWindow.Visibility = visibility;
            foreach (PanelWindow panel in Panels) panel.Visibility = visibility;
        }

        private void ToggleHudVisibility()
        {
            _manuallyHidden = !_manuallyHidden;
            UpdateVisibility();
        }

        /// <summary>
        /// The fullscreen map is rendered by MapWindow's own web content
        /// (GameMap with fullscreen=true) filling that window - toggling it
        /// posts a message across its WebView2 boundary and widens its
        /// region to cover the whole tracked game rect instead of just the
        /// small minimap corner. Entering fullscreen forces interactive mode
        /// on (a click-through map can't be panned/zoomed); leaving it
        /// restores the passive regions on both windows.
        /// </summary>
        private void ToggleFullscreenMap()
        {
            _fullscreenMap = !_fullscreenMap;
            _mapWindow.SetFullscreen(_fullscreenMap);
            SetInteractive(_fullscreenMap);

            // Entering fullscreen is an explicit "show me the map" request -
            // it should win over a previous manual hide, not stay invisible
            // because of an unrelated earlier toggle.
            if (_fullscreenMap) _manuallyHidden = false;
            UpdateVisibility();

            _mapWindow.PostMessage("toggle-fullscreen-map");
        }

        /// <summary>
        /// Interactive mode only ever affects MapWindow - it owns both the
        /// map (pan/zoom) and the skin panel below it (O5), and its own
        /// click-through/region/web-message handling (see its SetInteractive).
        /// The HUD box has nothing to click, so MainWindow itself never
        /// leaves click-through mode.
        /// </summary>
        private void SetInteractive(bool interactive)
        {
            _interactive = interactive;
            _mapWindow.SetInteractive(interactive);
            // Informational only - it never becomes clickable (see its class
            // comment), it just labels the current mode.
            foreach (PanelWindow panel in Panels) panel.PostMessage(interactive ? "interactive-on" : "interactive-off");
        }
    }
}
