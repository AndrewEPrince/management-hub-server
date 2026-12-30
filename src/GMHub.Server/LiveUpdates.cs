using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace GMHub.Server;

/// <summary>Who an open page belongs to, for the hub's own events (see <see cref="LiveUpdates.Publish"/>).</summary>
public enum LiveAudience
{
    /// <summary>A scout, someone waiting to be accepted, or nobody: hears no hub event.</summary>
    None,
    /// <summary>An elevated scout: hears that something changed, never what (see <see cref="LiveUpdates.ForElevated"/>).</summary>
    Elevated,
    /// <summary>The GM or an AGM: hears every hub event whole.</summary>
    Staff,
}

/// <summary>
/// What the server says to open pages without being asked.
///
/// Two kinds of thing are said. "Something changed" goes to everyone, and carries nothing:
/// each page then asks for its own view in the ordinary way, through the ordinary checks, so
/// nothing reaches someone here that they could not have asked for themselves. Named events
/// with a payload — a sync's progress — are the hub's own, and go whole only to the GM and AGMs,
/// as they are when each event is sent rather than when the page first connected.
///
/// An elevated scout's pages are the hub's pages too, and would never refresh if they heard
/// none of these. So they hear the events on a short list, each emptied of what it said: the
/// name tells the page to ask again, and what it is then answered is checked and filtered like
/// any other request of theirs.
/// </summary>
public sealed class LiveUpdates
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The hub events an elevated scout hears with nothing in them: the name alone, which says
    /// "read that again". What they carry for the GM and AGMs is about every tier (a longlist
    /// card's id, a note's text, who is writing where, what a sync said), so none of it is sent.
    /// </summary>
    private static readonly HashSet<string> EmptiedForElevated =
    [
        "schedule.saved", "branding.saved", "backdrop.saved", "live.reconnected",
        "sync.started", "sync.progress", "sync.finished",
        "longlist.changed", "ratings.leftout", "dnd.saved", "note.saved", "note.locks",
    ];

    private readonly ConcurrentDictionary<Guid, (Channel<string> Lines, Func<LiveAudience> Audience)> _listeners = new();

    /// <param name="staff">Whether this listener is the GM or an AGM, and so hears hub events.
    /// Fixed for the life of the listener: a page uses the overload that asks each time.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(bool staff) => Listen(() => staff);

    /// <param name="isStaff">Asked afresh before each hub event is sent: whether this listener
    /// is, at that moment, the GM or an active AGM by the role they are acting in.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(Func<bool> isStaff)
        => Listen(() => isStaff() ? LiveAudience.Staff : LiveAudience.None);

    /// <param name="audience">Asked afresh before each hub event is sent: who this listener is at
    /// that moment, by the role they are acting in. A page stays open for hours, and in that
    /// time its owner may be made a scout or an elevated scout, be removed, or (the GM) switch
    /// to looking as one; from then on it hears what that role hears.</param>
    public (Guid Id, ChannelReader<string> Lines) Listen(Func<LiveAudience> audience)
    {
        // Bounded, dropping the oldest: a page that has stopped reading must not hold on to
        // everything said since. It asks afresh when it comes back anyway.
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _listeners[id] = (lines, audience);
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

    /// <summary>Sends one of the hub's own events: whole to the GM's and AGMs' pages, and as
    /// <see cref="ForElevated"/> has it (or not at all) to an elevated scout's.</summary>
    public void Publish(string name, object payload)
    {
        var whole = Line(name, payload);
        var cut = ForElevated(name, payload) is { } theirs ? Line(name, theirs) : null;
        foreach (var listener in _listeners.Values)
        {
            var line = Who(listener.Audience) switch
            {
                LiveAudience.Staff => whole,
                LiveAudience.Elevated => cut,
                _ => null,
            };
            if (line is not null) listener.Lines.Writer.TryWrite(line);
        }
    }

    /// <summary>
    /// What an elevated scout's page is sent of a hub event, or null when it is sent nothing.
    /// An event this does not know by name is not sent: one the hub or the server gains later
    /// stays the GM's and AGMs' until it is put here.
    ///
    /// Two are sent as they are, because there is nothing in them of any tier or anyone's
    /// writing: the scouting criteria's revision (they read the criteria themselves) and the
    /// version a restarting server is coming back as (the page reloads when it sees it). The
    /// rest of the list are sent empty. Never sent at all: an update's progress.
    /// </summary>
    public static object? ForElevated(string name, object payload) => name switch
    {
        "criteria.saved" or "server.restarting" => payload,
        _ when EmptiedForElevated.Contains(name) => new { },
        _ => null,
    };

    private static string Line(string name, object payload)
        => $"event: hub\ndata: {JsonSerializer.Serialize(new { @event = name, payload }, Json)}\n\n";

    // A check that cannot be answered counts as nobody: a hub event is never sent on a guess.
    private static LiveAudience Who(Func<LiveAudience> audience)
    {
        try { return audience(); }
        catch (Exception) { return LiveAudience.None; }
    }
}
