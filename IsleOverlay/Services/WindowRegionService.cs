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
        /// Parses the `{"x":..,"y":..,"width":..,"height":..}` string
        /// OverlayApp.tsx's usePanelSizeRef posts back across the WebView2
        /// boundary (see its comment) - shared by every overlay window's
        /// WebMessageReceived handler rather than duplicated in each.
        /// </summary>
        public static bool TryParseSize(string? json, out Size size)
        {
            size = default;
            if (!TryParseRect(json, out Rect rect)) return false;
            size = new Size(rect.Width, rect.Height);
            return true;
        }

        /// <summary>
        /// The full reported rect, position included. A panel that places
        /// itself with CSS (the shortcut cluster pins itself bottom-left) can
        /// be mirrored exactly, instead of both sides having to agree on an
        /// offset constant - getting that agreement wrong is what previously
        /// left the map's region revealing a slice of page its content wasn't
        /// drawn in.
        /// </summary>
        public static bool TryParseRect(string? json, out Rect rect)
        {
            rect = default;
            if (json == null) return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                // x/y are newer than width/height; default them so an older
                // page build still yields a usable top-left rect.
                double x = root.TryGetProperty("x", out JsonElement xe) ? xe.GetDouble() : 0;
                double y = root.TryGetProperty("y", out JsonElement ye) ? ye.GetDouble() : 0;
                rect = new Rect(x, y, root.GetProperty("width").GetDouble(), root.GetProperty("height").GetDouble());
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"IsleOverlay: bad panel-rect message '{json}': {ex.Message}");
                return false;
            }
        }
    }
}
