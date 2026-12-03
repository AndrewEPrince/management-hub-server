using System.Collections.Concurrent;

namespace GMHub.Server;

/// <summary>Who is writing in a shared note right now.</summary>
public sealed record NoteHold(string Id, string Name);

/// <summary>
/// One person at a time in a shared note.
///
/// A note the GM and AGMs share — on a player in Current Rosters, on a shortlisted player in
/// the Roster Planner — is one piece of text. Two people typing in it at once would each
/// save over the other. So whoever starts writing holds it: everyone else sees the box
/// marked and cannot type in it until they are done.
///
/// A hold is kept only in memory and lapses by itself. The page renews it every few seconds
/// while the box is in use, so someone who closes their laptop mid-sentence does not leave a
/// note locked: it frees itself a little later. Nothing here is saved; restarting the server
/// simply forgets who was typing.
/// </summary>
public sealed class NoteLocks : IDisposable
{
    /// <summary>How long a hold lasts without being renewed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);

    /// <summary>A note is named by what it is on: "roster:RSC012345" for a player in Current
    /// Rosters, "shortlist:42" for a shortlisted player in the Roster Planner.</summary>
    public static bool IsKey(string? key)
        => key is not null && System.Text.RegularExpressions.Regex.IsMatch(key, "^(roster|shortlist):[A-Za-z0-9_-]{1,40}$");

    private readonly ConcurrentDictionary<string, (NoteHold By, DateTime Until)> _held = new();
    private readonly LiveUpdates _live;
    private readonly Timer _sweep;

    public NoteLocks(LiveUpdates live)
    {
        _live = live;
        // Lapsed holds are noticed here, so everyone else's page is told the note is free
        // even though the person who held it never said so.
        _sweep = new Timer(_ => { if (DropLapsed()) Announce(); }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>Takes or renews a hold. Null when it is now this person's; otherwise who has it.</summary>
    public NoteHold? Hold(string key, string id, string name)
    {
        var now = DateTime.UtcNow;
        var mine = (new NoteHold(id, name), now + Lifetime);
        var isNew = false;
        var result = _held.AddOrUpdate(key,
            _ => { isNew = true; return mine; },
            (_, current) =>
            {
                if (current.By.Id == id) return mine;                 // renewing my own
                if (current.Until <= now) { isNew = true; return mine; }   // theirs has lapsed
                return current;
            });
        if (result.By.Id != id) return result.By;
        if (isNew) Announce();
        return null;
    }

    /// <summary>Lets go of a hold, if it is this person's.</summary>
    public void Release(string key, string id)
    {
        if (_held.TryGetValue(key, out var current) && current.By.Id == id && _held.TryRemove(key, out _)) Announce();
    }

    /// <summary>Who holds this note, if someone other than <paramref name="id"/> does.</summary>
    public NoteHold? HeldByAnother(string key, string id)
        => _held.TryGetValue(key, out var current) && current.Until > DateTime.UtcNow && current.By.Id != id ? current.By : null;

    /// <summary>Every note being written in right now, and by whom.</summary>
    public IReadOnlyDictionary<string, NoteHold> All()
    {
        var now = DateTime.UtcNow;
        return _held.Where(h => h.Value.Until > now).ToDictionary(h => h.Key, h => h.Value.By);
    }

    private bool DropLapsed()
    {
        var now = DateTime.UtcNow;
        var dropped = false;
        foreach (var held in _held.Where(h => h.Value.Until <= now).ToList())
            dropped |= _held.TryRemove(held.Key, out _);
        return dropped;
    }

    /// <summary>Tells the GM's and AGMs' open pages who is writing where.</summary>
    private void Announce() => _live.Publish("note.locks", new { locks = All().ToDictionary(h => h.Key, h => new { id = h.Value.Id, name = h.Value.Name }) });

    public void Dispose() => _sweep.Dispose();
}
