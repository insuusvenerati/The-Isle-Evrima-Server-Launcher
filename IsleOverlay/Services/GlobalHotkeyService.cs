using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace IsleOverlay.Services
{
    /// <summary>
    /// Registers hotkeys that fire even while the game window has OS focus.
    /// A normal WPF KeyDown handler only fires when this window itself has
    /// focus, which it usually won't while the user is playing - RegisterHotKey
    /// is the actual OS-level global hotkey mechanism; there is no managed
    /// .NET API for it, hence the P/Invoke.
    /// </summary>
    public class GlobalHotkeyService : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_WIN = 0x0008;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly Window _window;
        private HwndSource? _source;
        private readonly Dictionary<int, Action> _handlers = new();
        private int _nextId = 1;

        public GlobalHotkeyService(Window window)
        {
            _window = window;
        }

        /// <summary>Call once the window's handle exists (e.g. from Loaded).</summary>
        public void Initialize()
        {
            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            _source = HwndSource.FromHwnd(hwnd);
            _source?.AddHook(WndProc);
        }

        /// <summary>
        /// Registers a hotkey like "Ctrl+Alt+H". Returns false (does not throw)
        /// if the string is malformed or another application already owns that
        /// combination - callers should surface that rather than assume success.
        /// </summary>
        public bool Register(string hotkeyString, Action onPressed)
        {
            if (!TryParse(hotkeyString, out uint modifiers, out uint vk)) return false;

            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            int id = _nextId++;
            if (!RegisterHotKey(hwnd, id, modifiers, vk)) return false;

            _handlers[id] = onPressed;
            return true;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && _handlers.TryGetValue(wParam.ToInt32(), out var action))
            {
                action();
                handled = true;
            }
            return IntPtr.Zero;
        }

        private static bool TryParse(string hotkey, out uint modifiers, out uint vk)
        {
            modifiers = 0;
            vk = 0;

            string[] parts = hotkey.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                modifiers |= parts[i].ToLowerInvariant() switch
                {
                    "ctrl" or "control" => MOD_CONTROL,
                    "alt" => MOD_ALT,
                    "shift" => MOD_SHIFT,
                    "win" or "windows" => MOD_WIN,
                    _ => 0,
                };
            }

            string key = parts[^1].ToUpperInvariant();
            // VK codes for '0'-'9' and 'A'-'Z' match their ASCII values, which
            // covers every default hotkey this app ships - extend here if a
            // function key or other named key is ever needed.
            if (key.Length == 1 && (char.IsAsciiLetterUpper(key[0]) || char.IsAsciiDigit(key[0])))
            {
                vk = key[0];
                return modifiers != 0;
            }

            return false;
        }

        public void Dispose()
        {
            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            foreach (int id in _handlers.Keys)
            {
                UnregisterHotKey(hwnd, id);
            }
            _handlers.Clear();

            _source?.RemoveHook(WndProc);
            _source = null;
        }
    }
}
