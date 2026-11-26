using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ZedPhoneShot.App;

public enum InstanceMessage { AlreadyRunning, Exit }

/// <summary>One copy per Windows session. Later copies send a message to the first and exit.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;

    private SingleInstance(Mutex mutex, string pipeName, bool isFirst)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        IsFirst = isFirst;
    }

    public bool IsFirst { get; }

    public static SingleInstance Acquire()
    {
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var mutex = new Mutex(initiallyOwned: false, @"Local\ZedPhoneShot.SingleInstance", out var createdNew);
        return new SingleInstance(mutex, $"ZedPhoneShot.{Environment.UserName}.{session}", createdNew);
    }

    /// <summary>False if the running copy did not answer.</summary>
    public bool Send(InstanceMessage message)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            var bytes = Encoding.UTF8.GetBytes(message + "\n");
            pipe.Write(bytes);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Could not reach the running copy");
            return false;
        }
    }

    public async Task ListenAsync(Action<InstanceMessage> received, ILogger logger, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A client that connects and says nothing must not block later ones.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                var buffer = new byte[64];
                var read = await pipe.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
                if (Enum.TryParse<InstanceMessage>(Encoding.UTF8.GetString(buffer, 0, read).Trim(), out var message) &&
                    Enum.IsDefined(message))
                    received(message);
            }
            catch (Exception ex) when (ex is IOException ||
                                       ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "A message from another copy could not be read");
            }
        }
    }

    public void Dispose() => _mutex.Dispose();
}
