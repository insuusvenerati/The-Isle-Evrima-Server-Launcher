using IsleServerLauncher.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;

namespace IsleServerLauncher
{
    public partial class MainWindow : Window
    // IsleWebControl handlers: mod deployment, status, backend lifecycle, embedded dashboard
    {
        private static readonly Brush StatusGood = Brushes.LimeGreen;
        private static readonly Brush StatusWarn = Brushes.Orange;
        private static readonly Brush StatusBad = Brushes.OrangeRed;

        // Tracks whether we've navigated the current WebView2 session to the
        // dashboard - reset to false whenever the backend goes down, so a
        // restart (which may carry a freshly-generated token) gets a fresh
        // navigation + token injection rather than silently reusing a stale one.
        private bool _dashboardNavigatedThisSession = false;
        // Sticky: once WebView2 Runtime is confirmed missing, stop retrying
        // every health tick - EnsureCoreWebView2Async's failure mode doesn't
        // change until the user installs the runtime and relaunches.
        private bool _webView2RuntimeUnavailable = false;

        /// <summary>
        /// Re-derives the UE4SS/mod status indicators from disk - never
        /// cached, so the panel can't drift from what's actually
        /// installed/deployed. Safe to call from anywhere. Backend status is
        /// handled separately by WebControlHealthTimer_Tick, since it requires
        /// an async health probe rather than a disk check - call that directly
        /// for an immediate backend-status refresh.
        /// </summary>
        private void RefreshWebControlStatus()
        {
            bool ue4ssInstalled = _isleWebControlService.IsUe4ssInstalled();
            SetStatusIndicator(elUe4ssStatus, txtUe4ssStatus, ue4ssInstalled,
                "UE4SS: installed", "UE4SS: not installed");

            var (deployed, lastDeployedUtc) = _isleWebControlService.GetModDeploymentStatus();
            string modText = deployed
                ? $"Mod: deployed (last {lastDeployedUtc!.Value.ToLocalTime():g})"
                : "Mod: not deployed";
            SetStatusIndicator(elModStatus, txtModStatus, deployed, modText, modText);

            WebControlHealthTimer_Tick(this, EventArgs.Empty);
        }

        private static void SetStatusIndicator(Ellipse dot, System.Windows.Controls.TextBlock label, bool ok, string okText, string badText)
        {
            dot.Fill = ok ? StatusGood : StatusBad;
            label.Text = ok ? okText : badText;
        }

        /// <summary>
        /// Polls the backend's health directly rather than only checking
        /// IsBackendRunning - a backend started by a previous launcher session
        /// (closing the launcher does not stop it) has no Process handle in
        /// this instance, but is still real and shouldn't display as "stopped".
        /// Distinguishes: not responding (red), responding but mod not
        /// reporting (orange - e.g. game server not up yet), fully healthy
        /// (green, with player count).
        /// </summary>
        private async void WebControlHealthTimer_Tick(object? sender, EventArgs e)
        {
            var health = await _isleWebControlService.GetHealthAsync(_webControlPort);
            bool respondingButNotOurs = health != null && !_isleWebControlService.IsBackendRunning;

            btnStartBackend.IsEnabled = health == null;
            btnStopBackend.IsEnabled = _isleWebControlService.IsBackendRunning;
            btnOpenDashboard.IsEnabled = health != null;

            if (health == null)
            {
                elBackendStatus.Fill = StatusBad;
                txtBackendStatus.Text = "Backend: stopped";
                ResetDashboardPanel("Start the backend to load the dashboard.");
                return;
            }

            string suffix = respondingButNotOurs ? " [external]" : "";
            if (health.ModAlive)
            {
                elBackendStatus.Fill = StatusGood;
                txtBackendStatus.Text = $"Backend: running ({health.Players} player(s), mod live){suffix}";
            }
            else
            {
                elBackendStatus.Fill = StatusWarn;
                txtBackendStatus.Text = $"Backend: running (no data from mod - is the server up?){suffix}";
            }

            await EnsureDashboardEmbeddedAsync();
        }

        internal void btnBrowseWebControlRepo_Click(object sender, RoutedEventArgs e)
        {
            using var dialog = new Forms.FolderBrowserDialog
            {
                Description = "Select the-isle-mod repo folder",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
                SelectedPath = Directory.Exists(txtWebControlRepoPath.Text) ? txtWebControlRepoPath.Text : ""
            };

            if (dialog.ShowDialog() == Forms.DialogResult.OK)
            {
                txtWebControlRepoPath.Text = dialog.SelectedPath;
            }
        }

        internal void txtWebControlRepoPath_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_isLoadingConfig) return;
            _isleWebControlService.RepoPath = txtWebControlRepoPath.Text?.Trim() ?? "";
            RefreshWebControlStatus();
        }

        internal async void btnInstallUe4ss_Click(object sender, RoutedEventArgs e)
        {
            if (!_isleWebControlService.IsRepoPathValid())
            {
                MessageBox.Show(
                    "The repo path doesn't contain deploy\\install-ue4ss.ps1 / deploy\\deploy-mod.ps1.\nCheck the path above.",
                    "Repo Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var running = Process.GetProcessesByName("TheIsleServer-Win64-Shipping");
            if (running.Length > 0)
            {
                var confirm = MessageBox.Show(
                    "The server is currently running. Installing UE4SS requires the server to be stopped first (it locks the Binaries\\Win64 folder).\n\nStop the server now?",
                    "Server Running", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;

                await GracefulShutdownAsync(restartAfter: false);
            }

            btnInstallUe4ss.IsEnabled = false;
            AppendWebControlLog("Installing UE4SS...");
            try
            {
                var result = await _isleWebControlService.InstallUe4ssAsync();
                AppendWebControlLog(result.Output);
                AppendWebControlLog(result.Success ? "Install UE4SS: done." : $"Install UE4SS: failed (exit {result.ExitCode}).");
                if (!result.Success)
                {
                    MessageBox.Show($"UE4SS install failed:\n\n{result.Output}", "Install Failed",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                btnInstallUe4ss.IsEnabled = true;
                RefreshWebControlStatus();
            }
        }

        internal async void btnDeployMod_Click(object sender, RoutedEventArgs e) => await DeployModAsync(reload: false);

        internal async void btnDeployModReload_Click(object sender, RoutedEventArgs e) => await DeployModAsync(reload: true);

        private async System.Threading.Tasks.Task DeployModAsync(bool reload)
        {
            if (!_isleWebControlService.IsRepoPathValid())
            {
                MessageBox.Show(
                    "The repo path doesn't contain deploy\\install-ue4ss.ps1 / deploy\\deploy-mod.ps1.\nCheck the path above.",
                    "Repo Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!_isleWebControlService.IsUe4ssInstalled())
            {
                var confirm = MessageBox.Show(
                    "UE4SS doesn't appear to be installed yet. Deploying the mod now will copy files into a Mods folder that UE4SS won't load.\n\nDeploy anyway?",
                    "UE4SS Not Installed", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }

            btnDeployMod.IsEnabled = false;
            btnDeployModReload.IsEnabled = false;
            AppendWebControlLog(reload ? "Deploying mod (with hot reload)..." : "Deploying mod...");
            try
            {
                var result = await _isleWebControlService.DeployModAsync(reload);
                AppendWebControlLog(result.Output);
                AppendWebControlLog(result.Success ? "Deploy: done." : $"Deploy: failed (exit {result.ExitCode}).");
                if (!result.Success)
                {
                    MessageBox.Show($"Mod deploy failed:\n\n{result.Output}", "Deploy Failed",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                btnDeployMod.IsEnabled = true;
                btnDeployModReload.IsEnabled = true;
                RefreshWebControlStatus();
            }
        }

        internal async void btnStartBackend_Click(object sender, RoutedEventArgs e)
        {
            // Lazily generate the admin token on first start rather than at
            // launcher boot, so a user who never touches this feature never
            // gets a token written to their settings file.
            if (string.IsNullOrWhiteSpace(_webControlAdminToken))
            {
                _webControlAdminToken = IsleWebControlService.GenerateAdminToken();
                AppendWebControlLog("Generated a new admin token and saved it to launcher settings.");
                SaveSettings(silent: true);
            }

            btnStartBackend.IsEnabled = false;
            AppendWebControlLog("Starting backend...");
            try
            {
                var result = await _isleWebControlService.StartBackendAsync(_webControlPort, _webControlAdminToken, _webControlAdminSteamIds);
                AppendWebControlLog(result.Output);
                if (!result.Success)
                {
                    MessageBox.Show($"Backend failed to start:\n\n{result.Output}", "Start Failed",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                RefreshWebControlStatus();
            }
        }

        internal void btnStopBackend_Click(object sender, RoutedEventArgs e)
        {
            _isleWebControlService.StopBackend();
            AppendWebControlLog("Backend stopped.");
            RefreshWebControlStatus();
        }

        internal void btnOpenDashboard_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = $"http://127.0.0.1:{_webControlPort}",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to open dashboard: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal void chkWebControlAutoStart_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingConfig) return;
            _webControlAutoStart = chkWebControlAutoStart.IsChecked == true;
        }

        /// <summary>
        /// Reacts to the game server transitioning to Running when
        /// "auto-start with server" is enabled. Subscribed alongside the
        /// existing OnServerStateChanged in the constructor.
        /// </summary>
        private async void OnServerStateChangedForWebControl(object? sender, ServerState state)
        {
            if (state != ServerState.Running) return;
            if (!_webControlAutoStart) return;
            if (_isleWebControlService.IsBackendRunning) return;

            AppendWebControlLog("Server started - auto-starting backend...");
            await Dispatcher.InvokeAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(_webControlAdminToken))
                {
                    _webControlAdminToken = IsleWebControlService.GenerateAdminToken();
                    SaveSettings(silent: true);
                }
                var result = await _isleWebControlService.StartBackendAsync(_webControlPort, _webControlAdminToken, _webControlAdminSteamIds);
                AppendWebControlLog(result.Output);
                RefreshWebControlStatus();
            });
        }

        // ==========================================
        // EMBEDDED DASHBOARD (WebView2)
        // ==========================================

        private void ResetDashboardPanel(string message)
        {
            _dashboardNavigatedThisSession = false;
            webDashboard.Visibility = Visibility.Collapsed;
            pnlDashboardPlaceholder.Visibility = Visibility.Visible;
            txtDashboardPlaceholder.Text = message;
        }

        /// <summary>
        /// Navigates the embedded WebView2 to the dashboard once the backend is
        /// responding, injecting the admin token via
        /// AddScriptToExecuteOnDocumentCreatedAsync - NOT ExecuteScriptAsync
        /// after NavigationCompleted. That first version looked correct but
        /// injected the token after the page's own React app had already read
        /// (and cached in component state) an empty localStorage value on
        /// mount, so the token field kept showing "required for edits" despite
        /// localStorage genuinely holding the value underneath. Scripts added
        /// this way run before any page script, on this navigation and every
        /// one after it, so the token is present when the app's own startup
        /// code reads it. Still never passed as a URL query parameter (query
        /// strings can end up in browser history / logs).
        ///
        /// Safe to call every health tick - no-ops immediately once already
        /// navigated this session, and the runtime-missing case is sticky so
        /// it only attempts EnsureCoreWebView2Async once per launcher run.
        /// </summary>
        private async Task EnsureDashboardEmbeddedAsync()
        {
            if (_dashboardNavigatedThisSession || _webView2RuntimeUnavailable) return;

            try
            {
                await webDashboard.EnsureCoreWebView2Async(null);
            }
            catch (Exception ex)
            {
                _webView2RuntimeUnavailable = true;
                _logger.Warning($"WebView2 Runtime unavailable, falling back to 'Open Dashboard in Browser': {ex.Message}");
                ResetDashboardPanel(
                    "Microsoft Edge WebView2 Runtime isn't installed, so the dashboard can't be embedded here.\n\n" +
                    "Use \"Open Dashboard in Browser\" instead, or install the WebView2 Runtime from Microsoft and restart the launcher.");
                return;
            }

            await webDashboard.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"localStorage.setItem('isle-admin-token', {JsonStringLiteral(_webControlAdminToken)});");

            pnlDashboardPlaceholder.Visibility = Visibility.Collapsed;
            webDashboard.Visibility = Visibility.Visible;
            webDashboard.CoreWebView2.Navigate($"http://127.0.0.1:{_webControlPort}");
            _dashboardNavigatedThisSession = true;
        }

        /// <summary>Minimal JSON string escaping for the token injected into ExecuteScriptAsync.</summary>
        private static string JsonStringLiteral(string value)
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private void AppendWebControlLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            txtWebControlLog.AppendText($"[{timestamp}] {message}{Environment.NewLine}");
            txtWebControlLog.ScrollToEnd();
        }

        // ==========================================
        // MOD LOG TAIL (UE4SS.log, filtered to [IsleWebControl] lines)
        // ==========================================

        private string WebControlUe4ssLogPath =>
            System.IO.Path.Combine(_serverFolder, "TheIsle", "Binaries", "Win64", "ue4ss", "UE4SS.log");

        /// <summary>
        /// Starts from the current end of UE4SS.log (not from the top) so a
        /// long-running server's history doesn't get dumped into the log box on
        /// every launcher start - same reasoning as the chat monitor's
        /// LoadRecentChatHistory/_lastChatPosition split, simplified since
        /// there's no need for a "recent history" backfill here.
        /// </summary>
        private void InitializeWebControlLogTail()
        {
            try
            {
                if (File.Exists(WebControlUe4ssLogPath))
                {
                    _webControlLogPosition = new FileInfo(WebControlUe4ssLogPath).Length;
                }
            }
            catch (Exception ex)
            {
                _logger.Warning($"Failed to initialize web control log tail position: {ex.Message}");
            }

            _webControlLogTailTimer = new System.Windows.Threading.DispatcherTimer();
            _webControlLogTailTimer.Interval = TimeSpan.FromSeconds(3);
            _webControlLogTailTimer.Tick += WebControlLogTailTimer_Tick;
            _webControlLogTailTimer.Start();
        }

        /// <summary>
        /// Byte-offset tail of UE4SS.log, filtered to "[IsleWebControl]" lines -
        /// same FileStream/FileShare.ReadWrite/seek-by-position pattern as
        /// ChatMonitorTimer_Tick, so it reads concurrently with UE4SS's own
        /// writer without locking it out, and survives log rotation/mod
        /// restarts (file-shrink resets the position to 0, same as chat).
        /// </summary>
        private void WebControlLogTailTimer_Tick(object? sender, EventArgs e)
        {
            if (!File.Exists(WebControlUe4ssLogPath)) return;

            try
            {
                using var fs = new FileStream(WebControlUe4ssLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < _webControlLogPosition) _webControlLogPosition = 0;
                fs.Seek(_webControlLogPosition, SeekOrigin.Begin);

                using var reader = new StreamReader(fs);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Contains("[IsleWebControl]"))
                    {
                        AppendWebControlLog(ExtractModLogLine(line));
                    }
                }
                _webControlLogPosition = fs.Position;
            }
            catch
            {
                // Transient read failures (file briefly locked during UE4SS's own
                // write) are expected and self-correct next tick - matches the
                // chat monitor's silent-catch precedent for the same reason.
            }
        }

        /// <summary>
        /// UE4SS.log lines look like:
        ///   [2026-08-04 12:20:06.855] [Lua] [IsleWebControl] Heartbeat: ...
        /// Strip the UE4SS timestamp/[Lua] prefix since AppendWebControlLog adds
        /// its own short timestamp - keeps the box readable instead of showing
        /// two different timestamp formats back to back.
        /// </summary>
        private static string ExtractModLogLine(string rawLine)
        {
            int idx = rawLine.IndexOf("[IsleWebControl]", StringComparison.Ordinal);
            return idx >= 0 ? rawLine.Substring(idx) : rawLine;
        }
    }
}
