using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace SupermarketErp.Api.Features.Auth;

[ApiController]
public sealed class AuthController(
    IAuthService service,
    LoginRateLimiter limiter) : ControllerBase
{
    [HttpGet("api/auth/setup-status")]
    [AllowAnonymous]
    public async Task<ActionResult<SetupStatus>> SetupStatus(CancellationToken ct) =>
        Ok(new SetupStatus(await service.SetupRequired(ct)));

    [HttpPost("api/auth/register")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Register(
        [FromBody] RegisterRequest request,
        CancellationToken ct) =>
        Ok(await service.RegisterFirstAdmin(request, ct));

    [HttpPost("api/auth/login")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Login(
        [FromBody] LoginRequest request,
        CancellationToken ct)
    {
        limiter.Check(ClientIp(), request.Username);
        return Ok(await service.Login(request, false, ct));
    }

    /// <summary>Exchanges a refresh token for a new access token. The refresh token is rotated: use the returned one next.</summary>
    [HttpPost("api/auth/refresh")]
    [HttpPost("api/store/auth/refresh")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Refresh(
        [FromBody] RefreshRequest request,
        CancellationToken ct) =>
        Ok(await service.Refresh(request.RefreshToken, ct));

    /// <summary>Revokes the refresh token (and the rest of its login). Always succeeds so it is safe to call twice.</summary>
    [HttpPost("api/auth/logout")]
    [HttpPost("api/store/auth/logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout(
        [FromBody] RefreshRequest request,
        CancellationToken ct)
    {
        await service.Logout(request.RefreshToken, ct);
        return NoContent();
    }

    [HttpGet("api/auth/me")]
    [Authorize]
    public async Task<ActionResult<UserView>> Me(CancellationToken ct)
    {
        var username = User.FindFirstValue("sub") ?? User.Identity?.Name;
        if (username is null) return Unauthorized();

        var user = await service.FindByUsername(username, ct);
        return Ok(user ?? throw new DomainValidationException("User not found"));
    }

    [HttpGet("api/auth/users")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> ListUsers(
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] string? q,
        [FromQuery] string? kind,
        CancellationToken ct)
    {
        var paging = PageParams.Of(page, size);
        var needle = TextSearch.Needle(q);
        var kindFilter = TextSearch.Filter("kind", kind, UserKinds);
        var all = (await service.ListUsers(ct))
            .OrderBy(user => TextSearch.SortKey(user.Username), StringComparer.Ordinal)
            .ToArray();
        var rows = all
            .Where(user => kindFilter is null || kindFilter == KindOf(user))
            .Where(user => TextSearch.Matches(needle, user.DisplayName, user.Username))
            .ToArray();
        return Ok(Paging.Respond(rows, paging, () =>
        {
            long customers = all.LongCount(user => KindOf(user) == CustomerKind);
            return new Dictionary<string, long> { ["all"] = all.Length, ["staff"] = all.Length - customers, ["customers"] = customers };
        }));
    }

    private const string StaffKind = "STAFF";
    private const string CustomerKind = "CUSTOMER";
    private static readonly IReadOnlySet<string> UserKinds = new HashSet<string> { StaffKind, CustomerKind };

    /// <summary>CUSTOMER for storefront accounts (only the CUSTOMER role), STAFF for everyone else.</summary>
    private static string KindOf(UserView user) =>
        user.Roles.Count > 0 && user.Roles.All(role => role == Roles.Customer) ? CustomerKind : StaffKind;

    [HttpPost("api/auth/users")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<ActionResult<UserView>> CreateUser(
        [FromBody] CreateUserRequest request,
        CancellationToken ct) =>
        Ok(await service.CreateManagedUser(request, ct));

    [HttpPatch("api/auth/users/{userId:guid}/roles")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<ActionResult<UserView>> UpdateRoles(
        Guid userId,
        [FromBody] UpdateRolesRequest request,
        CancellationToken ct) =>
        Ok(await service.UpdateRoles(userId, request.Roles, ct));

    [HttpPatch("api/auth/users/{userId:guid}/enabled")]
    [Authorize(Policy = Policies.Admin)]
    public async Task<ActionResult<UserView>> UpdateEnabled(
        Guid userId,
        [FromBody] UpdateEnabledRequest request,
        CancellationToken ct) =>
        Ok(await service.UpdateEnabled(userId, request.Enabled, ct));

    [HttpPost("api/store/auth/register")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> RegisterCustomer(
        [FromBody] RegisterRequest request,
        CancellationToken ct)
    {
        limiter.Check(ClientIp(), request.Username);
        return Ok(await service.RegisterCustomer(request, ct));
    }

    [HttpPost("api/store/auth/login")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> LoginCustomer(
        [FromBody] LoginRequest request,
        CancellationToken ct)
    {
        limiter.Check(ClientIp(), request.Username);
        return Ok(await service.Login(request, true, ct));
    }

    private string ClientIp()
    {
        var remote = HttpContext.Connection.RemoteIpAddress;
        if (remote is not null && System.Net.IPAddress.IsLoopback(remote))
        {
            var forwarded = HttpContext.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                var client = forwarded.Split(',').Last().Trim();
                if (!string.IsNullOrWhiteSpace(client)) return client;
            }
        }

        return remote?.ToString() ?? "unknown";
    }
}
