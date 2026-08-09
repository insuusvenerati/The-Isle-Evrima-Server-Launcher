using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace IsleOverlay.Services
{
    /// <summary>
    /// Locates the game client window and keeps the overlay aligned to it.
    ///
    /// Process name confirmed live (O0): TheIsleClient-Win64-Shipping.exe,
    /// window title "TheIsle" - distinct from the dedicated server's
    /// TheIsleServer-Win64-Shipping.exe. Process.GetProcessesByName takes the
    /// name WITHOUT the .exe extension.
    ///
    /// Two mechanisms, not one: SetWinEventHook on EVENT_SYSTEM_FOREGROUND
    /// gives immediate, event-driven show/hide when focus changes (no polling
    /// lag), but window move/resize doesn't reliably fire a matching event for
    /// every game engine, so a periodic GetWindowRect poll on a DispatcherTimer
    /// backstops that - and also re-discovers the process if the game wasn't
    /// running yet when the overlay started, or restarts.
    /// </summary>
    public class GameWindowTracker : IDisposable
    {
        private const string ProcessName = "TheIsleClient-Win64-Shipping";
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        private readonly DispatcherTimer _pollTimer;
        private readonly WinEventDelegate _winEventDelegate;
        private IntPtr _hook = IntPtr.Zero;

        private IntPtr _gameHwnd = IntPtr.Zero;
        private Rect _lastRect;
        private bool? _lastForeground;

        /// <summary>Fires when the tracked game window's screen bounds change.</summary>
        public event Action<Rect>? GameWindowChanged;

        /// <summary>Fires when the game window gains or loses OS foreground focus.</summary>
        public event Action<bool>? GameForegroundChanged;

        public GameWindowTracker()
        {
            _winEventDelegate = OnForegroundEvent;
            _pollTimer = new DispatcherTimer { Interval = PollInterval };
            _pollTimer.Tick += (_, _) => Poll();
        }

        public void Start()
        {
            _hook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT);
            _pollTimer.Start();
            Poll();
        }

        public void Stop()
        {
            _pollTimer.Stop();
            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }
        }

        private void Poll()
        {
            if (_gameHwnd == IntPtr.Zero || !IsWindowStillValid(_gameHwnd))
            {
                _gameHwnd = FindGameWindow();
            }

            if (_gameHwnd == IntPtr.Zero) return;

            if (GetWindowRect(_gameHwnd, out RECT r))
            {
                var rect = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                if (rect != _lastRect)
                {
                    _lastRect = rect;
                    GameWindowChanged?.Invoke(rect);
                }
            }

            bool isForeground = GetForegroundWindow() == _gameHwnd;
            if (_lastForeground != isForeground)
            {
                _lastForeground = isForeground;
                GameForegroundChanged?.Invoke(isForeground);
            }
        }

        private void OnForegroundEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_gameHwnd == IntPtr.Zero) return;
            bool isForeground = hwnd == _gameHwnd;
            if (_lastForeground != isForeground)
            {
                _lastForeground = isForeground;
                GameForegroundChanged?.Invoke(isForeground);
            }
        }

        private static IntPtr FindGameWindow()
        {
            var processes = Process.GetProcessesByName(ProcessName);
            foreach (var p in processes)
            {
                if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
            }
            return IntPtr.Zero;
        }

        private static bool IsWindowStillValid(IntPtr hwnd)
        {
            return GetWindowRect(hwnd, out _);
        }

        public void Dispose() => Stop();
    }
}
