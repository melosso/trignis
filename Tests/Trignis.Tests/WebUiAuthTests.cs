using System;
using System.Linq;
using Trignis.Helpers;
using Xunit;

namespace Trignis.Tests;

public class WebUiAuthTests
{
    [Fact]
    public void TenFailures_LockTheClientOut_AndASuccessClearsIt()
    {
        var auth = new WebUiAuth();

        for (var i = 0; i < 9; i++) auth.RecordFailedAttempt("1.2.3.4");
        Assert.Null(auth.CheckAccess("1.2.3.4"));

        auth.RecordFailedAttempt("1.2.3.4");
        Assert.NotNull(auth.CheckAccess("1.2.3.4"));
        Assert.Null(auth.CheckAccess("5.6.7.8")); // per client, not global

        auth.ClearFailedAttempts("1.2.3.4");
        Assert.Null(auth.CheckAccess("1.2.3.4"));
    }

    [Fact]
    public void FailuresFromManyAddresses_BlockSignInForAll_ButNotThePauseCheck()
    {
        var auth = new WebUiAuth();

        for (var i = 0; i < 99; i++) auth.RecordFailedSignIn($"10.0.0.{i}");
        Assert.Null(auth.CheckSignIn("192.0.2.1"));

        auth.RecordFailedSignIn("10.0.1.1");
        Assert.NotNull(auth.CheckSignIn("192.0.2.1"));
        Assert.Null(auth.CheckAccess("pause 192.0.2.1"));
    }

    [Fact]
    public void ShippedAdminKey_IsPublic()
    {
        var shipped = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json")))
            .RootElement.GetProperty("Trignis").GetProperty("AdminApiKey").GetString();

        Assert.True(WebUiAuth.IsPublicKey(shipped));
        Assert.False(WebUiAuth.IsPublicKey(""));
        Assert.False(WebUiAuth.IsPublicKey("a-key-of-my-own"));
    }

    [Fact]
    public void LoginCsrfToken_IsSingleUse_AndUnknownTokensAreRefused()
    {
        var auth = new WebUiAuth();
        var token = auth.GenerateCsrfToken();

        Assert.False(auth.ConsumeCsrfToken("made-up"));
        Assert.False(auth.ConsumeCsrfToken(null));
        Assert.True(auth.ConsumeCsrfToken(token));
        Assert.False(auth.ConsumeCsrfToken(token));
    }

    [Fact]
    public void LoginCsrfTokens_AreBounded_AndTheNewestSurviveAFlood()
    {
        var auth = new WebUiAuth();

        var tokens = Enumerable.Range(0, 12_000).Select(_ => auth.GenerateCsrfToken()).ToList();

        Assert.True(auth.ConsumeCsrfToken(tokens[^1]));
        Assert.True(tokens.Count(auth.ConsumeCsrfToken) < 10_000);
    }

    [Fact]
    public void RevokedSession_IsReportedRevoked()
    {
        var auth = new WebUiAuth();

        Assert.False(auth.IsSessionRevoked("abc"));
        auth.RevokeSession("abc", DateTime.UtcNow.AddHours(1));
        Assert.True(auth.IsSessionRevoked("abc"));
    }

    [Theory]
    [InlineData("t", "t", true)]
    [InlineData("t", "u", false)]
    [InlineData("", "", false)]
    [InlineData(null, "t", false)]
    [InlineData("t", null, false)]
    public void DoubleSubmit_RequiresMatchingNonEmptyValues(string? header, string? cookie, bool expected) =>
        Assert.Equal(expected, WebUiAuth.IsDoubleSubmitValid(header, cookie));
}

public sealed class WebUiAuthPersistenceTests : IDisposable
{
    private readonly string _dbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"trignis-auth-{Guid.NewGuid():N}.db");

    [Fact]
    public void RevokedSession_IsRevokedAfterRestart_UntilItExpires()
    {
        var before = new WebUiAuth(_dbPath);
        before.RevokeSession("live", DateTime.UtcNow.AddHours(1));
        before.RevokeSession("expired", DateTime.UtcNow.AddHours(-1));

        var after = new WebUiAuth(_dbPath);

        Assert.True(after.IsSessionRevoked("live"));
        Assert.False(after.IsSessionRevoked("expired"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        System.IO.File.Delete(_dbPath);
    }
}
