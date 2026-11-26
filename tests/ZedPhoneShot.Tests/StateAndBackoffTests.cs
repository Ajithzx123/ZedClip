using Microsoft.Extensions.Logging.Abstractions;
using ZedPhoneShot.Core.Common;
using ZedPhoneShot.Core.State;
using ZedPhoneShot.Tests.Fakes;

namespace ZedPhoneShot.Tests;

public class StateAndBackoffTests
{
    [Fact]
    public void Backoff_walks_the_delays_then_holds_the_last_until_reset()
    {
        var backoff = new Backoff([2, 5, 10, 30, 60]);
        var delays = Enumerable.Range(0, 7).Select(_ => backoff.Next().TotalSeconds).ToArray();
        Assert.Equal([2, 5, 10, 30, 60, 60, 60], delays);
        backoff.Reset();
        Assert.Equal(2, backoff.Next().TotalSeconds);
    }

    [Theory]
    [InlineData(ConnectionState.NoDevice, ConnectionState.Connected, true)]
    [InlineData(ConnectionState.Connected, ConnectionState.Reconnecting, true)]
    [InlineData(ConnectionState.Reconnecting, ConnectionState.Connected, true)]
    [InlineData(ConnectionState.Connected, ConnectionState.Suspended, true)]
    [InlineData(ConnectionState.Suspended, ConnectionState.Connecting, true)]
    [InlineData(ConnectionState.Suspended, ConnectionState.Connected, false)]
    [InlineData(ConnectionState.AdbNotFound, ConnectionState.Connected, false)]
    [InlineData(ConnectionState.Reconnecting, ConnectionState.Pairing, true)]
    [InlineData(ConnectionState.Connecting, ConnectionState.Pairing, true)]
    [InlineData(ConnectionState.Suspended, ConnectionState.Pairing, false)]
    public void Transitions_follow_the_table(ConnectionState from, ConnectionState to, bool allowed) =>
        Assert.Equal(allowed, ConnectionStateMachine.CanTransition(from, to));

    [Fact]
    public void Every_state_can_be_suspended_or_is_suspended()
    {
        foreach (var state in Enum.GetValues<ConnectionState>())
            Assert.True(ConnectionStateMachine.CanTransition(state, ConnectionState.Suspended), state.ToString());
    }

    [Fact]
    public void Rejected_transition_keeps_the_state_and_raises_nothing()
    {
        var machine = new ConnectionStateMachine(NullLogger.Instance);
        machine.TryTransition(new(ConnectionState.Suspended));
        var changes = 0;
        machine.Changed += (_, _) => changes++;

        Assert.False(machine.TryTransition(new(ConnectionState.Connected)));
        Assert.Equal(ConnectionState.Suspended, machine.Current.State);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void RepeatLimiter_suppresses_repeats_and_reports_the_count()
    {
        var time = new ManualTime();
        var limiter = new RepeatLimiter(time, () => TimeSpan.FromSeconds(60));
        Assert.True(limiter.ShouldEmit("a", out _));
        Assert.False(limiter.ShouldEmit("a", out _));
        Assert.False(limiter.ShouldEmit("a", out _));
        Assert.True(limiter.ShouldEmit("b", out _));
        time.Advance(61);
        Assert.True(limiter.ShouldEmit("a", out var suppressed));
        Assert.Equal(2, suppressed);
    }

    [Fact]
    public void Redaction_hides_the_pairing_password_in_commands_and_output()
    {
        string[] arguments = ["pair", "192.168.1.5:40001", "S3cretPass"];
        Assert.Equal("adb pair 192.168.1.5:40001 ******", Redaction.CommandLine(arguments));
        Assert.DoesNotContain("S3cretPass", Redaction.Output(arguments, "bad password S3cretPass"));
        string[] withOptions = ["-P", "5037", "pair", "10.0.0.2:1", "123456"];
        Assert.DoesNotContain("123456", Redaction.CommandLine(withOptions));
        Assert.Equal("adb -s pair shell ls", Redaction.CommandLine(["-s", "pair", "shell", "ls"]));
    }
}
