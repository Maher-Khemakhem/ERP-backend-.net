namespace SupermarketErp.Api.Features.Auth;

using SupermarketErp.Api.Infrastructure;

public sealed record LoginRequest(string Username, string Password);
public sealed record RegisterRequest(string Username, string DisplayName, string Password);
public sealed record CreateUserRequest(string Username, string DisplayName, string Password, HashSet<string> Roles);
public sealed record UpdateRolesRequest(HashSet<string> Roles);
public sealed record UpdateEnabledRequest(bool Enabled);
public sealed record SetupStatus(bool SetupRequired);
public sealed record UserView(Guid Id, string Username, string DisplayName, IReadOnlyList<string> Roles, bool Enabled, string CreatedAt);
public sealed record RefreshRequest(string? RefreshToken);

/// <param name="Token">Short-lived JWT access token, sent as the bearer token.</param>
/// <param name="ExpiresIn">Seconds until <paramref name="Token"/> expires.</param>
/// <param name="RefreshToken">Opaque single-use token for POST /api/auth/refresh; each use returns a new one.</param>
/// <param name="RefreshExpiresIn">Seconds until <paramref name="RefreshToken"/> expires.</param>
public sealed record AuthResponse(string Token, UserView User, int ExpiresIn, string RefreshToken, int RefreshExpiresIn);

internal sealed record UserRecord(
    Guid Id,
    string Username,
    string DisplayName,
    string PasswordHash,
    bool Enabled,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> Roles)
{
    public UserView ToView() => new(Id, Username, DisplayName, Roles, Enabled, JavaInstantFormat.Format(CreatedAt));
}

public sealed class InvalidCredentialsException : Exception { }

/// <summary>The refresh token is missing, unknown, expired, revoked, or its user is disabled.</summary>
public sealed class InvalidRefreshTokenException()
    : Exception("Session expirée. Veuillez vous reconnecter.");

internal sealed class AuthUser
{
    public Guid Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public long Version { get; set; }
    public List<AuthUserRole> Roles { get; set; } = [];
}

internal sealed class AuthUserRole
{
    public Guid UserId { get; set; }
    public string Role { get; set; } = "";
    public AuthUser User { get; set; } = null!;
}

/// <summary>A stored refresh token. Only the SHA-256 hash of the token is kept; all tokens of one login share a family.</summary>
internal sealed class AuthRefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid FamilyId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedById { get; set; }
}
