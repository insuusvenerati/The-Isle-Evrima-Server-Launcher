using System.Windows;
using IsleOverlay.Services;
using Microsoft.Web.WebView2.Core;

namespace IsleOverlay
{
    /// <summary>
    /// A passive, self-placing overlay panel.
    ///
    /// Every corner of the screen needs its own window here: SetWindowRgn
    /// takes a single rectangle per window (see WindowRegionService), so two
    /// panels in different corners cannot share one, or the rectangle
    /// spanning them would swallow the game in between. Rather than write
    /// that window a third and fourth time, this is the generic version -
    /// the page decides where it draws (plain CSS) and reports its rect, and
    /// this window shapes itself to match.
    ///
    /// "Passive" is the defining constraint: these never accept input, in any
    /// mode. A panel parked over a screen corner is exactly the wrong thing
    /// to have eating clicks meant for the game, and both current users (the
    /// hotkey cluster, the stat readouts) are read-only by nature. Anything
    /// that needs to be clicked belongs on MapWindow's dashboard instead.
    /// </summary>
    public partial class PanelWindow : Window
    {
        private readonly string _query;

        /// <param name="query">
        /// Query string for overlay.html, without the leading '?'. Carries
        /// both the panel name and whatever that panel needs (hotkey
        /// bindings, corner margins) so the page never restates values the
        /// config already owns.
        /// </param>
        public PanelWindow(string query)
        {
            InitializeComponent();
            _query = query;
            ShowInTaskbar = false;

            // Defaults belong here, not in InitializeAsync: GameWindowTracker
            // can fire before an async initializer finishes, and its defaults
            // would then stomp the real position (this cost a debugging round
            // on MapWindow).
            Left = 100;
            Top = 100;
            Width = 480;
            Height = 480;

            SourceInitialized += (_, _) => ClickThroughService.ApplyNoActivate(this);
        }

        public async Task InitializeAsync(OverlayConfiguration config, CoreWebView2Environment environment)
        {
            Show();

            // Empty until the page says where it drew itself - better than
            // flashing a placeholder box in the wrong corner while it loads.
            WindowRegionService.SetRegion(this, new Rect(0, 0, 0, 0));
            ClickThroughService.SetClickThrough(this, clickThrough: true);

            try
            {
                await webPanel.EnsureCoreWebView2Async(environment);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"IsleOverlay: panel WebView2 unavailable ({_query}): {ex.Message}");
                return;
            }

            await webPanel.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"localStorage.setItem('isle-overlay-steamid', {JsonStringLiteral(config.SteamId64)});" +
                $"localStorage.setItem('isle-admin-token', {JsonStringLiteral(config.AdminToken)});");

            webPanel.CoreWebView2.WebMessageReceived += OnRectReported;
            webPanel.CoreWebView2.Navigate(
                $"http://{config.BackendHost}:{config.BackendPort}/overlay.html?{_query}");
        }

        private static string JsonStringLiteral(string value)
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private void OnRectReported(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (WindowRegionService.TryParseRect(e.TryGetWebMessageAsString(), out Rect rect))
            {
                WindowRegionService.SetRegion(this, rect);
            }
        }

        public void UpdateGameRect(Rect gameRect)
        {
            Left = gameRect.Left;
            Top = gameRect.Top;
            Width = gameRect.Width;
            Height = gameRect.Height;
            // No region update here: resizing moves where the page's own
            // corner anchors land, and its ResizeObserver reports the new
            // rect off the resulting reflow.
        }

        public void PostMessage(string message)
        {
            webPanel.CoreWebView2?.PostWebMessageAsString(message);
        }
    }
}
