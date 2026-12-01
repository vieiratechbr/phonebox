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
    public void TheForkComesWithItsClientId() =>
        Assert.Equal("uxesfcq4u1lzpdp3b4lcvjof15obg8", new TwitchConfig().ClientId);
}
