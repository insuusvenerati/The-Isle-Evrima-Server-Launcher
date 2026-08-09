using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace IsleOverlay.Services
{
    /// <summary>
    /// Shapes the window to exactly the area its visible content occupies,
    /// instead of relying on transparency compositing.
    ///
    /// This exists because neither of the two normal approaches works with
    /// WebView2 here: WPF's AllowsTransparency doesn't composite the standard
    /// WebView2 XAML control (an HWND-based "airspace" control) at all -
    /// content renders blank. And OS-level color-key transparency
    /// (WS_EX_LAYERED) gets synchronously reverted by WPF's own window-style
    /// management before it ever takes effect (confirmed live: SetWindowLong
    /// reports success, an immediate readback shows the bit gone again, and
    /// this held true across 40 retries over 6 seconds - not a one-time
    /// transition, something actively fights it).
    ///
    /// WebView2's Composition Hosting mode (CoreWebView2CompositionController
    /// + DirectComposition) was also tried, since it's specifically designed
    /// to solve this exact transparency problem - it does correctly render
    /// content, but the game behind the window stayed solid black regardless
    /// of DefaultBackgroundColor(alpha=0) and DwmExtendFrameIntoClientArea,
    /// confirmed live both via screenshot and the user's own eyes. Abandoned
    /// rather than keep chasing an unknown remaining piece.
    ///
    /// SetWindowRgn sidesteps the airspace problem entirely without needing
    /// real transparency: it doesn't touch ExStyle or DWM compositing at
    /// all, it defines the window's actual physical shape. Outside that
    /// shape, there is no window there for the OS to render - the desktop/
    /// game shows through natively.
    ///
    /// One rectangle only, deliberately - a CombineRgn union of multiple
    /// simple rects (tried to avoid covering the gap between two separate
    /// panels as opaque dead space) reproducibly broke WebView2 rendering
    /// entirely, showing solid white instead of content, with no rounding
    /// involved either. A single CreateRectRgn call is the one thing
    /// confirmed to work reliably; the app's panels are laid out flush
    /// against each other (see styles.css) specifically so one rectangle can
    /// wrap all of them with no internal dead space.
    /// </summary>
    public static class WindowRegionService
    {
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        /// <summary>
        /// `bounds` is in this window's device-independent units (the same
        /// units as Width/Height/Margin in XAML) - converted to the physical
        /// pixels SetWindowRgn needs using this window's actual DPI, so the
        /// clickable/visible area lines up correctly on non-100%-scaled displays.
        /// </summary>
        public static void SetRegion(Window window, Rect bounds)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            DpiScale dpi = VisualTreeHelper.GetDpi(window);

            IntPtr region = CreateRectRgn(
                (int)(bounds.Left * dpi.DpiScaleX),
                (int)(bounds.Top * dpi.DpiScaleY),
                (int)(bounds.Right * dpi.DpiScaleX),
                (int)(bounds.Bottom * dpi.DpiScaleY));

            // SetWindowRgn takes ownership of the region handle - the system
            // deletes it (or the one it replaces) on its own; do not call
            // DeleteObject on it.
            SetWindowRgn(hwnd, region, true);
        }

        /// <summary>
        /// Parses the `{"width":..,"height":..}` string OverlayApp.tsx's
        /// usePanelSizeRef posts back across the WebView2 boundary (see its
        /// comment) - shared by MainWindow's and MapWindow's own
        /// WebMessageReceived handlers rather than duplicated in both.
        /// </summary>
        public static bool TryParseSize(string? json, out Size size)
        {
            size = default;
            if (json == null) return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                size = new Size(doc.RootElement.GetProperty("width").GetDouble(), doc.RootElement.GetProperty("height").GetDouble());
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"IsleOverlay: bad panel-size message '{json}': {ex.Message}");
                return false;
            }
        }
    }
}
