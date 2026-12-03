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
/// with a payload — a sync's progress — are the hub's own, and go only to the GM and AGMs.
/// </summary>
public sealed class LiveUpdates
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConcurrentDictionary<Guid, (Channel<string> Lines, bool Staff)> _listeners = new();

    /// <param name="staff">Whether this listener is the GM or an AGM, and so hears hub events.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(bool staff)
    {
        // Bounded, dropping the oldest: a page that has stopped reading must not hold on to
        // everything said since. It asks afresh when it comes back anyway.
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _listeners[id] = (lines, staff);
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

    /// <summary>Sends one of the hub's own events to the GM's and AGMs' pages.</summary>
    public void Publish(string name, object payload)
    {
        var line = $"event: hub\ndata: {JsonSerializer.Serialize(new { @event = name, payload }, Json)}\n\n";
        foreach (var listener in _listeners.Values.Where(l => l.Staff)) listener.Lines.Writer.TryWrite(line);
    }
}
