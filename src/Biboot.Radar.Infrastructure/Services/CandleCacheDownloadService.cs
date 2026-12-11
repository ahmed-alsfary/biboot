using System.Diagnostics;
using System.Text.Json;

namespace Biboot.Radar.Infrastructure.Services;

public sealed class CandleCacheDownloadStatusDto
{
    public string State { get; set; } = "idle";
    public string Phase { get; set; } = "idle";
    public double Percent { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public int Remaining { get; set; }
    public int Ok { get; set; }
    public int Fail { get; set; }
    public int OnDisk { get; set; }
    public int Ready { get; set; }
    public int Universe { get; set; }
    public int NeedBars { get; set; }
    public int Days { get; set; }
    public string Interval { get; set; } = "5m";
    public string? LastSymbol { get; set; }
    public string? LastSource { get; set; }
    public int? LastBars { get; set; }
    public int ElapsedSeconds { get; set; }
    public int? EtaSeconds { get; set; }
    public string? StartedAt { get; set; }
    public string? UpdatedAt { get; set; }
    public string Message { get; set; } = "";
    public string? Error { get; set; }
    public int? Pid { get; set; }
}

public interface ICandleCacheDownloadService
{
    CandleCacheDownloadStatusDto GetStatus();
    bool TryStart(int days, string interval, int workers, bool resume, out string message);
}

/// <summary>
/// Spawns scripts/download_backtest_candles.py and surfaces progress JSON for the dashboard.
/// </summary>
public sealed class CandleCacheDownloadService : ICandleCacheDownloadService
{
    private readonly object _gate = new();
    private Process? _proc;
    private DateTimeOffset? _startedAt;
    private string _lastMessage = "Idle";
    private string? _lastError;
    private readonly string _repoRoot;
    private readonly string _progressPath;
    private readonly string _scriptPath;
    private readonly string _universePath;

    public CandleCacheDownloadService()
    {
        _repoRoot = FindRepoRoot() ?? Directory.GetCurrentDirectory();
        _progressPath = Path.Combine(_repoRoot, "artifacts", "backtests", "candles", "download_progress.json");
        _scriptPath = Path.Combine(_repoRoot, "scripts", "download_backtest_candles.py");
        _universePath = Path.Combine(_repoRoot, "artifacts", "backtests", "universe_symbols_full.json");
    }

    public CandleCacheDownloadStatusDto GetStatus()
    {
        lock (_gate)
        {
            ReapIfExited();
            var fromFile = ReadProgressFile();
            if (fromFile is not null)
            {
                if (_proc is { HasExited: false })
                {
                    fromFile.State = "running";
                    fromFile.Phase = "downloading";
                    fromFile.Pid = _proc.Id;
                }
                else if (_proc is { HasExited: true } && fromFile.State == "running")
                {
                    fromFile.State = _proc.ExitCode == 0 ? "completed" : "failed";
                    fromFile.Phase = fromFile.State;
                    if (_proc.ExitCode != 0 && string.IsNullOrWhiteSpace(fromFile.Error))
                    {
                        fromFile.Error = $"Downloader exited with code {_proc.ExitCode}";
                    }
                }

                if (_startedAt is not null && fromFile.ElapsedSeconds <= 0)
                {
                    fromFile.ElapsedSeconds = (int)(DateTimeOffset.UtcNow - _startedAt.Value).TotalSeconds;
                }

                return fromFile;
            }

            var running = _proc is { HasExited: false };
            return new CandleCacheDownloadStatusDto
            {
                State = running ? "running" : (_lastError is not null ? "failed" : "idle"),
                Phase = running ? "starting" : "idle",
                Message = _lastMessage,
                Error = _lastError,
                Pid = running ? _proc!.Id : null,
                ElapsedSeconds = _startedAt is null
                    ? 0
                    : (int)(DateTimeOffset.UtcNow - _startedAt.Value).TotalSeconds,
                Days = 365,
                Interval = "5m"
            };
        }
    }

    public bool TryStart(int days, string interval, int workers, bool resume, out string message)
    {
        lock (_gate)
        {
            ReapIfExited();
            if (_proc is { HasExited: false })
            {
                message = "Download already running";
                return false;
            }

            if (!File.Exists(_scriptPath))
            {
                message = $"Script not found: {_scriptPath}";
                return false;
            }

            if (!File.Exists(_universePath))
            {
                message = $"Universe not found: {_universePath}";
                return false;
            }

            days = Math.Clamp(days <= 0 ? 365 : days, 7, 400);
            interval = string.IsNullOrWhiteSpace(interval) ? "5m" : interval.Trim();
            workers = Math.Clamp(workers <= 0 ? 3 : workers, 1, 4);

            var args =
                $"\"{_scriptPath}\" --universe \"{_universePath}\" --days {days} --interval {interval} " +
                $"--workers {workers} --progress-file \"{_progressPath}\"" +
                (resume ? " --resume" : "");

            var psi = new ProcessStartInfo
            {
                FileName = ResolvePython(),
                Arguments = args,
                WorkingDirectory = _repoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["PYTHONUNBUFFERED"] = "1";

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_progressPath)!);
                WriteBootstrapProgress(days, interval);
                _proc = Process.Start(psi);
                if (_proc is null)
                {
                    message = "Failed to start python process";
                    return false;
                }

                _startedAt = DateTimeOffset.UtcNow;
                _lastError = null;
                _lastMessage = $"Downloading {days}d {interval} (resume={resume})…";
                _ = DrainAsync(_proc.StandardOutput);
                _ = DrainAsync(_proc.StandardError);
                _ = WatchExitAsync(_proc);
                message = "Download started";
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _lastMessage = "Failed to start download";
                message = ex.Message;
                return false;
            }
        }
    }

    private void WriteBootstrapProgress(int days, string interval)
    {
        var dto = new CandleCacheDownloadStatusDto
        {
            State = "running",
            Phase = "starting",
            Percent = 0,
            Days = days,
            Interval = interval,
            Message = "بدء التحميل…",
            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        File.WriteAllText(_progressPath, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
    }

    private CandleCacheDownloadStatusDto? ReadProgressFile()
    {
        try
        {
            if (!File.Exists(_progressPath))
            {
                return null;
            }

            var json = File.ReadAllText(_progressPath);
            return JsonSerializer.Deserialize<CandleCacheDownloadStatusDto>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch
        {
            return null;
        }
    }

    private void ReapIfExited()
    {
        if (_proc is { HasExited: true })
        {
            // keep handle for exit code until next start
        }
    }

    private async Task WatchExitAsync(Process proc)
    {
        try
        {
            await proc.WaitForExitAsync().ConfigureAwait(false);
            lock (_gate)
            {
                if (proc.ExitCode == 0)
                {
                    _lastMessage = "Download completed";
                    _lastError = null;
                }
                else
                {
                    _lastMessage = "Download failed";
                    _lastError = $"exit {proc.ExitCode}";
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is not null)
            {
                // progress is via JSON file; stdout drained to avoid pipe fill
            }
        }
        catch
        {
            // ignore
        }
    }

    private static string ResolvePython()
    {
        foreach (var name in new[] { "python3", "python" })
        {
            try
            {
                var probe = Process.Start(new ProcessStartInfo
                {
                    FileName = name,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                probe?.WaitForExit(3000);
                if (probe is { ExitCode: 0 })
                {
                    return name;
                }
            }
            catch
            {
                // try next
            }
        }

        return "python3";
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var script = Path.Combine(dir.FullName, "scripts", "download_backtest_candles.py");
            if (File.Exists(script))
            {
                return dir.FullName;
            }
        }

        var cwd = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var i = 0; i < 6 && cwd is not null; i++, cwd = cwd.Parent)
        {
            var script = Path.Combine(cwd.FullName, "scripts", "download_backtest_candles.py");
            if (File.Exists(script))
            {
                return cwd.FullName;
            }
        }

        return null;
    }
}
