using Microsoft.Extensions.Logging;
using static Scadex.Modules.Modbus.Tests.ModbusTestHelpers;

namespace Scadex.Modules.Modbus.Tests;

/// <summary>A logger that keeps the level of each line.</summary>
internal sealed class LevelLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
    }
    public List<(LogLevel Level, string Message)> Moves()
    {
        lock (Entries) return [.. Entries.Where(entry => entry.Message.Contains(" -> ", StringComparison.Ordinal))];
    }
}

/// <summary>The words a connection's link reports for itself, and the moves it makes between them. No device needed.</summary>
public sealed class LinkStateTests
{
    [Fact]
    public void The_states_keep_the_words_the_status_shows()
    {
        Assert.Equal(["connecting", "connected", "disconnected", "stopped"], Enum.GetValues<LinkState>().Select(LinkStates.Wire));
    }

    [Fact]
    public void A_stopped_link_stays_stopped_and_one_that_is_up_can_only_be_lost_or_stopped()
    {
        foreach (var to in Enum.GetValues<LinkState>())
            Assert.False(LinkStates.CanMove(LinkState.Stopped, to));
        Assert.False(LinkStates.CanMove(LinkState.Connected, LinkState.Connecting));
        Assert.True(LinkStates.CanMove(LinkState.Connected, LinkState.Disconnected));
        Assert.True(LinkStates.CanMove(LinkState.Disconnected, LinkState.Connecting));
        Assert.False(LinkStates.CanMove(LinkState.Disconnected, LinkState.Connected));
        Assert.True(LinkStates.CanMove(LinkState.Connecting, LinkState.Connected));
    }

    [Fact]
    public async Task A_modbus_link_logs_a_loss_loudly_a_recovery_plainly_and_its_retries_quietly()
    {
        var log = new LevelLogger();
        var link = new ModbusLink(Config(1), new FakeModbusTags(), log);
        Assert.Equal(LinkState.Connecting, link.State);

        link.Transition(LinkState.Connected, "the connection is open");
        link.Transition(LinkState.Disconnected, "the device hung up");
        link.Transition(LinkState.Connected, "no such move");
        link.Transition(LinkState.Connecting, "trying to connect");
        await link.DisposeAsync();

        Assert.Equal(
            [
                (LogLevel.Information, "Modbus connection Test device: connecting -> connected (the connection is open)"),
                (LogLevel.Warning, "Modbus connection Test device: connected -> disconnected (the device hung up)"),
                (LogLevel.Debug, "Modbus connection Test device: disconnected -> connecting (trying to connect)"),
                (LogLevel.Information, "Modbus connection Test device: connecting -> stopped (the link was shut down)"),
            ],
            log.Moves());
    }
}
