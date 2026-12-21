namespace Larva.Build.Tests;

/// <summary>Versions with a pre-release part: how they are read, written and ordered, and which ranges accept them.</summary>
public sealed class SemanticVersionTests
{
    private static SemanticVersion Version(string text) => SemanticVersion.Parse(text) ?? throw new ArgumentException(text);

    [Fact]
    public void Versions_are_ordered_as_SemVer_orders_them()
    {
        // SemVer's own example (section 11), a release after its pre-releases, and numbers larger than any integer.
        string[] ascending = ["1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1",
            "1.0.0-rc.99999999999999999999998", "1.0.0-rc.99999999999999999999999", "1.0.0-rc.100000000000000000000000", "1.0.0-rc-1", "1.0.0", "1.0.1-0", "1.0.1", "1.1.0-rc.1", "1.1"];
        for (int i = 0; i < ascending.Length; i++)
        {
            for (int j = 0; j < ascending.Length; j++)
                Assert.True(Math.Sign(Version(ascending[i]).CompareTo(Version(ascending[j]))) == i.CompareTo(j), $"{ascending[i]} and {ascending[j]}");
        }
        // Missing terms are zeros, with or without a pre-release.
        Assert.Equal(Version("1-rc.1"), Version("1.0.0-rc.1"));
        Assert.Equal(Version("1-rc.1").GetHashCode(), Version("1.0.0-rc.1").GetHashCode());
        Assert.NotEqual(Version("1.0.0"), Version("1.0.0-rc.1"));
    }

    [Theory]
    [InlineData("1.0.0-rc.1", "1.0.0-rc.1")]
    [InlineData("v1.0.0-rc.1", "1.0.0-rc.1")]
    [InlineData("1.0.0-RC.1", "1.0.0-rc.1")]
    [InlineData("1.0-x-y.0.z0", "1.0-x-y.0.z0")]
    [InlineData("2.1", "2.1")]
    [InlineData("1.0.0-", null)]
    [InlineData("1.0.0-rc..1", null)]
    [InlineData("1.0.0-rc.01", null)]
    [InlineData("1.0.0-rc_1", null)]
    [InlineData("1.0.0-rc/../1", null)]
    [InlineData("1.0.0+build", null)]
    [InlineData("-rc.1", null)]
    [InlineData("rc.1", null)]
    public void A_version_is_read_and_written(string text, string? written) => Assert.Equal(written, SemanticVersion.Parse(text)?.ToString());

    [Theory]
    [InlineData("^1.0.0-rc.1", "1.0.0-rc.1 1.0.0-rc.2 1.0.0 1.4", "1.0.0-beta 1.1.0-rc.1 2.0")]
    [InlineData(">=1.0.0-rc.1", "1.0.0-rc.1 1.0.0 2.0", "1.0.0-beta 2.0.0-rc.1")]
    [InlineData("1.0.0-rc.1", "1.0.0-rc.1", "1.0.0 1.0.0-rc.2")]
    [InlineData("^1.0", "1.0 1.2", "1.0.0-rc.1 1.1.0-rc.1")]
    [InlineData(">=1.0", "1.0 3.0", "1.0.0-rc.1 3.0.0-rc.1")]
    public void A_pre_release_is_only_accepted_by_a_range_that_names_one(string range, string accepted, string refused)
    {
        var parsed = VersionRange.Parse(range)!;
        Assert.Equal(range, parsed.ToString());
        Assert.All(accepted.Split(' '), v => Assert.True(parsed.Accepts(Version(v)), v));
        Assert.All(refused.Split(' '), v => Assert.False(parsed.Accepts(Version(v)), v));
    }
}
