namespace GMHub.Server.Tests;

/// <summary>The rules of holding a note, without a server around them.</summary>
public class NoteLocksTests
{
    private static NoteLocks Locks() => new(new LiveUpdates());

    [Fact]
    public void TheSamePersonCanKeepRenewingTheirOwnHold()
    {
        using var locks = Locks();

        Assert.Null(locks.Hold("roster:R1", "111", "Andrew"));
        Assert.Null(locks.Hold("roster:R1", "111", "Andrew"));
        Assert.Equal("Andrew", locks.Hold("roster:R1", "222", "Marlow")?.Name);
    }

    [Fact]
    public void WhoHoldsANoteIsOnlyAskedAboutOtherPeople()
    {
        using var locks = Locks();
        locks.Hold("roster:R1", "111", "Andrew");

        Assert.Null(locks.HeldByAnother("roster:R1", "111"));
        Assert.Equal("Andrew", locks.HeldByAnother("roster:R1", "222")?.Name);
        Assert.Null(locks.HeldByAnother("roster:R2", "222"));
    }

    [Theory]
    [InlineData("roster:RSC012345", true)]
    [InlineData("shortlist:42", true)]
    [InlineData("longlist:42", false)]     // scouting notes are each scout's own
    [InlineData("roster:", false)]
    [InlineData("roster:a b", false)]
    [InlineData(null, false)]
    public void OnlySharedNotesHaveAName(string? key, bool isOne)
        => Assert.Equal(isOne, NoteLocks.IsKey(key));
}
