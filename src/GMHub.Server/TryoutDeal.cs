namespace GMHub.Server;

/// <summary>One game of a tryout: a lobby's Blue and Orange in one round, with its series score
/// once one has been typed in.</summary>
/// <param name="ByHand">Its lineup was set by hand (Edit on the game), so it is kept as it stands.</param>
public sealed record TryoutGame(int Round, int Lobby, IReadOnlyList<int> Blue, IReadOnlyList<int> Orange,
    int? BlueWins = null, int? OrangeWins = null, bool ByHand = false)
{
    /// <summary>A score has been typed in, so the game happened as it stands and is never changed.</summary>
    public bool Scored => BlueWins is not null || OrangeWins is not null;

    /// <summary>Never dealt again: it has a score, or its lineup was set by hand.</summary>
    public bool Held => Scored || ByHand;
}

/// <summary>A round to write again: the games in it that have no score yet (any with a score are
/// left where they are) and who sits it out.</summary>
public sealed record TryoutRoundPlan(int Round, IReadOnlyList<TryoutGame> Games, IReadOnlyList<int> Bench);

/// <param name="Rewrite">The rounds whose unscored games and bench change.</param>
/// <param name="Rounds">How many rounds the tryout now has. Unscored games past it go.</param>
/// <param name="FinalRound">The last game with the always-in players, or null if there is none.</param>
public sealed record TryoutDealResult(IReadOnlyList<TryoutRoundPlan> Rewrite, int Rounds, int? FinalRound);

/// <summary>
/// Deals a tryout's games, the server's way (the desktop hub's dealer, TryoutRotations, knows
/// nothing of people left out or always in).
///
/// A game with a score is kept exactly as it was played, whoever has been left out or brought
/// back since. Every game without one is dealt again from the people in the tryout now, so
/// leaving someone out or bringing them back only changes the games still to come.
///
/// The order things count in, each one only deciding between choices the one before leaves tied
/// (the GM's order, 2026-12-11):
///   1. Everyone sits out the same amount. Who plays a round: the always-in players, then
///      whoever has sat out most, then whoever has played least.
///   2. Teams are different rosters: a team of three that has played together before is the
///      last resort, and then as few teammates who have shared a team before as there can be.
///   3. Teams are even by wins: each player's share of the games they have won in this tryout
///      (so everyone starts even), and the two teams' totals as close as they can be.
///
/// Always-in players play every round. Over the tryout, everyone else gets at least one turn
/// on an always-in player's team, and two always-in players in the same lobby go on opposite
/// teams; both come before 2 and 3. With one or two of them, the last game puts them on one
/// team with the player they have won the most games with.
///
/// A game whose lineup was set by hand is kept the way a game with a score is: its round is
/// kept as a round with a score in it is (see KeepPlayed), wherever in the tryout it falls, and
/// it counts for who has sat out and who has played with whom as any dealt round does. It has
/// no result, so it does not count towards anyone's wins, and it does not make the tryout any
/// longer: one past the tryout's last round goes with that round. Whoever calls this says a
/// game is set by hand only while everyone in it is still in the tryout (or it has a score).
/// </summary>
public static class TryoutDeal
{
    public const int PerLobby = 6;

    /// <summary>A tryout is at least this many rounds, as the hub's was.</summary>
    public const int MinRounds = 10;

    /// <summary>However many it would take to give everyone a turn with the always-in players.</summary>
    public const int MaxRounds = 60;

    public static TryoutDealResult Deal(
        IReadOnlyList<int> included,
        IReadOnlySet<int> always,
        IReadOnlyList<TryoutGame> stored,
        IReadOnlyDictionary<int, IReadOnlyList<int>> storedBench,
        int? previousFinal = null)
    {
        var state = new State(included.Distinct().OrderBy(s => s).ToList(), always, stored);
        var byRound = stored.GroupBy(g => g.Round).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Lobby).ToList());
        var lastScored = stored.Where(g => g.Scored).Select(g => g.Round).DefaultIfEmpty(0).Max();
        var rewrite = new List<TryoutRoundPlan>();

        // Too few to field two teams: only the games already played stand.
        if (state.Included.Count < PerLobby)
        {
            foreach (var (played, games) in byRound)
                if (played <= lastScored && games.Any(g => !g.Scored))
                    rewrite.Add(new TryoutRoundPlan(played, [], storedBench.TryGetValue(played, out var b) ? b : []));
            return new TryoutDealResult(rewrite, lastScored, previousFinal is { } kept && kept <= lastScored ? kept : null);
        }

        var lobbies = state.Included.Count / PerLobby;
        var finalApplies = state.Always.Count is 1 or 2;
        int? finalRound = null;
        var round = 0;

        // The last game, as it was last dealt (lobby 1 of its round), when that round has a score
        // in it: it has been played, or is being played beside a lobby that has finished. Either
        // way it stays the last game, and there is not another.
        var finalHeld = finalApplies && previousFinal is { } pf && pf <= lastScored
            && byRound.TryGetValue(pf, out var finalGames) && finalGames.Any(x => x.Scored)
            && finalGames.Any(x => x.Lobby == 1 && (x.Scored || x.Blue.Concat(x.Orange).All(state.IsIncluded)));
        if (finalHeld) finalRound = previousFinal;

        while (true)
        {
            round++;
            if (round <= lastScored)
            {
                var games = byRound.TryGetValue(round, out var g) ? g : [];
                if (games.Any(x => x.Held)) KeepPlayed(state, round, games, storedBench, rewrite);
                else rewrite.Add(state.Play(round, state.Fresh(round, lobbies, final: false)));
                continue;
            }

            // A round still to come with a game set by hand in it is kept, not dealt.
            var byHand = byRound.TryGetValue(round, out var set) && set.Any(x => x.ByHand) ? set : null;
            var done = round - 1;
            if (state.Always.Count == 0)
            {
                if (done >= Math.Max(MinRounds, lastScored)) break;
            }
            else
            {
                var covered = state.Covered();
                if ((!finalApplies || finalHeld) && covered && done >= Math.Max(MinRounds, lastScored)) break;
                // The last game is played or under way: nothing comes after it, unless someone
                // still has to have their turn with the always-in players.
                if (finalHeld && covered) break;
                if (finalApplies && !finalHeld && covered && done >= MinRounds - 1)
                {
                    // (Set by hand, the last round is still the last: its games are the GM's.)
                    if (byHand is not null) KeepPlayed(state, round, byHand, storedBench, rewrite);
                    else rewrite.Add(state.Play(round, state.Fresh(round, lobbies, final: true)));
                    finalRound = round;
                    break;
                }
            }
            if (round > MaxRounds) break;
            if (byHand is not null) KeepPlayed(state, round, byHand, storedBench, rewrite);
            else rewrite.Add(state.Play(round, state.Fresh(round, lobbies, final: false)));
        }

        var rounds = Math.Max(Math.Max(lastScored, round - 1), finalRound ?? 0);
        // Regular rounds dealt after a held last game (someone new still needs their turn) make
        // it no longer the last.
        if (finalHeld && rounds > finalRound) finalRound = null;
        return new TryoutDealResult(rewrite, rounds, finalRound);
    }

    /// <summary>
    /// A round with a score in it, or with a game set by hand. Its scored games stand, and so
    /// does any game without a score yet (it may well be under way, or it is the one set by hand)
    /// unless someone in it has been left out or removed. That game is dealt again from the
    /// people sitting the round out, if there are six of them.
    /// </summary>
    private static void KeepPlayed(State state, int round, List<TryoutGame> games,
        IReadOnlyDictionary<int, IReadOnlyList<int>> storedBench, List<TryoutRoundPlan> rewrite)
    {
        var kept = games.Where(g => g.Scored || g.Blue.Concat(g.Orange).All(state.IsIncluded)).ToList();
        var dropped = games.Count - kept.Count;
        var unscored = games.Any(g => !g.Scored);

        if (!unscored)
        {
            // Played in full: nothing about it changes, including who sat it out then.
            state.Record(games, storedBench.TryGetValue(round, out var bench) ? bench : []);
            return;
        }

        var all = new List<TryoutGame>(kept);
        if (dropped > 0)
        {
            var playing = kept.SelectMany(g => g.Blue.Concat(g.Orange)).ToHashSet();
            var free = state.Order(state.Included.Where(s => !playing.Contains(s))).ToList();
            var extra = Math.Min(dropped, free.Count / PerLobby);
            if (extra > 0)
            {
                // Always-in players among them play this game too.
                var court = state.ChooseCourt(free, extra * PerLobby, state.Always.Where(free.Contains).ToList());
                var taken = kept.Select(g => g.Lobby).ToHashSet();
                var number = 1;
                foreach (var group in state.Group(court, extra, final: false, top: null))
                {
                    while (taken.Contains(number)) number++;
                    var (blue, orange) = state.Split(group, together: null);
                    all.Add(new TryoutGame(round, number, blue, orange));
                    taken.Add(number);
                }
            }
        }
        var plan = state.Play(round, all);
        rewrite.Add(plan with { Games = plan.Games.Where(g => !g.Scored).ToList() });
    }

    private sealed class State
    {
        public readonly List<int> Included;
        public readonly List<int> Always;
        private readonly HashSet<int> _included;
        private readonly Dictionary<int, int> _played = new();
        private readonly Dictionary<int, int> _sat = new();
        private readonly Dictionary<(int, int), int> _together = new();
        private readonly HashSet<string> _teams = new();
        private readonly Dictionary<int, double> _strength = new();
        private readonly IReadOnlyList<TryoutGame> _scored;

        public State(List<int> included, IReadOnlySet<int> always, IReadOnlyList<TryoutGame> stored)
        {
            Included = included;
            _included = included.ToHashSet();
            Always = included.Where(always.Contains).ToList();
            _scored = stored.Where(g => g.Scored).ToList();

            // Each player's share of the games they have won in this tryout, pulled towards
            // even until there are results to go on: no games is 0.5, 1–0 is 0.67, not 1.
            var won = new Dictionary<int, int>();
            var lost = new Dictionary<int, int>();
            foreach (var g in _scored)
            {
                foreach (var s in g.Blue) { Add(won, s, g.BlueWins ?? 0); Add(lost, s, g.OrangeWins ?? 0); }
                foreach (var s in g.Orange) { Add(won, s, g.OrangeWins ?? 0); Add(lost, s, g.BlueWins ?? 0); }
            }
            foreach (var s in included)
            {
                var w = won.GetValueOrDefault(s);
                var l = lost.GetValueOrDefault(s);
                _strength[s] = (w + 1.0) / (w + l + 2.0);
            }
        }

        public bool IsIncluded(int seat) => _included.Contains(seat);

        private static void Add(Dictionary<int, int> map, int key, int by) => map[key] = map.GetValueOrDefault(key) + by;

        private int Together(int a, int b) => _together.GetValueOrDefault(a < b ? (a, b) : (b, a));

        /// <summary>Everyone has had a turn on each always-in player's team.</summary>
        public bool Covered()
            => Always.All(a => Included.Where(c => !Always.Contains(c)).All(c => Together(a, c) > 0));

        private int Missing(int seat) => Always.Count(a => Together(a, seat) == 0);

        /// <summary>Who should play next: whoever has sat out most, then whoever has played
        /// least, then whoever still needs a turn with an always-in player.</summary>
        public IEnumerable<int> Order(IEnumerable<int> seats)
            => seats.OrderByDescending(s => _sat.GetValueOrDefault(s))
                .ThenBy(s => _played.GetValueOrDefault(s))
                .ThenByDescending(Missing)
                .ThenBy(s => s);

        public List<int> ChooseCourt(IEnumerable<int> from, int size, IReadOnlyList<int> forced)
        {
            var court = forced.Take(size).ToList();
            court.AddRange(Order(from.Where(s => !court.Contains(s))).Take(size - court.Count));
            return court;
        }

        /// <summary>A round dealt from nothing: who plays, in which lobby, on which team.</summary>
        public List<TryoutGame> Fresh(int round, int lobbies, bool final)
        {
            var always = Always.OrderBy(s => _played.GetValueOrDefault(s)).ThenBy(s => s).ToList();
            int? top = final ? Top() : null;
            var forced = top is { } t ? always.Append(t).ToList() : always;
            var court = ChooseCourt(Included, lobbies * PerLobby, forced);

            var games = new List<TryoutGame>();
            var lobby = 0;
            foreach (var group in Group(court, lobbies, final, top))
            {
                lobby++;
                var together = final && lobby == 1 && top is { } best ? always.Append(best).ToHashSet() : null;
                var (blue, orange) = Split(group, together);
                games.Add(new TryoutGame(round, lobby, blue, orange));
            }
            return games;
        }

        /// <summary>
        /// The player the always-in players have won most with: the games their team won
        /// while that player was on it, counted for each always-in player on it.
        /// </summary>
        private int? Top()
        {
            var always = Always.ToHashSet();
            var won = new Dictionary<int, int>();
            var lost = new Dictionary<int, int>();
            foreach (var g in _scored)
            {
                foreach (var (team, w, l) in new[] { (g.Blue, g.BlueWins ?? 0, g.OrangeWins ?? 0), (g.Orange, g.OrangeWins ?? 0, g.BlueWins ?? 0) })
                {
                    var with = team.Count(always.Contains);
                    if (with == 0) continue;
                    foreach (var s in team.Where(s => !always.Contains(s)))
                    {
                        Add(won, s, w * with);
                        Add(lost, s, l * with);
                    }
                }
            }
            var candidates = Included.Where(s => !always.Contains(s)).ToList();
            if (candidates.Count == 0) return null;
            return candidates
                .OrderByDescending(s => won.GetValueOrDefault(s))
                .ThenByDescending(s => (won.GetValueOrDefault(s) + 1.0) / (won.GetValueOrDefault(s) + lost.GetValueOrDefault(s) + 2.0))
                .ThenByDescending(s => _strength[s])
                .ThenBy(s => s)
                .First();
        }

        /// <summary>
        /// Puts the players on court into lobbies. The always-in players are spread one to a
        /// lobby (all into the first, for the last game), each with the people who have had
        /// fewest turns on their team; then each lobby is filled with people who have shared a
        /// team least with those already in it.
        /// </summary>
        public List<List<int>> Group(List<int> court, int lobbies, bool final, int? top)
        {
            var groups = Enumerable.Range(0, lobbies).Select(_ => new List<int>()).ToList();
            var always = court.Where(Always.Contains).ToList();
            var pool = court.Where(s => !Always.Contains(s) && s != top).ToList();

            if (final && top is { } best)
            {
                groups[0].AddRange(always);
                groups[0].Add(best);
            }
            else
            {
                for (var i = 0; i < always.Count; i++) groups[i % lobbies].Add(always[i]);
                foreach (var group in groups)
                {
                    var theirs = group.Where(Always.Contains).ToList();
                    if (theirs.Count == 0) continue;
                    var want = Math.Min(2 * theirs.Count, PerLobby - group.Count);
                    var picked = pool
                        .Select((s, i) => (s, i))
                        .OrderBy(x => theirs.Sum(a => Together(a, x.s)))
                        .ThenBy(x => x.i)
                        .Take(want).Select(x => x.s).ToList();
                    group.AddRange(picked);
                    pool.RemoveAll(picked.Contains);
                }
            }

            foreach (var group in groups)
            {
                while (group.Count < PerLobby && pool.Count > 0)
                {
                    var next = group.Count == 0
                        ? pool[0]
                        : pool.Select((s, i) => (s, i))
                            .OrderBy(x => group.Sum(g => Together(g, x.s)))
                            .ThenBy(x => x.i)
                            .First().s;
                    group.Add(next);
                    pool.Remove(next);
                }
            }
            return groups;
        }

        /// <summary>The best of the ten ways to split six into two teams of three (see the class
        /// comment for the order things count in).</summary>
        /// <param name="together">Players who must be on one team (the last game's); they play Blue.</param>
        public (int[] Blue, int[] Orange) Split(List<int> group, IReadOnlySet<int>? together)
        {
            var anchor = group[0];
            var rest = group.Skip(1).ToArray();
            int[]? bestBlue = null, bestOrange = null;
            (int, int, int, int, double)? bestCost = null;

            for (var i = 0; i < rest.Length; i++)
            for (var j = i + 1; j < rest.Length; j++)
            {
                var blue = new[] { anchor, rest[i], rest[j] };
                var orange = rest.Where(s => s != rest[i] && s != rest[j]).ToArray();
                // The players who must share a team play Blue, wherever the anchor ends up.
                if (together is not null && !together.All(blue.Contains))
                {
                    if (!together.All(orange.Contains)) continue;
                    (blue, orange) = (orange, blue);
                }
                var cost = Cost(blue, orange, constrained: together is not null);
                if (bestCost is { } best && cost.CompareTo(best) >= 0) continue;
                bestCost = cost;
                bestBlue = blue;
                bestOrange = orange;
            }

            // A lobby of fewer than six (never dealt, but stored games can be anything) splits in half.
            if (bestBlue is null)
            {
                bestBlue = [.. group.Take(group.Count / 2)];
                bestOrange = [.. group.Skip(group.Count / 2)];
            }
            return ([.. bestBlue.OrderBy(s => s)], [.. bestOrange!.OrderBy(s => s)]);
        }

        /// <summary>
        /// What a split costs, compared item by item: a later item only counts between splits the
        /// earlier ones leave tied.
        ///   AlwaysTogether  always-in players on one team when they could be on opposite ones
        ///   TurnsWithAlways turns people have already had on the always-in players' teams
        ///   RepeatedTeams   teams of three that have played together before (different rosters)
        ///   SharedPairs     teammates who have shared a team before (different rosters)
        ///   Uneven          how far apart the teams' win shares are (even by wins)
        /// </summary>
        private (int AlwaysTogether, int TurnsWithAlways, int RepeatedTeams, int SharedPairs, double Uneven) Cost(
            int[] blue, int[] orange, bool constrained)
        {
            var alwaysBlue = blue.Count(Always.Contains);
            var alwaysOrange = orange.Count(Always.Contains);
            var alwaysTogether = constrained ? 0 : Math.Max(0, Math.Abs(alwaysBlue - alwaysOrange) - (alwaysBlue + alwaysOrange) % 2);

            int turns = 0, shared = 0, repeated = 0;
            foreach (var team in new[] { blue, orange })
            {
                if (_teams.Contains(TeamKey(team))) repeated++;
                for (var i = 0; i < team.Length; i++)
                for (var j = i + 1; j < team.Length; j++)
                {
                    var (a, b) = (team[i], team[j]);
                    var aAlways = Always.Contains(a);
                    var bAlways = Always.Contains(b);
                    if (aAlways != bAlways) turns += Together(a, b);
                    else if (!aAlways) shared += Together(a, b);
                }
            }

            // Rounded, so two splits that are equally even are not told apart by floating-point noise.
            var uneven = Math.Round(Math.Abs(blue.Sum(Strength) - orange.Sum(Strength)), 9);
            return (alwaysTogether, turns, repeated, shared, uneven);
        }

        private double Strength(int seat) => _strength.GetValueOrDefault(seat, 0.5);

        private static string TeamKey(IEnumerable<int> team) => string.Join(",", team.OrderBy(s => s));

        /// <summary>Counts a dealt round as played, for dealing the ones after it.</summary>
        public TryoutRoundPlan Play(int round, List<TryoutGame> games)
        {
            var court = games.SelectMany(g => g.Blue.Concat(g.Orange)).ToHashSet();
            var bench = Included.Where(s => !court.Contains(s)).ToList();
            Record(games, bench);
            return new TryoutRoundPlan(round, games, bench);
        }

        public void Record(IEnumerable<TryoutGame> games, IEnumerable<int> bench)
        {
            foreach (var g in games)
            {
                foreach (var team in new[] { g.Blue, g.Orange })
                {
                    foreach (var s in team) Add(_played, s, 1);
                    for (var i = 0; i < team.Count; i++)
                    for (var j = i + 1; j < team.Count; j++)
                    {
                        var key = team[i] < team[j] ? (team[i], team[j]) : (team[j], team[i]);
                        _together[key] = _together.GetValueOrDefault(key) + 1;
                    }
                }
                _teams.Add(TeamKey(g.Blue));
                _teams.Add(TeamKey(g.Orange));
            }
            foreach (var s in bench) Add(_sat, s, 1);
        }
    }
}
