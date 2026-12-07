using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using Manikin.Core.Importers;
using Manikin.Core.Updater;

namespace Manikin.App;

internal enum UpdaterUiState
{
    Idle,
    Checking,
    UpToDate,
    Downloading,
    ReadyToRestart,
    Failed
}

internal sealed record UpdaterStatusSnapshot(
    UpdaterUiState State,
    string? Version = null,
    int? DownloadPercent = null,
    string? Message = null);

/// <summary>
/// Unified background + manual auto-updater backed by configurable HTTPS release feed
/// with automatic fallback to public GitHub Releases API.
/// Cleans up leftover .old/.new files on startup, checks at +5s then every 10m while no update
/// is staged, supports thread-safe on-demand manual checks, streams archive downloads with live
/// percentage progress, verifies size + SHA-256 + zip/exe payloads, stages .new binaries on disk,
/// and performs atomic swap on pill click (with restart) or silently on normal window exit.
/// </summary>
internal sealed class AppAutoUpdater : IDisposable
{
    private readonly string _appDir;
    private readonly string _currentVersion;
    private readonly string _releaseApiUrl;
    private readonly int _intervalMs;
    private readonly bool _allowLoopback;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateLock = new();

    private string? _stagedVersion;
    private bool _applied;
    private bool _started;
    private UpdaterStatusSnapshot _currentStatus = new(UpdaterUiState.Idle);

    private static readonly TimeSpan ManifestRequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ArchiveDownloadTimeout = TimeSpan.FromMinutes(5);
    private const int DownloadBufferSize = 65536;
    private const long ProgressReportIntervalMs = 80;
    private const long MaxInitialMemoryStreamBytes = 256L * 1024 * 1024;

    public event Action<UpdaterStatusSnapshot>? StatusChanged;

    public UpdaterStatusSnapshot CurrentStatus
    {
        get { lock (_stateLock) return _currentStatus; }
    }

    public string? StagedVersion
    {
        get { lock (_stateLock) return _stagedVersion; }
    }

    public bool HasStagedUpdate
    {
        get { lock (_stateLock) return !_applied && !string.IsNullOrWhiteSpace(_stagedVersion); }
    }

    public AppAutoUpdater(string? appDir = null, string? currentVersion = null)
    {
        _appDir = !string.IsNullOrWhiteSpace(appDir) ? appDir : ResolveAppDirectory();
        _currentVersion = !string.IsNullOrWhiteSpace(currentVersion)
            ? currentVersion
            : ManikinUpdaterCore.GetCurrentAppVersion(typeof(AppAutoUpdater).Assembly);
        _releaseApiUrl = ManikinUpdaterCore.ResolveReleaseApiUrl();
        _intervalMs = ManikinUpdaterCore.ResolveCheckIntervalMs();
        _allowLoopback = ManikinUpdaterCore.ResolveAllowLoopback();

        _http = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Manikin/{_currentVersion}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_started)
                return;
            _started = true;
        }

        // 1. Background-clean any leftover .old/.new files (retries .old up to 20x 250ms while prior instance exits)
        _ = Task.Run(() =>
        {
            try
            {
                ManikinUpdaterCore.CleanupStagedAndOldFiles(_appDir, maxRetries: 20, retryDelayMs: 250);
            }
            catch
            {
                // Non-fatal startup cleanup
            }
        });

        // 2. Background periodic check loop: +5s initial delay, then every 10m while _stagedVersion == null
        _ = Task.Run(() => CheckLoopAsync(_cts.Token));
    }

    public void TriggerManualCheck()
    {
        if (HasStagedUpdate)
        {
            EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.ReadyToRestart, Version: StagedVersion));
            return;
        }

        _ = Task.Run(() => RunCheckOnceAsync(isManual: true, _cts.Token));
    }

    private async Task CheckLoopAsync(CancellationToken ct)
    {
        try
        {
            int initialDelay = ManikinUpdaterCore.ResolveInitialDelayMs(_intervalMs);
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                if (!HasStagedUpdate)
                {
                    await RunCheckOnceAsync(isManual: false, ct).ConfigureAwait(false);
                }

                if (HasStagedUpdate)
                    return;

                await Task.Delay(_intervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch
        {
            // Never crash interactive app from background updater
        }
    }

    private async Task RunCheckOnceAsync(bool isManual, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            acquired = await _checkGate.WaitAsync(0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!acquired)
            return;

        bool notifiedDownloading = false;
        string? activeVersion = null;
        try
        {
            if (HasStagedUpdate)
            {
                EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.ReadyToRestart, Version: StagedVersion));
                return;
            }

            if (isManual)
            {
                EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.Checking));
            }

            var (manifest, primaryError) = await FetchManifestWithDiagnosticsAsync(_releaseApiUrl, ct).ConfigureAwait(false);
            string? fallbackError = null;
            if (manifest is null &&
                !string.Equals(_releaseApiUrl, ManikinUpdaterCore.DefaultReleaseApiUrl, StringComparison.OrdinalIgnoreCase))
            {
                (manifest, fallbackError) = await FetchManifestWithDiagnosticsAsync(ManikinUpdaterCore.DefaultReleaseApiUrl, ct).ConfigureAwait(false);
            }

            if (manifest is null)
            {
                if (isManual)
                {
                    EmitStatus(new UpdaterStatusSnapshot(
                        UpdaterUiState.Failed,
                        Message: primaryError ?? fallbackError ?? "无法连接更新源"));
                }
                return;
            }

            if (!ManikinUpdaterCore.IsNewerVersion(manifest.Version, _currentVersion))
            {
                if (isManual)
                {
                    EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.UpToDate, Version: _currentVersion));
                }
                else if (CurrentStatus.State == UpdaterUiState.Failed)
                {
                    EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.Idle));
                }
                return;
            }

            activeVersion = manifest.Version;
            string? expectedSha256 = manifest.Sha256;
            if (string.IsNullOrWhiteSpace(expectedSha256) && !string.IsNullOrWhiteSpace(manifest.Sha256SumsUrl))
            {
                using var sumsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sumsCts.CancelAfter(ManifestRequestTimeout);
                using var sumsResp = await _http.GetAsync(manifest.Sha256SumsUrl, sumsCts.Token).ConfigureAwait(false);
                if (!sumsResp.IsSuccessStatusCode)
                {
                    if (isManual)
                    {
                        EmitStatus(new UpdaterStatusSnapshot(
                            UpdaterUiState.Failed,
                            Version: activeVersion,
                            Message: $"获取校验文件失败 (HTTP {(int)sumsResp.StatusCode})"));
                    }
                    return;
                }

                string sumsText = await sumsResp.Content.ReadAsStringAsync(sumsCts.Token).ConfigureAwait(false);
                expectedSha256 = ManikinUpdaterCore.TryParseSha256FromSumsText(sumsText, manifest.AssetName);
            }

            if (string.IsNullOrWhiteSpace(expectedSha256))
            {
                if (isManual)
                {
                    EmitStatus(new UpdaterStatusSnapshot(
                        UpdaterUiState.Failed,
                        Version: activeVersion,
                        Message: "更新清单缺少 SHA-256 校验摘要"));
                }
                return;
            }

            notifiedDownloading = true;
            EmitStatus(new UpdaterStatusSnapshot(
                UpdaterUiState.Downloading,
                Version: manifest.Version,
                DownloadPercent: 0));

            using var archiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            archiveCts.CancelAfter(ArchiveDownloadTimeout);
            using var archiveResp = await _http.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, archiveCts.Token).ConfigureAwait(false);
            if (!archiveResp.IsSuccessStatusCode)
            {
                EmitStatus(new UpdaterStatusSnapshot(
                    UpdaterUiState.Failed,
                    Version: manifest.Version,
                    Message: $"下载更新包失败 (HTTP {(int)archiveResp.StatusCode})"));
                return;
            }

            long totalExpected = manifest.Size > 0
                ? manifest.Size
                : (archiveResp.Content.Headers.ContentLength ?? 0);
            int initialCapacity = manifest.Size > 0
                ? (int)Math.Min(manifest.Size, MaxInitialMemoryStreamBytes)
                : 0;

            using var ms = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
            await using var responseStream = await archiveResp.Content.ReadAsStreamAsync(archiveCts.Token).ConfigureAwait(false);

            byte[] buffer = new byte[DownloadBufferSize];
            long totalRead = 0;
            int lastReportedPercent = 0;
            var progressClock = Stopwatch.StartNew();
            long lastReportMs = 0;

            int bytesRead;
            while ((bytesRead = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), archiveCts.Token).ConfigureAwait(false)) > 0)
            {
                totalRead += bytesRead;
                if (manifest.Size > 0 && totalRead > manifest.Size)
                {
                    throw new InvalidDataException($"更新包大小超出声明 ({totalRead} > {manifest.Size} bytes)");
                }

                ms.Write(buffer, 0, bytesRead);

                if (totalExpected > 0)
                {
                    int pct = (int)Math.Clamp((totalRead * 100L) / totalExpected, 0L, 99L);
                    long elapsedMs = progressClock.ElapsedMilliseconds;
                    if (pct > lastReportedPercent && (elapsedMs - lastReportMs) >= ProgressReportIntervalMs)
                    {
                        lastReportedPercent = pct;
                        lastReportMs = elapsedMs;
                        EmitStatus(new UpdaterStatusSnapshot(
                            UpdaterUiState.Downloading,
                            Version: manifest.Version,
                            DownloadPercent: pct));
                    }
                }
            }

            EmitStatus(new UpdaterStatusSnapshot(
                UpdaterUiState.Downloading,
                Version: manifest.Version,
                DownloadPercent: 100));

            byte[] archiveBytes = ms.ToArray();
            ManikinUpdaterCore.VerifyArchiveBytes(archiveBytes, manifest.Size, expectedSha256);
            var payloads = ManikinUpdaterCore.ExtractVerifiedPayloads(archiveBytes, manifest.AssetName);
            ManikinUpdaterCore.StagePayloads(_appDir, payloads);

            lock (_stateLock)
            {
                _stagedVersion = manifest.Version;
            }

            EmitStatus(new UpdaterStatusSnapshot(UpdaterUiState.ReadyToRestart, Version: manifest.Version));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            if (notifiedDownloading || isManual)
            {
                EmitStatus(new UpdaterStatusSnapshot(
                    UpdaterUiState.Failed,
                    Version: activeVersion,
                    Message: notifiedDownloading ? "下载更新包超时" : "检查更新超时"));
            }
        }
        catch (Exception ex)
        {
            if (notifiedDownloading || isManual)
            {
                EmitStatus(new UpdaterStatusSnapshot(
                    UpdaterUiState.Failed,
                    Version: activeVersion,
                    Message: FormatConciseError(ex)));
            }
        }
        finally
        {
            try { _checkGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void EmitStatus(UpdaterStatusSnapshot snapshot)
    {
        lock (_stateLock)
        {
            _currentStatus = snapshot;
        }
        StatusChanged?.Invoke(snapshot);
    }

    /// <summary>
    /// Shuts down resident Unity worker, atomically swaps .old/.new binaries, relaunches the new Manikin.exe,
    /// and shuts down the current WPF application.
    /// </summary>
    public bool ApplyAndRestart()
    {
        lock (_stateLock)
        {
            if (_applied || string.IsNullOrWhiteSpace(_stagedVersion))
                return false;
            _applied = true;
        }

        Stop();
        UnityAutoBakeService.ShutdownResidentWorker();

        try
        {
            if (!ManikinUpdaterCore.ApplyStagedUpdate(_appDir))
            {
                lock (_stateLock)
                {
                    _applied = false;
                }
                return false;
            }

            string mainExe = Path.Combine(_appDir, "Manikin.exe");
            if (File.Exists(mainExe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = mainExe,
                    WorkingDirectory = _appDir,
                    UseShellExecute = true
                });
            }

            Application.Current?.Shutdown();
            return true;
        }
        catch
        {
            lock (_stateLock)
            {
                _applied = false;
            }
            return false;
        }
    }

    /// <summary>
    /// Called on normal MainWindow close: if an update is staged, atomically swaps .old/.new silently
    /// without relaunching so the next launch runs the updated version.
    /// </summary>
    public void TryApplySilentlyOnExit()
    {
        lock (_stateLock)
        {
            if (_applied || string.IsNullOrWhiteSpace(_stagedVersion))
                return;
            _applied = true;
        }

        Stop();
        try
        {
            if (!ManikinUpdaterCore.ApplyStagedUpdate(_appDir))
            {
                lock (_stateLock)
                {
                    _applied = false;
                }
            }
        }
        catch
        {
            lock (_stateLock)
            {
                _applied = false;
            }
            // Non-fatal on exit
        }
    }

    public void Stop()
    {
        try { _cts.Cancel(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
        _http.Dispose();
    }

    private async Task<(UpdateManifest? Manifest, string? ErrorDetail)> FetchManifestWithDiagnosticsAsync(string url, CancellationToken ct)
    {
        try
        {
            using var manifestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            manifestCts.CancelAfter(ManifestRequestTimeout);
            using var manifestResp = await _http.GetAsync(url, manifestCts.Token).ConfigureAwait(false);
            if (!manifestResp.IsSuccessStatusCode)
                return (null, $"更新源返回 HTTP {(int)manifestResp.StatusCode}");

            byte[] manifestBytes = await manifestResp.Content.ReadAsByteArrayAsync(manifestCts.Token).ConfigureAwait(false);
            var parsed = ManikinUpdaterCore.ParseReleaseManifest(manifestBytes, allowLoopback: _allowLoopback);
            return (parsed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, "请求更新源超时 (15s)");
        }
        catch (HttpRequestException ex)
        {
            return (null, $"网络请求失败 ({FormatConciseError(ex)})");
        }
        catch (InvalidDataException ex)
        {
            return (null, $"更新清单无效 ({FormatConciseError(ex)})");
        }
        catch (Exception ex)
        {
            return (null, FormatConciseError(ex));
        }
    }

    private static string FormatConciseError(Exception ex)
    {
        string msg = ex.Message?.Trim() ?? ex.GetType().Name;
        int nl = msg.IndexOfAny(['\r', '\n']);
        if (nl > 0)
            msg = msg[..nl].Trim();
        return msg.Length > 120 ? msg[..120] + "…" : msg;
    }

    private static string ResolveAppDirectory()
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath))
        {
            string? dir = Path.GetDirectoryName(procPath);
            if (!string.IsNullOrWhiteSpace(dir))
                return dir;
        }
        return AppContext.BaseDirectory;
    }
}
