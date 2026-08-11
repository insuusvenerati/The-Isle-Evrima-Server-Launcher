using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IsleServerLauncher.Services
{
    /// <summary>
    /// Result of a shelled-out deployment action (Install UE4SS / Deploy Mod).
    /// </summary>
    public class DeployActionResult
    {
        public bool Success { get; init; }
        public string Output { get; init; } = "";
        public int ExitCode { get; init; }
    }

    /// <summary>
    /// Parsed response from the backend's GET /api/health.
    /// </summary>
    public class BackendHealth
    {
        public bool Ok { get; init; }
        public int Players { get; init; }
        public int? LastEventAgeSeconds { get; init; }
        public bool ModAlive { get; init; }
    }

    /// <summary>
    /// Deployment and status tracking for the IsleWebControl UE4SS mod + its
    /// companion web app, both of which live in a separate repo (the-isle-mod)
    /// rather than in this launcher.
    ///
    /// Deliberately does NOT reimplement install-ue4ss.ps1/deploy-mod.ps1's logic
    /// in C# - those scripts are already verified against the live server and
    /// are the single source of truth. This class shells out to them
    /// (System.Diagnostics.Process, matching the existing pattern in
    /// Handlers/MainWindow.Handlers.Mods.cs's TryInjectModWithLoaderAsync) and
    /// surfaces their output, rather than duplicating install/copy logic that
    /// would then need to be kept in sync with two implementations.
    /// </summary>
    public class IsleWebControlService
    {
        private readonly string _serverFolder;
        private readonly ILogger _logger;
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        private Process? _backendProcess;

        /// <summary>Absolute path to the powershell.exe used for script invocation - not resolved via PATH.</summary>
        private static readonly string PowerShellExe = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        public string RepoPath { get; set; }

        /// <summary>
        /// Fires whenever the backend process's running state changes (started,
        /// stopped, or exited unexpectedly) - MainWindow subscribes to update
        /// button enabled-state and the status indicator, matching the
        /// ServerManager.StateChanged / BackupService.BackupCompleted pattern.
        /// </summary>
        public event EventHandler<bool>? BackendStateChanged;

        public bool IsBackendRunning => _backendProcess != null && !_backendProcess.HasExited;

        public IsleWebControlService(string serverFolder, string repoPath, ILogger logger)
        {
            _serverFolder = serverFolder ?? throw new ArgumentNullException(nameof(serverFolder));
            RepoPath = repoPath ?? throw new ArgumentNullException(nameof(repoPath));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        private string DeployScriptsDir => Path.Combine(RepoPath, "deploy");
        private string WebServerDir => Path.Combine(RepoPath, "web", "server");
        private string WebFrontendDir => Path.Combine(RepoPath, "web", "frontend");
        private string ModRuntimeRoot => Path.Combine(_serverFolder, "TheIsle", "Binaries", "Win64", "ue4ss", "Mods", "IsleWebControl");
        private string ModSavedDir => Path.Combine(ModRuntimeRoot, "Saved");

        /// <summary>
        /// Whether the UE4SS proxy DLL is present in the server's Binaries\Win64.
        /// A preflight check only - does not modify anything, and deliberately
        /// does not hook into ServerManager.StartServer (that lifecycle is out
        /// of scope for this service).
        /// </summary>
        public bool IsUe4ssInstalled()
        {
            string proxyDll = Path.Combine(_serverFolder, "TheIsle", "Binaries", "Win64", "dwmapi.dll");
            return File.Exists(proxyDll);
        }

        /// <summary>
        /// Whether the mod has been deployed at least once, and when it was last
        /// updated - derived from main.lua's write time rather than a separate
        /// tracked timestamp, so it can't drift from what's actually on disk.
        /// </summary>
        public (bool deployed, DateTime? lastDeployedUtc) GetModDeploymentStatus()
        {
            string mainLua = Path.Combine(ModRuntimeRoot, "Scripts", "main.lua");
            if (!File.Exists(mainLua)) return (false, null);
            return (true, File.GetLastWriteTimeUtc(mainLua));
        }

        /// <summary>
        /// Whether RepoPath actually points at a checkout containing the
        /// expected deploy scripts - distinguishes "not configured yet" from
        /// "configured but wrong path" for the status UI.
        /// </summary>
        public bool IsRepoPathValid()
        {
            return File.Exists(Path.Combine(DeployScriptsDir, "deploy-mod.ps1"))
                && File.Exists(Path.Combine(DeployScriptsDir, "install-ue4ss.ps1"));
        }

        public Task<DeployActionResult> InstallUe4ssAsync()
        {
            string script = Path.Combine(DeployScriptsDir, "install-ue4ss.ps1");
            return RunScriptAsync(script, new[] { "-ServerRoot", _serverFolder });
        }

        public Task<DeployActionResult> DeployModAsync(bool reload)
        {
            string script = Path.Combine(DeployScriptsDir, "deploy-mod.ps1");
            var args = new System.Collections.Generic.List<string> { "-ServerRoot", _serverFolder };
            if (reload) args.Add("-Reload");
            return RunScriptAsync(script, args.ToArray());
        }

        /// <summary>
        /// Runs a PowerShell script with -ExecutionPolicy Bypass (scoped to this
        /// one invocation, not a system-wide policy change) and captures
        /// stdout+stderr concurrently to avoid the classic pipe-buffer deadlock
        /// documented in the existing mod-loader invocation code.
        /// </summary>
        private async Task<DeployActionResult> RunScriptAsync(string scriptPath, string[] scriptArgs, TimeSpan? timeout = null)
        {
            if (!File.Exists(scriptPath))
            {
                string msg = $"Script not found: {scriptPath}\nCheck the IsleWebControl repo path setting.";
                _logger.Error(msg);
                return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
            }

            var psi = new ProcessStartInfo
            {
                FileName = PowerShellExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? _serverFolder,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            foreach (var a in scriptArgs) psi.ArgumentList.Add(a);

            _logger.Info($"Running: powershell -File \"{scriptPath}\" {string.Join(' ', scriptArgs)}");

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    const string msg = "Failed to start powershell.exe process.";
                    _logger.Error(msg);
                    return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
                }

                var outputTask = proc.StandardOutput.ReadToEndAsync();
                var errorTask = proc.StandardError.ReadToEndAsync();

                using var cts = new System.Threading.CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
                try
                {
                    await proc.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    try { await Task.WhenAll(outputTask, errorTask); } catch { }
                    string msg = $"Script timed out after {(timeout ?? TimeSpan.FromMinutes(2)).TotalSeconds:F0}s: {Path.GetFileName(scriptPath)}";
                    _logger.Error(msg);
                    return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
                }

                string output = await outputTask;
                string error = await errorTask;

                var combined = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(output)) combined.AppendLine(output.Trim());
                if (!string.IsNullOrWhiteSpace(error)) combined.AppendLine(error.Trim());

                bool success = proc.ExitCode == 0;
                _logger.Info($"Script {Path.GetFileName(scriptPath)} exited {proc.ExitCode} ({(success ? "ok" : "failed")})");

                return new DeployActionResult { Success = success, Output = combined.ToString().TrimEnd(), ExitCode = proc.ExitCode };
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to run {Path.GetFileName(scriptPath)}: {ex.Message}", ex);
                return new DeployActionResult { Success = false, Output = ex.Message, ExitCode = -1 };
            }
        }

        // ==========================================
        // BACKEND LIFECYCLE
        // ==========================================

        /// <summary>Random bearer token - not cryptographically special, just needs to be unguessable on a local box.</summary>
        public static string GenerateAdminToken() => Guid.NewGuid().ToString("N");

        /// <summary>
        /// Whether a package's build output is missing or older than its
        /// sources.
        ///
        /// This used to be a bare File.Exists on dist/index.js, which meant a
        /// dist built from *any* revision counted as built. Pulling changes
        /// then left the launcher happily running stale output with nothing to
        /// suggest a rebuild was needed - and that is not hypothetical: after
        /// the player-accounts work landed, Start Backend kept serving a dist
        /// with no auth routes at all, so "Sign in through Steam" silently did
        /// nothing while the source on disk was perfectly correct. Build
        /// artifacts are not tracked in git (rightly), so nothing else was ever
        /// going to notice.
        ///
        /// Compares against src/ plus the build inputs that sit at the package
        /// root. Deliberately does not walk node_modules - it is enormous, and
        /// a dependency change worth rebuilding for moves package.json anyway.
        /// </summary>
        private static bool IsBuildStale(string packageDir, string outputMarker)
        {
            if (!File.Exists(outputMarker)) return true;

            DateTime built = File.GetLastWriteTimeUtc(outputMarker);

            string srcDir = Path.Combine(packageDir, "src");
            if (Directory.Exists(srcDir))
            {
                foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
                {
                    if (File.GetLastWriteTimeUtc(file) > built) return true;
                }
            }

            foreach (string name in new[] { "package.json", "tsconfig.json", "vite.config.ts", "index.html", "overlay.html" })
            {
                string path = Path.Combine(packageDir, name);
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > built) return true;
            }

            return false;
        }

        private bool IsBackendStale => IsBuildStale(WebServerDir, Path.Combine(WebServerDir, "dist", "index.js"));

        /// <summary>
        /// The frontend matters here even though this service only launches the
        /// backend process: the backend serves web/frontend/dist as its static
        /// content, so a stale frontend build is served to every browser, the
        /// launcher's own dashboard tab and the overlay alike.
        /// </summary>
        private bool IsFrontendStale => IsBuildStale(WebFrontendDir, Path.Combine(WebFrontendDir, "dist", "index.html"));

        /// <summary>
        /// Starts the backend as a managed child process. Runs the *built*
        /// output (`node dist/index.js`) rather than `npx tsx src/index.ts` -
        /// faster startup and fewer moving parts for a launcher-managed
        /// background process (see Phase C plan). Rebuilds the backend, and
        /// the frontend it serves, whenever their output is missing or older
        /// than their sources (see IsBuildStale).
        /// </summary>
        /// <param name="adminSteamIds">
        /// Comma-separated SteamID64s the backend promotes to admin on Steam
        /// sign-in (its ADMIN_STEAM_IDS). Optional, but with none set the first
        /// account to sign in is an ordinary player and nobody can reach the
        /// dashboard or hand out roles.
        /// </param>
        public async Task<DeployActionResult> StartBackendAsync(int port, string adminToken, string adminSteamIds = "")
        {
            if (IsBackendRunning)
            {
                return new DeployActionResult { Success = true, Output = "Backend is already running.", ExitCode = 0 };
            }

            // _backendProcess is null on every fresh launcher instance, so this
            // is the only way to notice a backend already listening on the port
            // from a previous launcher session (closing the launcher does not
            // stop the backend - same precedent as the game server). Spawning a
            // second node process on the same port would otherwise fail with
            // EADDRINUSE with no clear indication why.
            var existingHealth = await GetHealthAsync(port);
            if (existingHealth != null)
            {
                _logger.Info($"A backend is already responding on port {port} (started outside this launcher instance) - not starting a duplicate.");
                return new DeployActionResult
                {
                    Success = true,
                    Output = $"A backend is already running on port {port} (from a previous session). Not starting a duplicate - use Stop Backend from wherever it was started, or restart your PC/log off to clear it.",
                    ExitCode = 0
                };
            }

            if (string.IsNullOrWhiteSpace(adminToken))
            {
                const string msg = "No admin token set - cannot start the backend without one.";
                _logger.Error(msg);
                return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
            }

            if (!Directory.Exists(WebServerDir))
            {
                string msg = $"web\\server not found under repo path: {WebServerDir}";
                _logger.Error(msg);
                return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
            }

            if (IsBackendStale)
            {
                _logger.Info("Backend build is missing or older than its sources - running npm run build first");
                var buildResult = await RunNpmAsync(WebServerDir, "run", "build");
                if (!buildResult.Success)
                {
                    return buildResult;
                }
            }

            // Built here rather than left to whoever last ran a terminal: this
            // process serves web/frontend/dist, so a stale frontend reaches
            // every browser, the dashboard tab and the overlay. Skipped
            // entirely when it's up to date, so the usual start stays fast.
            if (Directory.Exists(WebFrontendDir) && IsFrontendStale)
            {
                _logger.Info("Frontend build is missing or older than its sources - running npm run build first");
                var buildResult = await RunNpmAsync(WebFrontendDir, "run", "build");
                if (!buildResult.Success)
                {
                    return buildResult;
                }
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "node",
                    WorkingDirectory = WebServerDir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("dist/index.js");
                psi.Environment["ADMIN_TOKEN"] = adminToken;
                psi.Environment["PORT"] = port.ToString();
                psi.Environment["ISLE_SAVED_DIR"] = ModSavedDir;
                // Only set when configured: the backend treats empty and unset
                // alike, but leaving it out entirely keeps its own startup
                // warning about no admins being configured meaningful.
                if (!string.IsNullOrWhiteSpace(adminSteamIds))
                {
                    psi.Environment["ADMIN_STEAM_IDS"] = adminSteamIds.Trim();
                }

                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

                proc.OutputDataReceived += (_, e) => { if (e.Data != null) _logger.Debug($"[backend] {e.Data}"); };
                proc.ErrorDataReceived += (_, e) => { if (e.Data != null) _logger.Warning($"[backend] {e.Data}"); };
                proc.Exited += (_, _) =>
                {
                    _logger.Info($"Backend process exited (code {SafeExitCode(proc)}).");
                    BackendStateChanged?.Invoke(this, false);
                };

                if (!proc.Start())
                {
                    const string msg = "Failed to start node process.";
                    _logger.Error(msg);
                    return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                _backendProcess = proc;

                _logger.Info($"Backend started (PID {proc.Id}, port {port}).");
                BackendStateChanged?.Invoke(this, true);

                return new DeployActionResult { Success = true, Output = $"Backend started (PID {proc.Id}).", ExitCode = 0 };
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to start backend: {ex.Message}", ex);
                return new DeployActionResult { Success = false, Output = ex.Message, ExitCode = -1 };
            }
        }

        private static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch { return -1; }
        }

        public void StopBackend()
        {
            if (_backendProcess == null) return;

            try
            {
                if (!_backendProcess.HasExited)
                {
                    // Node has no graceful Ctrl+C-equivalent reachable from a
                    // redirected-output child process on Windows without the
                    // same console-attach dance ServerManager uses for the game
                    // server; Kill() is acceptable here since the backend holds
                    // no state that needs a clean shutdown sequence (it only
                    // tails files and writes a command queue that survives a
                    // hard stop).
                    _backendProcess.Kill(entireProcessTree: true);
                    _logger.Info("Backend stopped.");
                }
            }
            catch (Exception ex)
            {
                _logger.Warning($"Error stopping backend: {ex.Message}");
            }
            finally
            {
                // Do NOT also raise BackendStateChanged here - proc.Exited (wired
                // in StartBackendAsync) fires independently once the OS actually
                // reports the kill, on a ThreadPool thread. Firing it a second
                // time from here raced two concurrent Dispatcher.Invoke calls
                // (one same-thread from this synchronous call path, one
                // cross-thread from Exited) into the same non-reentrant
                // RefreshWebControlStatus chain and froze the UI thread.
                _backendProcess.Dispose();
                _backendProcess = null;
            }
        }

        /// <summary>
        /// Polls the backend's own GET /api/health. Returns null on any failure
        /// (backend not up, port closed, timeout) rather than throwing - this is
        /// called from a UI poll loop where a transient failure should just mean
        /// "show as not-healthy this tick", not an exception to handle.
        /// </summary>
        public async Task<BackendHealth?> GetHealthAsync(int port)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var json = await _http.GetStringAsync($"http://127.0.0.1:{port}/api/health", cts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                return new BackendHealth
                {
                    Ok = root.TryGetProperty("ok", out var ok) && ok.GetBoolean(),
                    Players = root.TryGetProperty("players", out var p) ? p.GetInt32() : 0,
                    LastEventAgeSeconds = root.TryGetProperty("lastEventAgeSeconds", out var age) && age.ValueKind != JsonValueKind.Null
                        ? age.GetInt32() : null,
                    ModAlive = root.TryGetProperty("modAlive", out var alive) && alive.GetBoolean(),
                };
            }
            catch
            {
                return null;
            }
        }

        private async Task<DeployActionResult> RunNpmAsync(string workingDir, params string[] npmArgs)
        {
            // npm is a .cmd shim on Windows (real executables like node.exe can
            // be started directly, but a .cmd needs a shell to interpret it) -
            // Process.Start(UseShellExecute:false) cannot launch it directly by
            // name and fails with a "not recognized" error from an internal
            // resolution attempt rather than a clear "file not found". Routing
            // through cmd.exe /c is the standard fix and correctly follows
            // PATH, including version-manager shims like Volta.
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("npm");
            foreach (var a in npmArgs) psi.ArgumentList.Add(a);

            _logger.Info($"Running: npm {string.Join(' ', npmArgs)} (in {workingDir})");

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    const string msg = "Failed to start npm.cmd - is Node.js installed and on PATH?";
                    _logger.Error(msg);
                    return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
                }

                var outputTask = proc.StandardOutput.ReadToEndAsync();
                var errorTask = proc.StandardError.ReadToEndAsync();

                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                try
                {
                    await proc.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    try { await Task.WhenAll(outputTask, errorTask); } catch { }
                    const string msg = "npm build timed out after 3 minutes.";
                    _logger.Error(msg);
                    return new DeployActionResult { Success = false, Output = msg, ExitCode = -1 };
                }

                string output = await outputTask;
                string error = await errorTask;
                var combined = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(output)) combined.AppendLine(output.Trim());
                if (!string.IsNullOrWhiteSpace(error)) combined.AppendLine(error.Trim());

                bool success = proc.ExitCode == 0;
                _logger.Info($"npm {string.Join(' ', npmArgs)} exited {proc.ExitCode} ({(success ? "ok" : "failed")})");
                return new DeployActionResult { Success = success, Output = combined.ToString().TrimEnd(), ExitCode = proc.ExitCode };
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to run npm {string.Join(' ', npmArgs)}: {ex.Message}", ex);
                return new DeployActionResult { Success = false, Output = ex.Message, ExitCode = -1 };
            }
        }
    }
}
