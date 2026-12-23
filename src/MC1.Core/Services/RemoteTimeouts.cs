using MC1.Core.Models;
using MeshCore;

namespace MC1.Core.Services;

/// <summary>How long the app waits for a remote node (same limits as MeshCore One 1.8 and later).</summary>
public static class RemoteTimeouts
{
    public static readonly TimeSpan LoginMaximum = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan CliDefault = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CliMaximum = TimeSpan.FromSeconds(40);
    /// <summary>After a repaired route: the node sends its own path back a moment later.</summary>
    public static readonly TimeSpan PathSettle = TimeSpan.FromSeconds(2);
    /// <summary>After a repair that didn't help, the stored path isn't touched again for this long.</summary>
    public static readonly TimeSpan FailedRepairWindow = TimeSpan.FromMinutes(2);

    /// <summary>A login waits 5 s plus 5 s per hop over a known path, and always 40 s when it's flooded.</summary>
    public static TimeSpan Login(MessageSentInfo sent, int hops)
    {
        var byRoute = sent.IsFlood ? LoginMaximum : TimeSpan.FromSeconds(5 + 5 * hops);
        var byRadio = TimeSpan.FromMilliseconds(Math.Ceiling(sent.SuggestedTimeoutMs * 2.5));
        var longest = byRoute > byRadio ? byRoute : byRadio;
        return longest < LoginMaximum ? longest : LoginMaximum;
    }

    public static TimeSpan Cli(MessageSentInfo sent, TimeSpan requested)
    {
        var byRadio = TimeSpan.FromMilliseconds(sent.SuggestedTimeoutMs * 2.0);
        var longest = requested > byRadio ? requested : byRadio;
        return longest < CliMaximum ? longest : CliMaximum;
    }
}
