using Microsoft.Extensions.Logging;

namespace ZedPhoneShot.Core.Common;

/// <summary>Keeps a background component running: a failure is logged and the component restarts with backoff.</summary>
public static class Supervisor
{
    public static async Task RunAsync(
        string name, Func<CancellationToken, Task> component, ILogger logger, TimeProvider time, CancellationToken cancellationToken)
    {
        var backoff = new Backoff([1, 2, 5, 10, 30, 60]);
        while (!cancellationToken.IsCancellationRequested)
        {
            var started = time.GetTimestamp();
            try
            {
                await component(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A component that ran for a while earns a fresh backoff.
                if (time.GetElapsedTime(started) > TimeSpan.FromMinutes(5)) backoff.Reset();
                var delay = backoff.Next();
                logger.LogError(ex, "Background component {Component} failed; restarting in {DelaySeconds}s", name, delay.TotalSeconds);
                try { await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
