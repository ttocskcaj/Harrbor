using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Harrbor.Configuration;

namespace Harrbor.Services.RemoteStorage;

public partial class RcloneRemoteStorageService : IRemoteStorageService
{
    private readonly RemoteStorageOptions _options;
    private readonly ILogger<RcloneRemoteStorageService> _logger;
    private readonly TransferProgressStore _progressStore;
    private readonly string _remotePrefix;

    public RcloneRemoteStorageService(
        IOptions<RemoteStorageOptions> options,
        TransferProgressStore progressStore,
        ILogger<RcloneRemoteStorageService> logger)
    {
        _options = options.Value;
        _progressStore = progressStore;
        _logger = logger;
        _remotePrefix = BuildRemotePrefix();
        _logger.LogDebug("Rclone remote prefix: {RemotePrefix}", RedactSensitiveArgs(_remotePrefix));
    }

    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);

    private string BuildRemotePrefix()
    {
        var parts = new List<string> { ":sftp" };

        if (!string.IsNullOrEmpty(_options.Host))
            parts.Add($"host={_options.Host}");

        if (_options.Port != 22)
            parts.Add($"port={_options.Port}");

        if (!string.IsNullOrEmpty(_options.User))
            parts.Add($"user={_options.User}");

        if (!string.IsNullOrEmpty(_options.Password))
            parts.Add($"pass={ObscurePassword(_options.Password)}");

        if (!string.IsNullOrEmpty(_options.KeyFile))
            parts.Add($"key_file={_options.KeyFile}");

        if (!string.IsNullOrEmpty(_options.KeyFilePassphrase))
            parts.Add($"key_file_pass={ObscurePassword(_options.KeyFilePassphrase)}");

        if (_options.UseAgent)
            parts.Add("key_use_agent=true");

        return string.Join(",", parts) + ":";
    }

    private static string ObscurePassword(string password)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "rclone",
                Arguments = $"obscure \"{password}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        var output = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"rclone obscure failed with exit code {process.ExitCode}: {error}");
        }

        if (string.IsNullOrEmpty(output))
        {
            throw new InvalidOperationException(
                "rclone obscure returned empty output");
        }

        return output;
    }

    public Task<TransferResult> TransferAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default) =>
        RunTransferAsync("copy", sourcePath, destinationPath, cancellationToken);

    public Task<TransferResult> TransferFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default) =>
        RunTransferAsync("copyto", sourcePath, destinationPath, cancellationToken);

    private async Task<TransferResult> RunTransferAsync(
        string verb,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var remoteSource = $"{_remotePrefix}{sourcePath}";

        var args = new List<string>
        {
            verb,
            $"\"{remoteSource}\"",
            $"\"{destinationPath}\"",
            "--stats=10s",
            "--stats-one-line",
            "--stats-log-level=NOTICE",
            "--log-level=INFO",
            "--low-level-retries=10",
            "--no-update-modtime",
            $"--transfers={_options.Transfers}",
            $"--checkers={_options.Checkers}"
        };

        args.AddRange(_options.AdditionalFlags);

        var argString = string.Join(" ", args);

        _logger.LogDebug("Running rclone: rclone {Arguments}", RedactSensitiveArgs(argString));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "rclone",
                Arguments = argString,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        var outputLines = new List<string>();
        var errorLines = new List<string>();
        long bytesTransferred = 0;

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                outputLines.Add(e.Data);
                _logger.LogTrace("rclone stdout: {Line}", e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                // rclone sends progress to stderr. Keep it out of the error text: a long transfer prints a lot of it.
                if (RcloneStatsParser.TryParse(e.Data, out var progress))
                {
                    bytesTransferred = progress.BytesTransferred;
                    _progressStore.Set(destinationPath, progress);
                    _logger.LogDebug("rclone progress: {Line}", e.Data);
                }
                else
                {
                    errorLines.Add(e.Data);
                    _logger.LogTrace("rclone stderr: {Line}", e.Data);
                }
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                // Wait until it's gone, so another transfer to the same destination can't overlap with it
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillTimeout, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to kill rclone process after cancellation");
            }
            throw;
        }
        finally
        {
            _progressStore.Remove(destinationPath);
        }

        stopwatch.Stop();

        if (process.ExitCode != 0)
        {
            // rclone quotes the whole remote in some errors, credentials included
            var errorOutput = RedactSensitiveArgs(string.Join(Environment.NewLine, errorLines));
            _logger.LogError("rclone failed with exit code {ExitCode}: {Error}",
                process.ExitCode, errorOutput);

            return new TransferResult(
                Success: false,
                Duration: stopwatch.Elapsed,
                Error: $"rclone exit code {process.ExitCode}: {errorOutput}",
                Interrupted: IsStopSignalExitCode(process.ExitCode));
        }

        return new TransferResult(
            Success: true,
            BytesTransferred: bytesTransferred,
            Duration: stopwatch.Elapsed);
    }

    public async Task<RemoteStorageConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Testing rclone SFTP connection to {Host}", _options.Host);

        try
        {
            // Test by listing the root of the remote
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "rclone",
                    Arguments = $"lsf \"{_remotePrefix}/\" --max-depth=1",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.Start();
            string error;
            try
            {
                error = await process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            if (process.ExitCode != 0)
            {
                return new RemoteStorageConnectionResult(false, $"rclone connection test failed: {RedactSensitiveArgs(error.Trim())}");
            }

            return new RemoteStorageConnectionResult(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RemoteStorageConnectionResult(false, $"rclone connection test failed: {ex.Message}");
        }
    }

    public async Task<RemoteDiskUsage> GetDiskUsageAsync(string path, CancellationToken cancellationToken = default)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("rclone", ["about", _remotePrefix + path, "--json", "--contimeout=15s", "--retries=1", "--low-level-retries=1"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
            {
                throw new RemoteStorageUnavailableException(
                    $"Could not read disk usage (rclone exit code {process.ExitCode}): {RedactSensitiveArgs((await errorTask).Trim())}");
            }
            return JsonSerializer.Deserialize<RemoteDiskUsage>(await outputTask, JsonSerializerOptions.Web)
                ?? throw new RemoteStorageUnavailableException("rclone about returned nothing");
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    public async Task<RemoteItemKind> GetItemKindAsync(string path, CancellationToken cancellationToken = default)
    {
        // List the parent directory: lsf marks directories with a trailing '/', which tells a file from a
        // directory and uses the same, well-understood "not found" exit codes as a plain listing.
        var trimmed = path.TrimEnd('/');
        var name = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(parent))
            throw new ArgumentException($"Not an item path: '{path}'", nameof(path));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "rclone",
                Arguments = $"lsf \"{_remotePrefix}{parent}\" --max-depth=1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;

        return InterpretLsfItemKind(name, process.ExitCode, output, error);
    }

    /// <summary>
    /// 128 + SIGINT/SIGTERM: rclone (or the shell running it) was asked to stop, e.g. by a Ctrl+C or container stop
    /// reaching the whole process group before Harrbor's own cancellation. SIGKILL is not included, so a transfer
    /// that keeps getting OOM-killed still uses up its retries.
    /// </summary>
    internal static bool IsStopSignalExitCode(int exitCode) => exitCode is 130 or 143;

    // rclone exit codes: https://rclone.org/docs/#exit-code
    private const int RcloneExitDirectoryNotFound = 3;
    private const int RcloneExitFileNotFound = 4;

    /// <summary>
    /// Interprets <c>rclone lsf &lt;parent&gt;</c> as a lookup of the entry <paramref name="name"/>.
    /// Only a successful listing without the entry, or rclone's explicit "not found" exit codes, mean the item is
    /// missing; any other failure (connection refused, auth error, timeout) means the result is unknown and throws.
    /// </summary>
    internal static RemoteItemKind InterpretLsfItemKind(string name, int exitCode, string output, string error)
    {
        if (exitCode == 0)
        {
            foreach (var line in output.Split('\n'))
            {
                var entry = line.TrimEnd('\r');
                if (entry == name + "/")
                    return RemoteItemKind.Directory;
                if (entry == name)
                    return RemoteItemKind.File;
            }
            return RemoteItemKind.Missing;
        }

        if (exitCode is RcloneExitDirectoryNotFound or RcloneExitFileNotFound)
            return RemoteItemKind.Missing;

        var lastErrorLine = error
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? "no error output";

        throw new RemoteStorageUnavailableException(
            $"Could not check remote path (rclone exit code {exitCode}): {RedactSensitiveArgs(lastErrorLine)}");
    }

    internal static long ParseBytesTransferred(List<string> lines)
    {
        foreach (var line in lines.AsEnumerable().Reverse())
        {
            if (RcloneStatsParser.TryParse(line, out var progress))
                return progress.BytesTransferred;
        }

        return 0;
    }

    internal static string RedactSensitiveArgs(string args)
    {
        // Redact pass= and key_file_pass= values from rclone connection strings
        return SensitiveArgRegex().Replace(args, "$1[REDACTED]");
    }

    [GeneratedRegex(@"(pass=|key_file_pass=)[^,\s]+")]
    private static partial Regex SensitiveArgRegex();
}
