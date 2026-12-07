using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace GMHub.Server;

/// <summary>
/// What the server says to open pages without being asked.
///
/// Two kinds of thing are said. "Something changed" goes to everyone, and carries nothing:
/// each page then asks for its own view in the ordinary way, through the ordinary checks, so
/// nothing reaches someone here that they could not have asked for themselves. Named events
/// with a payload — a sync's progress — are the hub's own, and go only to the GM and AGMs,
/// as they are when each event is sent rather than when the page first connected.
/// </summary>
public sealed class LiveUpdates
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConcurrentDictionary<Guid, (Channel<string> Lines, Func<bool> IsStaff)> _listeners = new();

    /// <param name="staff">Whether this listener is the GM or an AGM, and so hears hub events.
    /// Fixed for the life of the listener: a page uses the overload that asks each time.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(bool staff) => Listen(() => staff);

    /// <param name="isStaff">Asked afresh before each hub event is sent: whether this listener
    /// is, at that moment, the GM or an active AGM by the role they are acting in. A page stays
    /// open for hours, and in that time its owner may be made a scout, be removed, or (the GM)
    /// switch to looking as a scout; from then on it hears no hub event.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(Func<bool> isStaff)
    {
        // Bounded, dropping the oldest: a page that has stopped reading must not hold on to
        // everything said since. It asks afresh when it comes back anyway.
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _listeners[id] = (lines, isStaff);
        return (id, lines.Reader);
    }

    public void StopListening(Guid id)
    {
        if (_listeners.TryRemove(id, out var gone)) gone.Lines.Writer.TryComplete();
    }

    /// <summary>Tells every open page that something about the team or its lists changed.</summary>
    public void Changed()
    {
        foreach (var listener in _listeners.Values) listener.Lines.Writer.TryWrite("data: changed\n\n");
    }

    /// <summary>
    /// Tells every open page that the franchise's logo changed, so the pages that show it (the
    /// scouting page and the Team page among them) draw it again. Like <see cref="Changed"/>,
    /// it carries nothing: the logo is public, and each page asks for it the ordinary way.
    /// </summary>
    public void BrandingChanged()
    {
        foreach (var listener in _listeners.Values) listener.Lines.Writer.TryWrite("event: branding\ndata: changed\n\n");
    }

    /// <summary>Sends one of the hub's own events to the GM's and AGMs' pages.</summary>
    public void Publish(string name, object payload)
    {
        var line = $"event: hub\ndata: {JsonSerializer.Serialize(new { @event = name, payload }, Json)}\n\n";
        foreach (var listener in _listeners.Values)
            if (StillStaff(listener.IsStaff)) listener.Lines.Writer.TryWrite(line);
    }

    // A check that cannot be answered counts as no: a hub event is never sent on a guess.
    private static bool StillStaff(Func<bool> isStaff)
    {
        try { return isStaff(); }
        catch (Exception) { return false; }
    }
}
