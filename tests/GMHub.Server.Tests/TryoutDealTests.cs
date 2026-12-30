namespace GMHub.Server.Tests;

/// <summary>
/// The tryout dealer: games with a score never change, people left out are dealt out of the
/// games to come, whoever has sat most plays next, teams are as even as the tryout's results
/// make them, and always-in players play every round with everyone getting a turn beside them.
/// </summary>
public sealed class TryoutDealTests
{
    private static readonly IReadOnlyDictionary<int, IReadOnlyList<int>> NoBench = new Dictionary<int, IReadOnlyList<int>>();

    private static List<int> Seats(int n) => Enumerable.Range(0, n).ToList();

    private static TryoutDealResult Deal(IReadOnlyList<int> included, IReadOnlyList<TryoutGame>? stored = null, params int[] always)
        => TryoutDeal.Deal(included, always.ToHashSet(), stored ?? [], NoBench);

    /// <summary>The schedule after a deal: the stored games, with every unscored round replaced.</summary>
    private static List<TryoutGame> Apply(IReadOnlyList<TryoutGame> stored, TryoutDealResult deal)
    {
        var rewritten = deal.Rewrite.Select(p => p.Round).ToHashSet();
        return stored.Where(g => g.Scored || (!rewritten.Contains(g.Round) && g.Round <= deal.Rounds))
            .Concat(deal.Rewrite.SelectMany(p => p.Games))
            .OrderBy(g => g.Round).ThenBy(g => g.Lobby).ToList();
    }

    private static IEnumerable<int> Players(TryoutGame g) => g.Blue.Concat(g.Orange);

    private static bool Teammates(TryoutGame g, int a, int b)
        => (g.Blue.Contains(a) && g.Blue.Contains(b)) || (g.Orange.Contains(a) && g.Orange.Contains(b));

    private static TryoutGame Scored(TryoutGame g, int blue, int orange) => g with { BlueWins = blue, OrangeWins = orange };

    [Fact]
    public void SixPlayers_PlayEveryOneOfTheTenSplits()
    {
        var games = Deal(Seats(6)).Rewrite.SelectMany(p => p.Games).ToList();

        Assert.Equal(10, games.Count);
        var splits = games.Select(g => string.Join(",", g.Blue.Contains(0) ? g.Blue : g.Orange)).ToHashSet();
        Assert.Equal(10, splits.Count);
    }

    [Fact]
    public void ScoredGamesStay_WhenTheirPlayersAreLeftOut()
    {
        var first = Deal(Seats(7));
        var schedule = Apply([], first);
        var r1 = Scored(schedule.Single(g => g.Round == 1), 3, 1);
        var r2 = Scored(schedule.Single(g => g.Round == 2), 2, 3);
        var stored = schedule.Select(g => g.Round == 1 ? r1 : g.Round == 2 ? r2 : g).ToList();

        // Someone who played round 1 is left out.
        var gone = r1.Blue[0];
        var after = Apply(stored, Deal(Seats(7).Where(s => s != gone).ToList(), stored));

        Assert.Equal(r1, after.Single(g => g.Round == 1));
        Assert.Equal(r2, after.Single(g => g.Round == 2));
        Assert.All(after.Where(g => g.Round > 2), g => Assert.DoesNotContain(gone, Players(g)));
        Assert.Equal(10, after.Max(g => g.Round));
    }

    [Fact]
    public void BringingSomeoneBack_OnlyChangesTheGamesToCome()
    {
        var included = Seats(8).Where(s => s != 7).ToList();
        var schedule = Apply([], Deal(included));
        var stored = schedule.Select(g => g.Round <= 3 ? Scored(g, 3, 2) : g).ToList();

        var after = Apply(stored, Deal(Seats(8), stored));

        Assert.Equal(stored.Where(g => g.Round <= 3), after.Where(g => g.Round <= 3));
        Assert.Contains(after.Where(g => g.Round > 3), g => Players(g).Contains(7));
    }

    [Fact]
    public void WhoeverSatOut_PlaysTheNextRound()
    {
        var deal = Deal(Seats(8));

        foreach (var (now, next) in deal.Rewrite.Zip(deal.Rewrite.Skip(1)))
        {
            var playing = next.Games.SelectMany(Players).ToHashSet();
            Assert.All(now.Bench, s => Assert.Contains(s, playing));
        }
        var sat = Seats(8).Select(s => deal.Rewrite.Count(p => p.Bench.Contains(s))).ToList();
        Assert.True(sat.Max() - sat.Min() <= 1, string.Join(",", sat));
    }

    [Fact]
    public void TeamsAreEvenedByTheTryoutsOwnResults()
    {
        // Seat 0 has won everything so far, seat 5 nothing: the even split puts them together.
        List<TryoutGame> stored =
        [
            new(1, 1, [0, 1, 2], [3, 4, 5], 4, 0),
            new(2, 1, [0, 3, 4], [1, 2, 5], 4, 0),
        ];

        var next = Apply(stored, Deal(Seats(6), stored)).Single(g => g.Round == 3);

        Assert.True(Teammates(next, 0, 5), $"{string.Join(",", next.Blue)} v {string.Join(",", next.Orange)}");
    }

    /// <summary>
    /// Plays a tryout through the way it is run: the next round's games are played, scored with
    /// the given result, and everything still to come is dealt again before the next one.
    /// </summary>
    private static List<TryoutGame> PlayThrough(List<int> included, int rounds, Func<TryoutGame, (int Blue, int Orange)> score, params int[] always)
    {
        var stored = new List<TryoutGame>();
        for (var round = 1; round <= rounds; round++)
        {
            stored = Apply(stored, Deal(included, stored, always));
            stored = stored.Select(g => g.Round == round && !g.Scored ? Scored(g, score(g).Blue, score(g).Orange) : g).ToList();
        }
        return stored.Where(g => g.Scored).ToList();
    }

    [Fact]
    public void DifferentRosters_ComeBeforeEvenTeams_EvenWithLopsidedScores()
    {
        // Blue sweeps every game, so the results pull hard towards particular teams; still no
        // team of three plays twice while there is a split that hasn't been played.
        var played = PlayThrough(Seats(6), 10, _ => (4, 0));

        var teams = played.SelectMany(g => new[] { g.Blue, g.Orange }).Select(t => string.Join(",", t)).ToList();
        Assert.Equal(20, teams.Distinct().Count());
    }

    [Fact]
    public void EveryoneSitsTheSameAmount_FirstOfAll()
    {
        // 8 players, 2 sit each round; whatever the scores, nobody sits twice before everyone
        // has sat once, and so on.
        var included = Seats(8);
        var played = PlayThrough(included, 10, g => (g.Blue.Sum() % 4, 3));

        for (var round = 1; round <= 10; round++)
        {
            var sat = included.Select(s => played.Where(g => g.Round <= round).Count(g => !Players(g).Contains(s))).ToList();
            Assert.True(sat.Max() - sat.Min() <= 1, $"after round {round}: {string.Join(",", sat)}");
        }
    }

    [Fact]
    public void WithFreshRostersTied_TheTeamsAreEvenedByWins()
    {
        // Seven players: whoever sits, every way to split the six playing is a fresh roster at
        // round 2 bar the two teams of round 1. Seat 6 has the best record and seat 5 the worst
        // of those who played, so an even split puts them together if both are playing.
        var included = Seats(7);
        var stored = Apply([], Deal(included));
        var first = stored.Single(g => g.Round == 1);
        stored = stored.Select(g => g.Round == 1 ? Scored(g, 4, 0) : g).ToList();

        var next = Apply(stored, Deal(included, stored)).Single(g => g.Round == 2);

        var strength = (int s) => first.Blue.Contains(s) ? 5.0 / 6 : first.Orange.Contains(s) ? 1.0 / 6 : 0.5;
        var diff = Math.Abs(next.Blue.Sum(strength) - next.Orange.Sum(strength));
        // The best split of these six players into teams no-one has played as, by wins.
        var six = Players(next).ToList();
        var best = Splits(six)
            .Where(t => !Same(t.A, first.Blue) && !Same(t.A, first.Orange) && !Same(t.B, first.Blue) && !Same(t.B, first.Orange))
            .GroupBy(t => Shared(t.A, first) + Shared(t.B, first))
            .OrderBy(g => g.Key).First()
            .Min(t => Math.Abs(t.A.Sum(strength) - t.B.Sum(strength)));
        Assert.Equal(Math.Round(best, 9), Math.Round(diff, 9));
    }

    private static bool Same(IEnumerable<int> a, IEnumerable<int> b) => a.OrderBy(x => x).SequenceEqual(b.OrderBy(x => x));

    private static int Shared(IReadOnlyList<int> team, TryoutGame before)
        => new[] { before.Blue, before.Orange }.Sum(t => team.Count(t.Contains) is var n && n > 1 ? n * (n - 1) / 2 : 0);

    private static IEnumerable<(int[] A, int[] B)> Splits(List<int> six)
    {
        for (var i = 1; i < 6; i++)
        for (var j = i + 1; j < 6; j++)
        {
            var a = new[] { six[0], six[i], six[j] };
            yield return (a, six.Except(a).ToArray());
        }
    }

    /// <summary>Deals as the server does: with the last game as it was last dealt.</summary>
    private static (List<TryoutGame> Stored, int? Final) Redeal(List<int> included, List<TryoutGame> stored, int? final, params int[] always)
    {
        var deal = TryoutDeal.Deal(included, always.ToHashSet(), stored, NoBench, final);
        return (Apply(stored, deal), deal.FinalRound);
    }

    private static List<TryoutGame> ScoreRound(List<TryoutGame> stored, int round)
        => stored.Select(g => g.Round == round && !g.Scored ? Scored(g, 3, 1) : g).ToList();

    [Fact]
    public void ThePlayedLastGame_StaysTheLast_AndNoOtherIsDealt()
    {
        var included = Seats(6);
        List<TryoutGame> stored = [];
        int? final = null;
        for (var round = 1; round <= 10; round++)
        {
            (stored, final) = Redeal(included, stored, final, 0);
            stored = ScoreRound(stored, round);
        }
        Assert.Equal(10, final);

        (stored, final) = Redeal(included, stored, final, 0);

        Assert.Equal(10, final);
        Assert.Equal(10, stored.Max(g => g.Round));
    }

    [Fact]
    public void ALastGamePushedPastRoundTen_IsNotLost_WhenRoundTenIsScored()
    {
        // A player added after round 9 has had no turn beside the always-in player yet, so the
        // last game comes after round 10, and scoring round 10 must not drop it.
        var included = Seats(6);
        List<TryoutGame> stored = [];
        int? final = null;
        for (var round = 1; round <= 9; round++)
        {
            (stored, final) = Redeal(included, stored, final, 0);
            stored = ScoreRound(stored, round);
        }

        included = Seats(7);
        (stored, final) = Redeal(included, stored, final, 0);
        var lastGame = final;
        Assert.True(lastGame > 10, $"last game {lastGame}");
        stored = ScoreRound(stored, 10);
        (stored, final) = Redeal(included, stored, final, 0);

        Assert.Equal(lastGame, final);
        Assert.Equal(final, stored.Max(g => g.Round));
        Assert.Contains(0, Players(stored.Single(g => g.Round == final)));
    }

    [Fact]
    public void AGameDealtAgainMidRound_StillHasTheAlwaysInPlayer()
    {
        // 13 players, two lobbies: the always-in player is in lobby 1. Lobby 2 is scored, and
        // someone else in lobby 1 is left out before it has a score.
        var stored = Apply([], Deal(Seats(13), null, 0));
        var lobby1 = stored.Single(g => g.Round == 1 && g.Lobby == 1);
        Assert.Contains(0, Players(lobby1));
        stored = stored.Select(g => g.Round == 1 && g.Lobby == 2 ? Scored(g, 3, 2) : g).ToList();
        var gone = Players(lobby1).First(s => s != 0);

        var after = Apply(stored, Deal(Seats(13).Where(s => s != gone).ToList(), stored, 0));

        var dealtAgain = after.Single(g => g.Round == 1 && g.Lobby == 1);
        Assert.DoesNotContain(gone, Players(dealtAgain));
        Assert.Contains(0, Players(dealtAgain));
    }

    [Fact]
    public void AnAlwaysInPlayer_PlaysEveryRound_AndEveryoneGetsATurnOnTheirTeam()
    {
        var deal = Deal(Seats(9), null, 4);
        var games = deal.Rewrite.SelectMany(p => p.Games).ToList();

        Assert.All(deal.Rewrite, p => Assert.Contains(4, p.Games.SelectMany(Players)));
        Assert.All(Seats(9).Where(s => s != 4), s => Assert.Contains(games, g => Teammates(g, 4, s)));
    }

    [Fact]
    public void TwoAlwaysInPlayers_InOneLobby_AreOnOppositeTeams_UntilTheLastGame()
    {
        var deal = Deal(Seats(8), null, 0, 1);
        var games = deal.Rewrite.SelectMany(p => p.Games).ToList();

        Assert.Equal(deal.Rounds, deal.FinalRound);
        Assert.All(games.Where(g => g.Round != deal.FinalRound), g => Assert.False(Teammates(g, 0, 1)));
        Assert.True(Teammates(games.Single(g => g.Round == deal.FinalRound), 0, 1));
        Assert.All(Seats(8).Skip(2), s =>
        {
            Assert.Contains(games, g => Teammates(g, 0, s));
            Assert.Contains(games, g => Teammates(g, 1, s));
        });
    }

    [Fact]
    public void TheLastGame_PutsTheAlwaysInPlayers_WithWhoTheyWonMostWith()
    {
        // With seat 0 always in: seat 3 has won 8 games beside them, seat 2 only 4.
        List<TryoutGame> stored =
        [
            new(1, 1, [0, 1, 2], [3, 4, 5], 4, 1),
            new(2, 1, [0, 3, 4], [1, 2, 5], 4, 0),
            new(3, 1, [0, 3, 5], [1, 2, 4], 4, 2),
        ];

        var deal = Deal(Seats(6), stored, 0);
        var final = Apply(stored, deal).Single(g => g.Round == deal.FinalRound);

        Assert.Equal(10, deal.FinalRound);
        Assert.True(Teammates(final, 0, 3));
    }

    [Fact]
    public void ManyPlayers_GetTheirTurnsWithTheAlwaysInPlayer_EvenPastTenRounds()
    {
        // 25 people: four lobbies, one with the always-in player, two of everyone else a round.
        var deal = Deal(Seats(25), null, 0);
        var games = deal.Rewrite.SelectMany(p => p.Games).ToList();

        Assert.True(deal.Rounds > TryoutDeal.MinRounds);
        Assert.All(Seats(25).Skip(1), s => Assert.Contains(games, g => Teammates(g, 0, s)));
        Assert.All(deal.Rewrite, p => Assert.Equal(4, p.Games.Count));
    }

    [Fact]
    public void FewerThanSix_LeavesOnlyThePlayedGames()
    {
        var stored = Apply([], Deal(Seats(6))).Select(g => g.Round == 1 ? Scored(g, 3, 0) : g).ToList();

        var deal = Deal(Seats(5), stored);

        Assert.Equal(1, deal.Rounds);
        Assert.Single(Apply(stored, deal));
    }

    [Fact]
    public void AGameUnderWay_StaysWhileTheOtherLobbyIsScored()
    {
        var stored = Apply([], Deal(Seats(12)));
        Assert.Equal(2, stored.Count(g => g.Round == 1));
        stored = stored.Select(g => g.Round == 1 && g.Lobby == 1 ? Scored(g, 3, 1) : g).ToList();

        var after = Apply(stored, Deal(Seats(12), stored));

        Assert.Equal(stored.Where(g => g.Round == 1), after.Where(g => g.Round == 1));
    }

    [Fact]
    public void AGameUnderWay_IsDealtAgain_WhenSomeoneInItIsLeftOut()
    {
        var stored = Apply([], Deal(Seats(13)));
        stored = stored.Select(g => g.Round == 1 && g.Lobby == 1 ? Scored(g, 3, 1) : g).ToList();
        var lobby2 = stored.Single(g => g.Round == 1 && g.Lobby == 2);
        var gone = lobby2.Blue[0];

        var round1 = Apply(stored, Deal(Seats(13).Where(s => s != gone).ToList(), stored)).Where(g => g.Round == 1).ToList();

        Assert.Equal(2, round1.Count);
        Assert.DoesNotContain(gone, round1.Single(g => g.Lobby == 2).Blue.Concat(round1.Single(g => g.Lobby == 2).Orange));
        Assert.Equal(12, round1.SelectMany(Players).Distinct().Count());
    }

    [Fact]
    public void AGameSetByHand_IsKeptWhereverItFalls_AndTheRoundsAfterItAreDealtAroundIt()
    {
        var dealt = Apply([], Deal(Seats(8)));
        // Round 6, by hand: the two who were to sit it out play, and two who were to play sit.
        var was = dealt.Single(g => g.Round == 6);
        var sat = Seats(8).Except(Players(was)).ToList();
        var set = was with { Blue = [sat[0], was.Blue[1], was.Blue[2]], Orange = [sat[1], was.Orange[1], was.Orange[2]], ByHand = true };
        var stored = dealt.Select(g => g.Round == 6 ? set : g).ToList();

        var deal = Deal(Seats(8), stored);
        var after = Apply(stored, deal);

        Assert.Equal(set, after.Single(g => g.Round == 6));
        Assert.Equal(10, deal.Rounds);
        // Rounds before it are dealt exactly as they were; the bench of round 6 is who is not in it.
        static string Text(IEnumerable<TryoutGame> games) => string.Join(" | ", games.Select(g => $"{g.Round}: {string.Join(",", g.Blue)} v {string.Join(",", g.Orange)}"));
        Assert.Equal(Text(dealt.Where(g => g.Round < 6)), Text(after.Where(g => g.Round < 6)));
        Assert.Equal(new[] { was.Blue[0], was.Orange[0] }.Order(), deal.Rewrite.Single(p => p.Round == 6).Bench.Order());
        // It counts as a round played: the two who sat it out by hand play the round after.
        var next = after.Single(g => g.Round == 7);
        Assert.Contains(was.Blue[0], Players(next));
        Assert.Contains(was.Orange[0], Players(next));

        // With a score in a round before it, and with someone new, it is the same game still.
        stored = after.Select(g => g.Round == 2 ? Scored(g, 3, 0) : g).ToList();
        after = Apply(stored, Deal(Seats(9), stored));
        Assert.Equal(set, after.Single(g => g.Round == 6));
        Assert.Contains(after.Where(g => g.Round > 2 && g.Round != 6), g => Players(g).Contains(8));
    }

    [Fact]
    public void ALastGameSetByHand_IsStillTheLastGame()
    {
        var first = Deal(Seats(7), null, 0);
        var dealt = Apply([], first);
        var last = dealt.Single(g => g.Round == first.FinalRound);
        var set = last with { Blue = last.Orange, Orange = last.Blue, ByHand = true };
        var stored = dealt.Select(g => g.Round == first.FinalRound ? set : g).ToList();

        var deal = TryoutDeal.Deal(Seats(7), new HashSet<int> { 0 }, stored, NoBench, first.FinalRound);

        Assert.Equal(first.FinalRound, deal.FinalRound);
        Assert.Equal(first.Rounds, deal.Rounds);
        Assert.Equal(set, Apply(stored, deal).Single(g => g.Round == first.FinalRound));
    }
}
