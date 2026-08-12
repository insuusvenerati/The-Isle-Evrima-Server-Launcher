using System.IO;
using System.Text.RegularExpressions;

namespace IsleOverlay.Services
{
    /// <summary>
    /// Local settings for this overlay instance: which online player is "you",
    /// where to find the backend, and hotkey bindings. Stored per-user rather
    /// than next to the exe (unlike the launcher's launcher_settings.ini,
    /// which lives in the server folder) - this is a personal client tool, not
    /// tied to any one server install.
    /// </summary>
    public class OverlayConfiguration
    {
        public string SteamId64 { get; set; } = "";
        public string BackendHost { get; set; } = "127.0.0.1";
        public int BackendPort { get; set; } = 8787;

        /// <summary>
        /// Bearer token sent with every backend call. Named for the shared
        /// ADMIN_TOKEN it originally held, and it still accepts that, but the
        /// value a player should put here is their own personal overlay token
        /// (issued from their page in the dashboard), which carries only their
        /// own permissions.
        ///
        /// No longer optional: the backend's read path used to be open, so the
        /// HUD and map worked without any token and this was needed only for
        /// the skin panel. With player accounts every read is scoped to a
        /// caller, so an empty value now means the roster feed is refused and
        /// the HUD never populates.
        /// </summary>
        public string AdminToken { get; set; } = "";

        // Defaults chosen to avoid colliding with common game binds; changeable later.
        public string ToggleHudHotkey { get; set; } = "Ctrl+Alt+H";
        public string ToggleInteractiveHotkey { get; set; } = "Ctrl+Alt+I";
        public string ToggleFullscreenMapHotkey { get; set; } = "Ctrl+Alt+M";

        /// <summary>
        /// Quits the app. A hotkey as well as the tray menu because the
        /// overlay can end up covering things while the game holds focus, and
        /// reaching for the mouse to find a tray icon is the wrong move then.
        /// </summary>
        public string ExitHotkey { get; set; } = "Ctrl+Alt+Q";

        /// <summary>
        /// Where the bottom-right stat readouts sit, as a margin in pixels
        /// from the right and bottom edges of the game window.
        ///
        /// Configurable rather than fixed because the thing they sit beside -
        /// the game's own icon cluster - is drawn by the client at a position
        /// that moves with resolution and UI scale. We are anchoring to a
        /// corner and approximating, not reading where the game put its HUD,
        /// so the defaults below are a starting point to nudge rather than a
        /// figure that is right everywhere. See docs/reference/evrima-api.md
        /// on what a server-side mod cannot reach.
        /// </summary>
        public int ReadoutRightPx { get; set; } = 24;
        public int ReadoutBottomPx { get; set; } = 420;
    }

    public class OverlayConfigService
    {
        private readonly string _settingsPath;

        /// <summary>
        /// Where the settings file lives. Exposed because the overlay has no
        /// settings UI of its own - when something is misconfigured (an
        /// unset SteamID64, a hotkey another app already owns) the only
        /// useful thing to tell the user is the path to edit by hand.
        /// </summary>
        public string SettingsPath => _settingsPath;

        public OverlayConfigService()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "IsleOverlay");
            Directory.CreateDirectory(dir);
            _settingsPath = Path.Combine(dir, "overlay_settings.ini");
        }

        public OverlayConfiguration Load()
        {
            var config = new OverlayConfiguration();
            if (!File.Exists(_settingsPath))
            {
                // Write the defaults out on first run rather than returning
                // them in memory only. The overlay has no settings UI, so an
                // absent file gives the user nothing to edit and no hint that
                // SteamId64 is the one value they must fill in - a stub file
                // at a known path is the whole first-run configuration story.
                Save(config);
                return config;
            }

            string content = File.ReadAllText(_settingsPath);
            config.SteamId64 = GetValue(content, "SteamId64") ?? "";
            config.BackendHost = GetValue(content, "BackendHost") ?? "127.0.0.1";
            config.BackendPort = int.TryParse(GetValue(content, "BackendPort"), out int port) ? port : 8787;
            config.AdminToken = GetValue(content, "AdminToken") ?? "";
            config.ToggleHudHotkey = GetValue(content, "ToggleHudHotkey") ?? "Ctrl+Alt+H";
            config.ToggleInteractiveHotkey = GetValue(content, "ToggleInteractiveHotkey") ?? "Ctrl+Alt+I";
            config.ToggleFullscreenMapHotkey = GetValue(content, "ToggleFullscreenMapHotkey") ?? "Ctrl+Alt+M";
            config.ExitHotkey = GetValue(content, "ExitHotkey") ?? "Ctrl+Alt+Q";
            config.ReadoutRightPx = GetInt(content, "ReadoutRightPx", 24);
            config.ReadoutBottomPx = GetInt(content, "ReadoutBottomPx", 420);
            return config;
        }

        public void Save(OverlayConfiguration config)
        {
            var lines = new List<string>
            {
                $"SteamId64={config.SteamId64}",
                $"BackendHost={config.BackendHost}",
                $"BackendPort={config.BackendPort}",
                $"AdminToken={config.AdminToken}",
                $"ToggleHudHotkey={config.ToggleHudHotkey}",
                $"ToggleInteractiveHotkey={config.ToggleInteractiveHotkey}",
                $"ToggleFullscreenMapHotkey={config.ToggleFullscreenMapHotkey}",
                $"ExitHotkey={config.ExitHotkey}",
                $"ReadoutRightPx={config.ReadoutRightPx}",
                $"ReadoutBottomPx={config.ReadoutBottomPx}",
            };
            File.WriteAllLines(_settingsPath, lines);
        }

        private static string? GetValue(string content, string key)
        {
            var match = Regex.Match(content, $@"^{key}=""?([^""\r\n]*)""?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }

        /// <summary>
        /// Falls back to the default for a missing *or* unparseable value.
        /// These are hand-edited (there is no settings UI), so a typo should
        /// cost you that one setting rather than throw during startup.
        /// </summary>
        private static int GetInt(string content, string key, int fallback)
        {
            return int.TryParse(GetValue(content, key), out int value) ? value : fallback;
        }
    }
}
