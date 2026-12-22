using Vinette.Core.TwoFactor;

namespace Vinette.Core.Tests;

/// <summary>What is kept of a recovery code (VIN-309): a salted slow hash that gives nothing back and is compared in the same time wherever it differs.</summary>
public sealed class RecoveryCodeHasherTests
{
    private const string Code = "K7QF29XMPD";

    [Fact]
    public void A_Hash_Does_Not_Contain_The_Code_And_Says_How_It_Was_Made()
    {
        var hash = new RecoveryCodeHasher(1000).Hash(Code);

        Assert.DoesNotContain(Code, hash, StringComparison.Ordinal);
        Assert.StartsWith("pbkdf2-sha512$1000$", hash, StringComparison.Ordinal);
        Assert.True(RecoveryCodeHasher.IsHash(hash));
    }

    [Fact]
    public void The_Same_Code_Gives_A_Different_Hash_Each_Time_And_Every_One_Of_Them_Matches()
    {
        var hasher = new RecoveryCodeHasher(1000);

        var first = hasher.Hash(Code);
        var second = hasher.Hash(Code);

        Assert.NotEqual(first, second); // the salt is new for every hash
        Assert.True(RecoveryCodeHasher.Matches(Code, first));
        Assert.True(RecoveryCodeHasher.Matches(Code, second));
    }

    [Fact]
    public void Another_Code_Does_Not_Match()
    {
        var hash = new RecoveryCodeHasher(1000).Hash(Code);

        Assert.False(RecoveryCodeHasher.Matches("K7QF29XMPE", hash));
        Assert.False(RecoveryCodeHasher.Matches(string.Empty, hash));
    }

    [Fact]
    public void A_Hash_Made_With_Another_Cost_Still_Matches_Because_The_Cost_Is_Written_In_It()
    {
        var old = new RecoveryCodeHasher(500).Hash(Code);
        var newer = new RecoveryCodeHasher(2000).Hash(Code);

        Assert.True(RecoveryCodeHasher.Matches(Code, old));
        Assert.True(RecoveryCodeHasher.Matches(Code, newer));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData("pbkdf2-sha512$1000$AAAA$BBBB")] // salt and hash of the wrong length
    [InlineData("pbkdf2-sha512$0$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")] // no work at all
    [InlineData("pbkdf2-sha512$-5$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha512$x$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha512$1000$!!!$!!!")]
    [InlineData("md5$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void A_Value_That_Is_Not_A_Hash_Matches_Nothing_And_Does_Not_Throw(string stored)
    {
        Assert.False(RecoveryCodeHasher.IsHash(stored));
        Assert.False(RecoveryCodeHasher.Matches(Code, stored));
    }

    [Fact]
    public void A_Hash_That_Asks_For_Absurd_Work_Is_Refused_Without_Doing_It()
    {
        // An altered document must not turn a sign-in into minutes of work.
        var stored = $"pbkdf2-sha512${RecoveryCodeHasher.MaxIterations + 1}$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

        var started = DateTime.UtcNow;

        Assert.False(RecoveryCodeHasher.Matches(Code, stored));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void The_Cost_Of_New_Hashes_Follows_The_Owasp_Figure_And_Has_Limits()
    {
        Assert.Equal(210_000, RecoveryCodeHasher.DefaultIterations);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecoveryCodeHasher(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecoveryCodeHasher(RecoveryCodeHasher.MaxIterations + 1));
        Assert.StartsWith("pbkdf2-sha512$210000$", new RecoveryCodeHasher().Hash(Code), StringComparison.Ordinal);
    }
}
