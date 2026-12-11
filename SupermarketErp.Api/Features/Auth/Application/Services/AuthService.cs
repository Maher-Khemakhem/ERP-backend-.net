using System.Buffers.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace SupermarketErp.Api.Features.Auth;

public sealed class AuthService(
    AuthDbContext db,
    IConfiguration configuration) : IAuthService
{
    private readonly string _issuer = configuration["JWT_ISSUER"] ?? "supermarket-erp";
    private readonly string _audience = configuration["JWT_AUDIENCE"] ?? "supermarket-web";
    private readonly byte[] _secret = Encoding.UTF8.GetBytes(configuration["JWT_SECRET"]!);
    private readonly int _expirationSeconds = int.TryParse(configuration["JWT_EXPIRATION_SECONDS"], out var seconds)
        ? seconds
        : 900;
    private readonly int _refreshExpirationSeconds =
        int.TryParse(configuration["JWT_REFRESH_EXPIRATION_SECONDS"], out var refreshSeconds) && refreshSeconds > 0
            ? refreshSeconds
            : 7 * 24 * 3600;

    /// <summary>
    /// A token that was rotated this recently may be presented again without being treated as stolen. Two browser
    /// tabs sharing one session can refresh at the same moment, and a response can be lost on a flaky network.
    /// </summary>
    private static readonly TimeSpan RotationGracePeriod = TimeSpan.FromSeconds(30);

    public async Task<bool> SetupRequired(CancellationToken ct) => !await db.Users.AnyAsync(ct);

    public async Task<AuthResponse> RegisterFirstAdmin(RegisterRequest request, CancellationToken ct)
    {
        ValidateCredentials(request.Username, request.DisplayName, request.Password);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = 'supermarket-erp-first-admin', @LockMode = 'Exclusive', @LockOwner = 'Transaction'",
            ct);
        if (await db.Users.AnyAsync(ct))
            throw new ConflictException("The initial administrator has already been created.");

        var user = InsertUser(request, [Roles.Admin]);
        await db.SaveChangesAsync(ct);
        var response = await CreateAuthResponse(ToRecord(user), Guid.NewGuid(), ct);
        await transaction.CommitAsync(ct);
        return response;
    }

    public async Task<AuthResponse> RegisterCustomer(RegisterRequest request, CancellationToken ct)
    {
        ValidateCredentials(request.Username, request.DisplayName, request.Password);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = InsertUser(request, [Roles.Customer]);
        await db.SaveChangesAsync(ct);
        var response = await CreateAuthResponse(ToRecord(user), Guid.NewGuid(), ct);
        await transaction.CommitAsync(ct);
        return response;
    }

    public async Task<AuthResponse> Login(LoginRequest request, bool customerOnly, CancellationToken ct)
    {
        var user = await FindEntityByUsername(request.Username, ct);
        if (user is null)
            throw new InvalidCredentialsException();

        var record = ToRecord(user);
        if (!record.Enabled || (customerOnly && !record.Roles.Contains(Roles.Customer))
            || !BCrypt.Net.BCrypt.Verify(request.Password, record.PasswordHash))
        {
            throw new InvalidCredentialsException();
        }

        return await CreateAuthResponse(record, Guid.NewGuid(), ct);
    }

    public async Task<AuthResponse> Refresh(string? refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidRefreshTokenException();

        var now = DateTimeOffset.UtcNow;
        var hash = HashToken(refreshToken);
        var stored = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (stored is null || stored.ExpiresAt <= now)
            throw new InvalidRefreshTokenException();

        // The rotation and the new token commit together, so a failure never leaves a login without a usable token.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (stored.RevokedAt is null)
        {
            // Claim the token atomically: a concurrent refresh of the same token blocks here, then finds it rotated.
            var replacementId = Guid.NewGuid();
            var claimed = await db.RefreshTokens
                .Where(x => x.Id == stored.Id && x.RevokedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.RevokedAt, now)
                    .SetProperty(x => x.ReplacedById, replacementId), ct);
            if (claimed == 1)
            {
                var rotated = await IssueForUser(stored, replacementId, now, ct);
                await transaction.CommitAsync(ct);
                return rotated;
            }

            stored = await db.RefreshTokens.AsNoTracking().SingleAsync(x => x.Id == stored.Id, ct);
        }

        // Already rotated. Within the grace period, and while the login is still active, issue a sibling token;
        // otherwise the token is being replayed (possibly stolen), so the whole login is revoked.
        var recentlyRotated = stored.ReplacedById is not null && stored.RevokedAt > now - RotationGracePeriod;
        if (recentlyRotated && await db.RefreshTokens.AnyAsync(
                x => x.FamilyId == stored.FamilyId && x.RevokedAt == null && x.ExpiresAt > now, ct))
        {
            var sibling = await IssueForUser(stored, Guid.NewGuid(), now, ct);
            await transaction.CommitAsync(ct);
            return sibling;
        }

        await RevokeFamily(stored.FamilyId, now, ct);
        await transaction.CommitAsync(ct);
        throw new InvalidRefreshTokenException();
    }

    public async Task Logout(string? refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) return;
        var hash = HashToken(refreshToken);
        var familyId = await db.RefreshTokens.Where(x => x.TokenHash == hash)
            .Select(x => (Guid?)x.FamilyId).SingleOrDefaultAsync(ct);
        if (familyId is not null)
            await RevokeFamily(familyId.Value, DateTimeOffset.UtcNow, ct);
    }

    private async Task<AuthResponse> IssueForUser(AuthRefreshToken previous, Guid newTokenId, DateTimeOffset now, CancellationToken ct)
    {
        // Roles and the enabled flag are read again so changes made by an administrator apply at the next refresh.
        var user = await db.Users.AsNoTracking().Include(x => x.Roles)
            .SingleOrDefaultAsync(x => x.Id == previous.UserId, ct);
        if (user is null || !user.Enabled)
        {
            await RevokeFamily(previous.FamilyId, now, ct);
            throw new InvalidRefreshTokenException();
        }

        return await CreateAuthResponse(ToRecord(user), previous.FamilyId, ct, newTokenId);
    }

    private Task RevokeFamily(Guid familyId, DateTimeOffset now, CancellationToken ct) =>
        db.RefreshTokens
            .Where(x => x.FamilyId == familyId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);

    public async Task<UserView?> FindByUsername(string username, CancellationToken ct)
    {
        var user = await FindEntityByUsername(username, ct);
        return user is null ? null : ToRecord(user).ToView();
    }

    public async Task<UserView?> FindById(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Include(x => x.Roles).SingleOrDefaultAsync(x => x.Id == userId, ct);
        return user is null ? null : ToRecord(user).ToView();
    }

    public async Task<IReadOnlyList<UserView>> ListUsers(CancellationToken ct) =>
        (await db.Users.AsNoTracking().Include(x => x.Roles).OrderBy(x => x.Username).ToListAsync(ct))
        .Select(user => ToRecord(user).ToView())
        .ToArray();

    public async Task<UserView> CreateManagedUser(CreateUserRequest request, CancellationToken ct)
    {
        ValidateCredentials(request.Username, request.DisplayName, request.Password);
        var roles = ValidateRoles(request.Roles);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = InsertUser(
            new RegisterRequest(request.Username, request.DisplayName, request.Password), roles);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToRecord(user).ToView();
    }

    public async Task<UserView> UpdateRoles(Guid userId, HashSet<string> rolesInput, CancellationToken ct)
    {
        var roles = ValidateRoles(rolesInput);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await db.Users.Include(x => x.Roles).SingleOrDefaultAsync(x => x.Id == userId, ct)
            ?? throw new DomainValidationException($"User not found: {userId}");
        if (!roles.Contains(Roles.Admin)) await RequireAnotherAdmin(user, ct);
        user.Roles.Clear();
        foreach (var role in roles)
            user.Roles.Add(new AuthUserRole { UserId = user.Id, Role = role });
        user.Version++;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToRecord(user).ToView();
    }

    public async Task<UserView> UpdateEnabled(Guid userId, bool enabled, CancellationToken ct)
    {
        var user = await db.Users.Include(x => x.Roles).SingleOrDefaultAsync(x => x.Id == userId, ct)
            ?? throw new DomainValidationException($"User not found: {userId}");
        if (!enabled) await RequireAnotherAdmin(user, ct);
        user.Enabled = enabled;
        user.Version++;
        await db.SaveChangesAsync(ct);
        if (!enabled)
        {
            // A disabled user must not be able to renew a session; the current access token still expires on its own.
            await db.RefreshTokens
                .Where(x => x.UserId == userId && x.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow), ct);
        }
        return ToRecord(user).ToView();
    }

    private Task<AuthUser?> FindEntityByUsername(string username, CancellationToken ct) =>
        db.Users.AsNoTracking()
            .Include(x => x.Roles)
            .SingleOrDefaultAsync(x => x.Username == username.Trim().ToLowerInvariant(), ct);

    private AuthUser InsertUser(RegisterRequest request, IReadOnlyCollection<string> roles)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid(),
            Username = request.Username.Trim().ToLowerInvariant(),
            DisplayName = request.DisplayName.Trim(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            Version = 0
        };
        foreach (var role in roles)
            user.Roles.Add(new AuthUserRole { UserId = user.Id, Role = role });
        db.Users.Add(user);
        return user;
    }

    /// <summary>Signs an access token and stores a new refresh token in <paramref name="familyId"/>.</summary>
    private async Task<AuthResponse> CreateAuthResponse(UserRecord user, Guid familyId, CancellationToken ct, Guid? refreshTokenId = null)
    {
        var now = DateTime.UtcNow;
        var refreshToken = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        db.RefreshTokens.Add(new AuthRefreshToken
        {
            Id = refreshTokenId ?? Guid.NewGuid(),
            UserId = user.Id,
            FamilyId = familyId,
            TokenHash = HashToken(refreshToken),
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(_refreshExpirationSeconds),
        });
        await db.SaveChangesAsync(ct);
        // Housekeeping: drop this user's tokens that can no longer be used.
        await db.RefreshTokens
            .Where(x => x.UserId == user.Id && x.ExpiresAt < now)
            .ExecuteDeleteAsync(ct);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Username),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new("userId", user.Id.ToString())
        };
        claims.AddRange(user.Roles.Order().Select(role => new Claim("roles", role)));
        var token = new JwtSecurityToken(_issuer, _audience, claims, now,
            now.AddSeconds(_expirationSeconds), new SigningCredentials(
                new SymmetricSecurityKey(_secret), SecurityAlgorithms.HmacSha256));
        return new AuthResponse(new JwtSecurityTokenHandler().WriteToken(token), user.ToView(),
            _expirationSeconds, refreshToken, _refreshExpirationSeconds);
    }

    private static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static UserRecord ToRecord(AuthUser user) => new(
        user.Id, user.Username, user.DisplayName, user.PasswordHash, user.Enabled,
        user.CreatedAt, user.Roles.Select(role => role.Role).ToArray());

    private static void ValidateCredentials(string username, string displayName, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Trim().Length is < 3 or > 80)
            throw new DomainValidationException("Username must contain between 3 and 80 characters.");
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > 120)
            throw new DomainValidationException("Display name is required and cannot exceed 120 characters.");
        if (string.IsNullOrWhiteSpace(password) || password.Length is < 8 or > 200)
            throw new DomainValidationException("Password must contain between 8 and 200 characters.");
    }

    /// <summary>
    /// Refuses a change that would leave no enabled administrator. Users can only be managed by an admin, and the
    /// first-run registration closes once any user exists, so losing the last admin would lock everyone out.
    /// </summary>
    private async Task RequireAnotherAdmin(AuthUser user, CancellationToken ct)
    {
        if (!user.Enabled || user.Roles.All(x => x.Role != Roles.Admin)) return;
        var anotherAdmin = await db.Users.AnyAsync(
            x => x.Id != user.Id && x.Enabled && x.Roles.Any(r => r.Role == Roles.Admin), ct);
        if (!anotherAdmin) throw new ConflictException("At least one enabled administrator is required.");
    }

    private static IReadOnlyCollection<string> ValidateRoles(IEnumerable<string>? input)
    {
        if (input is null) throw new DomainValidationException("At least one role is required.");
        var roles = input.Select(role => role.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (roles.Length == 0) throw new DomainValidationException("At least one role is required.");
        var unknown = roles.FirstOrDefault(role => !Roles.All.Contains(role));
        if (unknown is not null) throw new DomainValidationException($"Unknown role: {unknown}");
        return roles;
    }
}
