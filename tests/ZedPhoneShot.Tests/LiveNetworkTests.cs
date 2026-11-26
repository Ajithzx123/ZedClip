using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using ZedPhoneShot.Infrastructure.Network;

namespace ZedPhoneShot.Tests;

/// <summary>Reads this machine's real adapters, which covers the COM network profile lookup.</summary>
public class LiveNetworkTests(ITestOutputHelper output)
{
    [Fact]
    public void Adapters_and_profiles_are_readable_without_administrator_rights()
    {
        var log = new Warnings();
        foreach (var network in new NetworkInspector(log).GetNetworks())
            output.WriteLine(network.ToString());
        Assert.Empty(log.Messages);
    }

    private sealed class Warnings : ILogger<NetworkInspector>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception) + exception);
    }
}
