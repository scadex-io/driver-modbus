using Microsoft.Extensions.Logging;

namespace Scadex.Modules.Modbus;

/// <summary>
/// Where a connection's link to its server is, as the status says it. It records what the connection loop has seen and done, and
/// does not decide anything: how and when the loop reconnects is the same as before.
/// </summary>
internal enum LinkState
{
    /// <summary>Starting up, or making an attempt to connect.</summary>
    Connecting,
    Connected,
    /// <summary>The link is down: lost, or the last attempt failed. The loop tries again.</summary>
    Disconnected,
    /// <summary>The link has been shut down.</summary>
    Stopped,
}

internal static class LinkStates
{
    /// <summary>The words the status shows. They are part of the contract.</summary>
    public static string Wire(this LinkState state) => state switch
    {
        LinkState.Connecting => "connecting",
        LinkState.Connected => "connected",
        LinkState.Disconnected => "disconnected",
        LinkState.Stopped => "stopped",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>Stopped is the end. Otherwise a link that is down goes on to try again, and one that is up can only be lost or stopped.</summary>
    public static bool CanMove(LinkState from, LinkState to) => (from, to) switch
    {
        (LinkState.Stopped, _) => false,
        (_, LinkState.Stopped) => true,
        (LinkState.Connecting, LinkState.Connected or LinkState.Disconnected) => true,
        (LinkState.Connected, LinkState.Disconnected) => true,
        (LinkState.Disconnected, LinkState.Connecting) => true,
        _ => false,
    };

    /// <summary>
    /// Whether a move is worth a line in the log at Information or above: the link coming up, or going down after it was up. The
    /// retries of a link that is down move between connecting and disconnected every few seconds, and are logged quietly.
    /// </summary>
    public static LogLevel LevelOf(LinkState from, LinkState to) =>
        from == LinkState.Connected && to == LinkState.Disconnected ? LogLevel.Warning
        : to == LinkState.Connected || to == LinkState.Stopped ? LogLevel.Information
        : LogLevel.Debug;
}
