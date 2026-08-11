using System.Drawing;
using System.Windows.Forms;

namespace IsleOverlay.Services
{
    /// <summary>
    /// A notification-area icon whose only real job is to give the app a way
    /// to quit.
    ///
    /// Both overlay windows are WindowStyle=None, ShowInTaskbar=False,
    /// click-through and WS_EX_NOACTIVATE - deliberately, so they behave like
    /// a HUD rather than an app. The cost is that there is no close button, no
    /// taskbar button, no Alt+Tab entry and no menu anywhere, which left Task
    /// Manager as the only way to stop it. This is that missing affordance.
    ///
    /// Also surfaces the settings-file path, since the overlay has no settings
    /// UI and the file is the only way to change a SteamID64, token or hotkey.
    /// </summary>
    public sealed class TrayIconService : IDisposable
    {
        private readonly NotifyIcon _icon;

        public TrayIconService(string settingsPath, Action onExit, Action onToggleHud)
        {
            var menu = new ContextMenuStrip();

            // Named for what it does to the HUD, not "Show/Hide window" - the
            // user never thinks of this as a window.
            menu.Items.Add("Show / hide overlay", null, (_, _) => onToggleHud());
            menu.Items.Add(new ToolStripSeparator());

            ToolStripItem settings = menu.Items.Add("Open settings file", null, (_, _) =>
            {
                try
                {
                    // Explorer's /select, puts the file in view without
                    // guessing which editor should own an .ini.
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{settingsPath}\"",
                        UseShellExecute = true,
                    });
                }
                catch
                {
                    // Opening a folder is a convenience; failing to is not
                    // worth interrupting the user over.
                }
            });
            settings.ToolTipText = settingsPath;

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit IsleOverlay", null, (_, _) => onExit());

            _icon = new NotifyIcon
            {
                // The app's own icon if it has one, otherwise the generic
                // application icon - ExtractAssociatedIcon returns null for
                // an exe with no icon resource, and NotifyIcon with a null
                // Icon silently shows nothing at all, which would put us
                // right back at "no way to quit".
                Icon = TryLoadAppIcon() ?? SystemIcons.Application,
                Text = "IsleOverlay",
                Visible = true,
                ContextMenuStrip = menu,
            };

            _icon.DoubleClick += (_, _) => onToggleHud();
        }

        private static Icon? TryLoadAppIcon()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                return exe == null ? null : Icon.ExtractAssociatedIcon(exe);
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            // Without an explicit Visible=false the icon can linger in the
            // notification area until the user mouses over it.
            _icon.Visible = false;
            _icon.Dispose();
        }
    }
}
