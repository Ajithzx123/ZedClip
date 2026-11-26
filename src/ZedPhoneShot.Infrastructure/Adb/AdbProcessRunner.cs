using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using ZedPhoneShot.Core.Adb;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.Configuration;

namespace ZedPhoneShot.Infrastructure.Adb;

public sealed record ProcessResult(int ExitCode, string Output, string Error, TimeSpan Duration)
{
    /// <summary>Both streams, for commands that report on either.</summary>
    public string Combined => Error.Length == 0 ? Output : Output + "\n" + Error;
}

public interface IAdbProcessRunner
{
    Task<ProcessResult> RunAsync(
        string adbPath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Runs a long-lived command, reporting output as it arrives, until it exits or is cancelled.</summary>
    Task<int> StreamAsync(
        string adbPath, IReadOnlyList<string> arguments, Action<string> output, CancellationToken cancellationToken);
}

/// <summary>
/// The only place adb processes are started. Cancellation and timeouts kill that one client process, never its
/// children: an adb client may have started the shared ADB server, which must survive.
/// </summary>
public sealed class AdbProcessRunner : IAdbProcessRunner, IDisposable
{
    /// <summary>
    /// How long to wait for the output pipes after the process has exited. A server started by the client can
    /// inherit the pipes and hold them open for as long as it lives.
    /// </summary>
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);

    private const int DefaultServerPort = 5037;

    private readonly ConcurrentDictionary<Process, byte> _running = new();
    private readonly ISettingsService _settings;
    private readonly ILogger<AdbProcessRunner> _logger;
    private volatile bool _disposed;

    public AdbProcessRunner(ISettingsService settings, ILogger<AdbProcessRunner> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task<ProcessResult> RunAsync(
        string adbPath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var command = Redaction.CommandLine(arguments);
        var started = Stopwatch.GetTimestamp();
        var output = new StringBuilder();
        var error = new StringBuilder();

        using var process = Start(adbPath, arguments);
        try
        {
            var pumps = Task.WhenAll(Pump(process.StandardOutput, output), Pump(process.StandardError, error));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await KillAsync(process).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug("{Command} timed out after {TimeoutSeconds}s", command, timeout.TotalSeconds);
                throw new AdbException(AdbFailure.TimedOut, $"{command} did not finish within {timeout.TotalSeconds:0}s.");
            }

            await Task.WhenAny(pumps, Task.Delay(DrainGrace, cancellationToken)).ConfigureAwait(false);

            var result = new ProcessResult(
                process.ExitCode,
                Redaction.Output(arguments, Snapshot(output)),
                Redaction.Output(arguments, Snapshot(error)),
                Stopwatch.GetElapsedTime(started));
            _logger.LogDebug("{Command} exited {ExitCode} in {DurationMs}ms",
                command, result.ExitCode, (long)result.Duration.TotalMilliseconds);
            return result;
        }
        finally
        {
            _running.TryRemove(process, out _);
        }
    }

    public async Task<int> StreamAsync(
        string adbPath, IReadOnlyList<string> arguments, Action<string> output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Start(adbPath, arguments);
        try
        {
            var errors = Pump(process.StandardError, new StringBuilder(), keep: false);
            var buffer = new char[4096];
            try
            {
                while (true)
                {
                    // A read already waiting on a process pipe ignores its token on Windows, so the wait is
                    // abandoned instead; killing the client below then releases the read.
                    var read = await process.StandardOutput.ReadAsync(buffer, CancellationToken.None).AsTask()
                        .WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    output(new string(buffer, 0, read));
                }

                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await Task.WhenAny(errors, Task.Delay(DrainGrace, cancellationToken)).ConfigureAwait(false);
                return process.ExitCode;
            }
            finally
            {
                if (!process.HasExited) await KillAsync(process).ConfigureAwait(false);
            }
        }
        finally
        {
            _running.TryRemove(process, out _);
        }
    }

    /// <summary>Kills any adb client still running, so exiting leaves none behind. The server is not touched.</summary>
    public void Dispose()
    {
        _disposed = true;
        foreach (var process in _running.Keys) Kill(process);
    }

    private Process Start(string adbPath, IReadOnlyList<string> arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(adbPath))
            throw new AdbException(AdbFailure.NotFound, $"adb.exe was not found at {adbPath}.");

        var info = new ProcessStartInfo(adbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // A server started from here keeps its working directory open; keep it out of the SDK folder.
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        var port = _settings.Current.Advanced.AdbServerPort;
        if (port != DefaultServerPort)
            info.Environment["ANDROID_ADB_SERVER_PORT"] = port.ToString(CultureInfo.InvariantCulture);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new AdbException(AdbFailure.NotFound, $"Could not start {adbPath}.");
        }
        catch (Win32Exception ex)
        {
            throw new AdbException(AdbFailure.NotFound, $"Could not start {adbPath}: {ex.Message}", ex);
        }

        _running[process] = 0;
        process.StandardInput.Close();
        return process;
    }

    private async Task Pump(StreamReader reader, StringBuilder target, bool keep = true)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (!keep) continue;
                lock (target) target.Append(buffer, 0, read);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Expected when the pipe is abandoned after the process ended or was killed.
            _logger.LogTrace(ex, "adb output pipe closed");
        }
    }

    private static string Snapshot(StringBuilder builder)
    {
        lock (builder) return builder.ToString();
    }

    private async Task KillAsync(Process process)
    {
        Kill(process);
        using var limit = new CancellationTokenSource(DrainGrace);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("adb process {ProcessId} did not exit after being killed", process.Id);
        }
    }

    private void Kill(Process process)
    {
        try
        {
            // Deliberately not the process tree.
            if (!process.HasExited) process.Kill(entireProcessTree: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            _logger.LogDebug(ex, "adb process had already ended");
        }
    }
}
