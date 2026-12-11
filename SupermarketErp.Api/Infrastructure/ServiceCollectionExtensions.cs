using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SupermarketErp.Api.Features.Auth;
using SupermarketErp.Api.Features.Ecommerce;
using SupermarketErp.Api.Features.Finance;
using SupermarketErp.Api.Features.Inventory;
using SupermarketErp.Api.Features.Pos;
using SupermarketErp.Api.Features.Pricing;
using SupermarketErp.Api.Features.Procurement;

namespace SupermarketErp.Api.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSupermarketErp(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        services.AddControllers();
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            options.SerializerOptions.Converters.Add(new JavaInstantJsonConverter());
        });

        services.AddSingleton(new SqlServerDataSource(DatabaseConnectionString.Create(configuration)));
        services.AddDbContext<AuthDbContext>((serviceProvider, options) =>
            options.UseSqlServer(serviceProvider.GetRequiredService<SqlServerDataSource>().ConnectionString));
        services.AddDbContext<BusinessDbContext>((serviceProvider, options) =>
            options.UseSqlServer(serviceProvider.GetRequiredService<SqlServerDataSource>().ConnectionString));
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IProductService, ProductService>();
        services.AddScoped<IInventoryRepository, InventoryRepository>();
        services.AddScoped<IInventoryService, InventoryService>();
        services.AddSingleton<IProductImageStorage, ProductImageStorage>();
        services.AddScoped<IPricingRepository, PricingRepository>();
        services.AddScoped<IPricingCalculator, PricingService>();
        services.AddScoped<IPricingManagementService, PricingManagementService>();
        services.AddScoped<IProcurementRepository, ProcurementRepository>();
        services.AddScoped<IProcurementService, ProcurementService>();
        services.AddScoped<IPurchaseOrderLookup, PurchaseOrderLookup>();
        services.AddScoped<IFinanceRepository, FinanceRepository>();
        services.AddScoped<IFinanceService, FinanceService>();
        services.AddScoped<JournalPoster>();
        services.AddScoped<IOutboxHandler, SaleCompletedHandler>();
        services.AddScoped<IOutboxHandler, OnlineSaleConfirmedHandler>();
        services.AddScoped<IOutboxHandler, CashSessionOpenedHandler>();
        services.AddScoped<IOutboxHandler, CashSessionClosedHandler>();
        services.AddScoped<IOutboxHandler, GoodsReceivedHandler>();
        services.AddScoped<IOutboxHandler, StockWrittenOffHandler>();
        services.AddScoped<IOutboxHandler, LowStockAlertHandler>();
        services.AddScoped<IOutboxHandler, PurchaseOrderEmailHandler>();
        services.AddSingleton<IEmailSender, SmtpEmailSender>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IEventOutbox, EventOutbox>();
        services.AddScoped<IPosRepository, PosRepository>();
        services.AddScoped<IPosService, PosService>();
        services.AddScoped<IInventoryStock, InventoryStock>();
        services.AddScoped<IStorefrontCatalog, StorefrontCatalog>();
        services.AddScoped<IStorefrontRepository, StorefrontRepository>();
        services.AddScoped<IStorefrontOrderService, StorefrontOrderService>();
        services.AddScoped<IStripeCheckoutService, StripeCheckoutService>();
        services.AddHttpClient("stripe", client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<ScannerPairingStore>();
        services.AddScoped<ScannerPairingService>();
        services.AddHostedService<OutboxProcessor>();
        services.AddHostedService<OnlineOrderExpiryWorker>();

        AddAuthentication(services, configuration);
        AddAuthorization(services);
        services.AddSingleton<LoginRateLimiter>();
        // Development accepts any local or private-network origin so the Vite dev server just works. Everywhere else a
        // browser origin is only trusted when it is listed in CORS_ALLOWED_ORIGINS (comma separated, e.g. https://erp.example.com).
        var allowedOrigins = (configuration["CORS_ALLOWED_ORIGINS"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(origin => origin.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        services.AddCors(options => options.AddPolicy("java-compatible", policy => policy
            .SetIsOriginAllowed(origin => environment.IsDevelopment() ? IsAllowedDevelopmentOrigin(origin) : allowedOrigins.Contains(origin.TrimEnd('/')))
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));
        services.AddOpenApi();
        services.AddProblemDetails();

        return services;
    }

    private static void AddAuthentication(IServiceCollection services, IConfiguration configuration)
    {
        var secret = configuration["JWT_SECRET"];
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32)
        {
            throw new InvalidOperationException("JWT_SECRET must be set and contain at least 32 bytes.");
        }

        var issuer = configuration["JWT_ISSUER"] ?? "supermarket-erp";
        var audience = configuration["JWT_AUDIENCE"] ?? "supermarket-web";
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                    ValidateLifetime = true,
                    RoleClaimType = "roles",
                    NameClaimType = "sub",
                    ClockSkew = TimeSpan.FromSeconds(60)
                };
            });
    }

    private static void AddAuthorization(IServiceCollection services)
    {
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
            options.AddPolicy(Policies.StaffRead, policy => policy.RequireRole(
                Roles.Admin, Roles.Manager, Roles.Cashier, Roles.InventoryManager, Roles.Accountant));
            options.AddPolicy(Policies.InventoryWrite, policy => policy.RequireRole(
                Roles.Admin, Roles.Manager, Roles.InventoryManager));
            options.AddPolicy(Policies.OrdersRead, policy => policy.RequireRole(
                Roles.Admin, Roles.Manager, Roles.InventoryManager, Roles.Accountant));
            options.AddPolicy(Policies.Admin, policy => policy.RequireRole(Roles.Admin));
        });
    }

    private static bool IsAllowedDevelopmentOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.IsDefaultPort)
        {
            return false;
        }

        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(uri.Host, out var address))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 127
                || bytes[0] == 10
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 172 && bytes[1] == 16)
            : IPAddress.IsLoopback(address);
    }
}
