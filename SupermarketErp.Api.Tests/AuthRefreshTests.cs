using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SupermarketErp.Api.Tests;

/// <summary>Refresh tokens: rotation, replay detection, logout and disabled users.</summary>
public sealed class AuthRefreshTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private const string Password = "Str0ng-Test-Passw0rd!";

    private async Task<(Guid UserId, string Username)> CreateCashier()
    {
        var username = "cashier" + Guid.NewGuid().ToString("N")[..8];
        var user = await fixture.Api.PostOk("/api/auth/users",
            new { username, displayName = "Cashier", password = Password, roles = new[] { "CASHIER" } });
        return (user.GetProperty("id").GetGuid(), username);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAnonymous(string url, object body)
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task<JsonElement> Login(string username)
    {
        var (status, body) = await PostAnonymous("/api/auth/login", new { username, password = Password });
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> Refresh(string refreshToken) =>
        PostAnonymous("/api/auth/refresh", new { refreshToken });

    private static string RefreshTokenOf(JsonElement session) => session.GetProperty("refreshToken").GetString()!;

    [Fact]
    public async Task Login_returns_a_refresh_token_that_rotates_into_a_working_access_token()
    {
        var (_, username) = await CreateCashier();
        var session = await Login(username);
        Assert.True(session.GetProperty("expiresIn").GetInt32() > 0);
        Assert.True(session.GetProperty("refreshExpiresIn").GetInt32() > session.GetProperty("expiresIn").GetInt32());

        var (status, renewed) = await Refresh(RefreshTokenOf(session));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotEqual(RefreshTokenOf(session), RefreshTokenOf(renewed));
        Assert.Equal(username, renewed.GetProperty("user").GetProperty("username").GetString());

        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", renewed.GetProperty("token").GetString());
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(username, me.GetProperty("username").GetString());

        // The new refresh token keeps working.
        Assert.Equal(HttpStatusCode.OK, (await Refresh(RefreshTokenOf(renewed))).Status);
    }

    [Fact]
    public async Task Reusing_a_rotated_token_after_the_grace_period_revokes_the_whole_login()
    {
        var (_, username) = await CreateCashier();
        var first = RefreshTokenOf(await Login(username));
        var second = RefreshTokenOf((await Refresh(first)).Body);

        // Move the rotation of the first token outside the grace period, as if it were replayed later.
        await fixture.ExecuteAsync(
            "UPDATE dbo.auth_refresh_token SET revoked_at = DATEADD(minute, -5, revoked_at) WHERE replaced_by_id IS NOT NULL AND user_id = (SELECT id FROM dbo.app_user WHERE username = @u)",
            ("u", username));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(first)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(second)).Status);
    }

    [Fact]
    public async Task A_token_rotated_moments_ago_still_works_so_concurrent_tabs_stay_signed_in()
    {
        var (_, username) = await CreateCashier();
        var first = RefreshTokenOf(await Login(username));

        var results = await Task.WhenAll(Refresh(first), Refresh(first));

        Assert.All(results, result => Assert.Equal(HttpStatusCode.OK, result.Status));
        foreach (var result in results)
            Assert.Equal(HttpStatusCode.OK, (await Refresh(RefreshTokenOf(result.Body))).Status);
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token_and_unknown_tokens_are_rejected()
    {
        var (_, username) = await CreateCashier();
        var token = RefreshTokenOf(await Login(username));

        Assert.Equal(HttpStatusCode.NoContent, (await PostAnonymous("/api/auth/logout", new { refreshToken = token })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh("not-a-real-token")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAnonymous("/api/auth/refresh", new { })).Status);
    }

    [Fact]
    public async Task Disabling_a_user_revokes_their_refresh_tokens_and_role_changes_apply_on_refresh()
    {
        var (userId, username) = await CreateCashier();
        var token = RefreshTokenOf(await Login(username));

        await fixture.Api.Send(HttpMethod.Patch, $"/api/auth/users/{userId}/roles", new { roles = new[] { "MANAGER" } });
        var (status, renewed) = await Refresh(token);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["MANAGER"], renewed.GetProperty("user").GetProperty("roles").EnumerateArray().Select(r => r.GetString()));

        await fixture.Api.Send(HttpMethod.Patch, $"/api/auth/users/{userId}/enabled", new { enabled = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(RefreshTokenOf(renewed))).Status);
    }

    [Fact]
    public async Task Expired_refresh_tokens_are_rejected()
    {
        var (_, username) = await CreateCashier();
        var token = RefreshTokenOf(await Login(username));
        await fixture.ExecuteAsync(
            "UPDATE dbo.auth_refresh_token SET expires_at = DATEADD(second, -1, SYSDATETIMEOFFSET()) WHERE user_id = (SELECT id FROM dbo.app_user WHERE username = @u)",
            ("u", username));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(token)).Status);
    }
}
