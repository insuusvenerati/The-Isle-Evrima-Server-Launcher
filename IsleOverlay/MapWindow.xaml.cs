using System.Windows;
using IsleOverlay.Services;
using Microsoft.Web.WebView2.Core;

namespace IsleOverlay
{
    /// <summary>
    /// The minimap/fullscreen-map panel, plus the skin panel (O5) - as its
    /// own top-level window rather than a section of MainWindow. SetWindowRgn
    /// only supports a single rectangle per window (see WindowRegionService) -
    /// there's no way to carve two separate floating boxes with a real gap
    /// between them out of one window, so the HUD and the map each get their
    /// own window instead, positioned with an actual gap so the game itself
    /// shows through it.
    ///
    /// The skin panel lives here, stacked below the map, rather than on
    /// MainWindow below the HUD - MainWindow's own region is a fixed size, so
    /// growing it downward for the skin panel would have reached straight
    /// into this window's fixed on-screen position and the two windows would
    /// have fought over the same pixels (confirmed live: the map or the game
    /// showed through instead of the skin panel, depending on z-order).
    /// Growing this window's region instead only ever extends into space
    /// below the map that's already exclusively this window's.
    ///
    /// This window's own bounds always cover the full tracked game rect
    /// (same as MainWindow) - not just the small map's footprint - so its
    /// region can be widened to whatever's needed (skin panel, fullscreen
    /// map) without having to move/resize the window itself mid-session. The
    /// small everyday minimap position is achieved purely by where
    /// NormalRegion sits within that window, not by the window's own Left/Top.
    /// </summary>
    public partial class MapWindow : Window
    {
        // Vertical offset must clear MainWindow's own HUD region height plus
        // a visible gap, so the two panels read as separate boxes rather
        // than touching. Kept as a constant here (not measured live) to
        // match MainWindow.HudRegion's height - if that changes, this needs
        // to move with it.
        private const double TopOffset = 202; // MainWindow HUD height (190) + gap (12)

        // Placeholders only, used until the page's own size report arrives
        // (see OverlayApp.tsx's usePanelSizeRef / OnPanelSizeReported below) -
        // InteractiveRegion's guessed height was too short for the skin
        // panel's actual content and clipped it, confirmed live - a
        // hand-guessed constant is no longer the source of truth for the
        // real region, just what's shown for the brief window before
        // WebView2 finishes navigating and JS's first report lands.
        private static readonly Rect NormalRegion = new(0, TopOffset, 264, 224);
        private static readonly Rect InteractiveRegion = new(0, TopOffset, 290, 700);

        private bool _fullscreen;
        private bool _interactive;

        public MapWindow()
        {
            InitializeComponent();
            ShowInTaskbar = false;

            // Sensible default so the window exists somewhere sane even
            // before the game is found - set here, not in InitializeAsync,
            // because MainWindow starts GameWindowTracker before awaiting
            // InitializeAsync. If these lines ran there instead, a
            // fast-firing GameWindowChanged could call UpdateGameRect with
            // the correct position first, only for InitializeAsync's own
            // defaults to then stomp over it moments later - confirmed live
            // (MapWindow got stuck at this stale default while MainWindow,
            // which sets its defaults in its own constructor, tracked fine).
            Left = 100;
            Top = 100;
            Width = 480;
            Height = 480;

            SourceInitialized += (_, _) => ClickThroughService.ApplyNoActivate(this);
        }

        /// <param name="environment">
        /// Shared with MainWindow's own WebView2 - both controls must come
        /// from one environment because they share a user data folder. See
        /// MainWindow.OnLoaded for what went wrong when they didn't.
        /// </param>
        public async Task InitializeAsync(OverlayConfiguration config, CoreWebView2Environment environment)
        {
            Show();

            ApplyRegion();
            ClickThroughService.SetClickThrough(this, clickThrough: true);

            try
            {
                await webMap.EnsureCoreWebView2Async(environment);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "The overlay's map window could not start its web view.\n\n" + ex.Message,
                    "IsleOverlay",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            await webMap.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"localStorage.setItem('isle-overlay-steamid', {JsonStringLiteral(config.SteamId64)});" +
                $"localStorage.setItem('isle-admin-token', {JsonStringLiteral(config.AdminToken)});");

            webMap.CoreWebView2.WebMessageReceived += OnPanelSizeReported;

            // `top` lets OverlayApp align the map/skin content with where
            // this window's own region reveals it - see its
            // getPanelTopOffset comment for why that's needed at all.
            webMap.CoreWebView2.Navigate($"http://{config.BackendHost}:{config.BackendPort}/overlay.html?panel=map&top={(int)TopOffset}");
        }

        private static string JsonStringLiteral(string value)
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        /// <summary>
        /// The exact-fit counterpart to NormalRegion/InteractiveRegion's
        /// placeholders - see usePanelSizeRef's comment on the frontend side
        /// for why. Ignored during fullscreen: that region is driven by the
        /// window's own size (the whole point of fullscreen), not by content,
        /// and GameMap's fullscreen CSS (100vw/100vh) would otherwise just
        /// report the same size right back anyway.
        /// </summary>
        private void OnPanelSizeReported(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_fullscreen) return;
            if (WindowRegionService.TryParseSize(e.TryGetWebMessageAsString(), out Size size))
            {
                WindowRegionService.SetRegion(this, new Rect(0, TopOffset, size.Width, size.Height));
            }
        }

        /// <summary>
        /// Tracks the same game rect MainWindow does - both windows' bounds
        /// stay in lockstep, only their regions differ.
        /// </summary>
        public void UpdateGameRect(Rect gameRect)
        {
            Left = gameRect.Left;
            Top = gameRect.Top;
            Width = gameRect.Width;
            Height = gameRect.Height;

            if (_fullscreen)
            {
                WindowRegionService.SetRegion(this, new Rect(0, 0, ActualWidth, ActualHeight));
            }
        }

        private void ApplyRegion()
        {
            WindowRegionService.SetRegion(this, _fullscreen
                ? new Rect(0, 0, ActualWidth, ActualHeight)
                : (_interactive ? InteractiveRegion : NormalRegion));
        }

        /// <summary>
        /// Also the signal to the web content to surface the skin panel
        /// below the minimap (O5) - see OverlayApp's `panel === 'map'` branch.
        /// </summary>
        public void SetInteractive(bool interactive)
        {
            _interactive = interactive;
            ClickThroughService.SetClickThrough(this, clickThrough: !interactive);
            ApplyRegion();
            webMap.CoreWebView2?.PostWebMessageAsString(interactive ? "interactive-on" : "interactive-off");
        }

        public void SetFullscreen(bool fullscreen)
        {
            _fullscreen = fullscreen;
            ApplyRegion();
        }

        public void PostMessage(string message)
        {
            webMap.CoreWebView2?.PostWebMessageAsString(message);
        }
    }
}
