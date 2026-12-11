namespace SupermarketErp.Api.Features.Auth;

public interface IAuthService
{
    Task<bool> SetupRequired(CancellationToken ct);
    Task<AuthResponse> RegisterFirstAdmin(RegisterRequest request, CancellationToken ct);
    Task<AuthResponse> RegisterCustomer(RegisterRequest request, CancellationToken ct);
    Task<AuthResponse> Login(LoginRequest request, bool customerOnly, CancellationToken ct);
    /// <summary>Exchanges a refresh token for a new access token and a new (rotated) refresh token.</summary>
    Task<AuthResponse> Refresh(string? refreshToken, CancellationToken ct);
    /// <summary>Revokes the refresh token and every token issued from the same login. Unknown tokens are ignored.</summary>
    Task Logout(string? refreshToken, CancellationToken ct);
    Task<UserView?> FindByUsername(string username, CancellationToken ct);
    Task<UserView?> FindById(Guid userId, CancellationToken ct);
    Task<IReadOnlyList<UserView>> ListUsers(CancellationToken ct);
    Task<UserView> CreateManagedUser(CreateUserRequest request, CancellationToken ct);
    Task<UserView> UpdateRoles(Guid userId, HashSet<string> roles, CancellationToken ct);
    Task<UserView> UpdateEnabled(Guid userId, bool enabled, CancellationToken ct);
}
