using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace IsleOverlay.Services
{
    /// <summary>
    /// Toggles whether the overlay window accepts mouse input.
    ///
    /// The passive HUD (stats/minimap) needs to be click-through by default so
    /// it never steals a click meant for the game underneath it - WS_EX_TRANSPARENT
    /// makes the window invisible to hit-testing entirely, while it keeps
    /// rendering normally (WPF's AllowsTransparency already sets WS_EX_LAYERED,
    /// which this relies on). Interactive mode (panning the minimap, using the
    /// skin panel) clears that bit so the window can be clicked again.
    /// </summary>
    public static class ClickThroughService
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        public static void SetClickThrough(Window window, bool clickThrough)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            exStyle = clickThrough ? (exStyle | WS_EX_TRANSPARENT) : (exStyle & ~WS_EX_TRANSPARENT);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        }

        /// <summary>
        /// Permanently marks the window as unable to receive activation/focus
        /// (distinct from click-through, which only governs hit-testing).
        /// Without this, showing/re-showing a Topmost window (e.g. toggling
        /// Visibility in GameWindowTracker's foreground handler) can steal OS
        /// foreground focus from the game. GameWindowTracker then sees the
        /// foreground window's process as "not the game" and hides the
        /// overlay - which hands focus back to the game - which re-shows the
        /// overlay - repeat. That loop is what "flickering in and out" is:
        /// confirmed live, and exactly what the research doc flagged
        /// (WS_EX_NOACTIVATE) before this was ever wired up. Must be applied
        /// at SourceInitialized, before the window is first shown - unlike
        /// WS_EX_TRANSPARENT this bit is never toggled off again.
        /// </summary>
        public static void ApplyNoActivate(Window window)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE);
        }
    }
}
