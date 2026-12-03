using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

public sealed class TwitchTests
{
    [Theory]
    [InlineData("/api/twitch", true)]
    [InlineData("/api/twitch/say", true)]
    [InlineData("/api/twitch/ban", true)]
    [InlineData("/api/twitch-login", false)]   // signing in starts on the computer only
    [InlineData("/api/twitch-login/cancel", false)]
    [InlineData("/api/twitch-logout", false)]
    public void ThePhoneReachesTheLivePageButNotTheSignIn(string path, bool allowed) =>
        Assert.Equal(allowed, Lan.AllowedOverLan(new PathString(path)));

    [Fact]
    public void TheSignInAsksForWhatTheLivePageUses()
    {
        foreach (var scope in new[] { "user:read:chat", "user:write:chat", "moderator:manage:banned_users", "moderator:manage:chat_settings",
                     "channel:manage:ads", "channel:edit:commercial", "channel:read:ads", "clips:edit", "channel:manage:broadcast" })
            Assert.Contains(scope, TwitchMonitor.Scopes);
    }

    [Fact]
    public void TwitchTimesAreReadAsTextOrUnixSeconds()
    {
        Assert.Equal(1_700_000_000_000L, TwitchMonitor.Ms(System.Text.Json.Nodes.JsonNode.Parse("1700000000")));   // ads schedule
        Assert.Equal(1_700_000_000_000L, TwitchMonitor.Ms(System.Text.Json.Nodes.JsonNode.Parse("\"2023-11-14T22:13:20Z\"")));
        Assert.Equal(0L, TwitchMonitor.Ms(System.Text.Json.Nodes.JsonNode.Parse("0")));
        Assert.Equal(0L, TwitchMonitor.Ms(System.Text.Json.Nodes.JsonNode.Parse("\"\"")));
        Assert.Equal(0L, TwitchMonitor.Ms(null));
    }

    [Fact]
    public void UpdatesNeverComeFromUpstream()
    {
        var path = Path.Combine(Path.GetTempPath(), $"upd-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{ "updates": { "auto": true, "repo": "ersinkoc/phonebox" } }""");
        try
        {
            var u = new ConfigStore(path).Get().Updates;
            Assert.False(u.Auto);
            Assert.Equal("vieiratechbr/phonebox", u.Repo);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheForkComesWithItsClientId() =>
        Assert.Equal("uxesfcq4u1lzpdp3b4lcvjof15obg8", new TwitchConfig().ClientId);
}
