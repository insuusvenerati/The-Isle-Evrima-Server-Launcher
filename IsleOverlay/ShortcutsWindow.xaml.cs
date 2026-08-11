using System.Windows;
using IsleOverlay.Services;
using Microsoft.Web.WebView2.Core;

namespace IsleOverlay
{
    /// <summary>
    /// The bottom-left hotkey cluster, as its own top-level window.
    ///
    /// A third window rather than part of an existing one for the same reason
    /// the map is separate: SetWindowRgn takes a single rectangle per window
    /// (see WindowRegionService), so an element in a different screen corner
    /// cannot share a region with the HUD's top-left box without the
    /// rectangle between them swallowing the game.
    ///
    /// Unlike MapWindow this never becomes interactive. It is informational -
    /// it says what the hotkeys do - and a panel sitting permanently over the
    /// bottom-left of the screen is exactly the wrong thing to have eating
    /// clicks, so it stays click-through in every mode.
    ///
    /// Placement comes from the page: the content pins itself bottom-left in
    /// CSS and reports its rect, and this window shapes itself to match. That
    /// keeps one source of truth for where it sits, instead of the offset
    /// constant MapWindow still has to agree with its own content.
    /// </summary>
    public partial class ShortcutsWindow : Window
    {
        public ShortcutsWindow()
        {
            InitializeComponent();
            ShowInTaskbar = false;

            // Same reasoning as MapWindow: defaults belong in the constructor,
            // because GameWindowTracker can fire before an async initializer
            // finishes and its defaults would then stomp the real position.
            Left = 100;
            Top = 100;
            Width = 480;
            Height = 480;

            SourceInitialized += (_, _) => ClickThroughService.ApplyNoActivate(this);
        }

        public async Task InitializeAsync(OverlayConfiguration config, CoreWebView2Environment environment)
        {
            Show();

            // Nothing visible until the page reports where it drew itself -
            // better than flashing a placeholder box in the wrong corner.
            WindowRegionService.SetRegion(this, new Rect(0, 0, 0, 0));
            ClickThroughService.SetClickThrough(this, clickThrough: true);

            try
            {
                await webShortcuts.EnsureCoreWebView2Async(environment);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"IsleOverlay: shortcuts WebView2 unavailable: {ex.Message}");
                return;
            }

            webShortcuts.CoreWebView2.WebMessageReceived += OnRectReported;

            // The bindings actually in force are passed through, so a rebound
            // key is what gets displayed rather than the default it replaced.
            var query = new System.Text.StringBuilder("panel=shortcuts");
            query.Append("&hud=").Append(Uri.EscapeDataString(config.ToggleHudHotkey));
            query.Append("&interactive=").Append(Uri.EscapeDataString(config.ToggleInteractiveHotkey));
            query.Append("&map=").Append(Uri.EscapeDataString(config.ToggleFullscreenMapHotkey));
            query.Append("&exit=").Append(Uri.EscapeDataString(config.ExitHotkey));

            webShortcuts.CoreWebView2.Navigate(
                $"http://{config.BackendHost}:{config.BackendPort}/overlay.html?{query}");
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
            // The region follows from the page's next report: resizing the
            // window moves where "bottom-left" is, and the page's own
            // ResizeObserver fires on that reflow.
        }

        public void PostMessage(string message)
        {
            webShortcuts.CoreWebView2?.PostWebMessageAsString(message);
        }
    }
}
