using System.Windows;
using IsleOverlay.Services;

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
        private GlobalHotkeyService? _hotkeys;
        private OverlayConfiguration _config = new();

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
                _mapWindow.Close();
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

            await Task.WhenAll(EnsureContentLoadedAsync(), _mapWindow.InitializeAsync(_config));

            // Reported after the content loads, not immediately after
            // registering: MessageBox.Show is modal and blocks this handler,
            // so warning first would leave both WebView2s un-navigated (two
            // blank windows over the game) behind the dialog until it's
            // dismissed.
            ReportHotkeyFailures(failedHotkeys);
        }

        /// <summary>Returns the bindings that could not be registered, for <see cref="ReportHotkeyFailures"/>.</summary>
        private List<string> RegisterConfiguredHotkeys()
        {
            var failed = new List<string>();
            if (_hotkeys == null) return failed;

            TryRegister(_config.ToggleHudHotkey, ToggleHudVisibility, "toggle HUD", failed);
            TryRegister(_config.ToggleInteractiveHotkey, () => SetInteractive(!_interactive), "toggle interactive mode", failed);
            TryRegister(_config.ToggleFullscreenMapHotkey, ToggleFullscreenMap, "toggle fullscreen map", failed);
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
        private async Task EnsureContentLoadedAsync()
        {
            try
            {
                await webOverlay.EnsureCoreWebView2Async(null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"IsleOverlay: WebView2 unavailable: {ex.Message}");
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

            _mapWindow.UpdateGameRect(gameRect);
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
        }
    }
}
