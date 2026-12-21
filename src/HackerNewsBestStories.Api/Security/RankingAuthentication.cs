using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace HackerNewsBestStories.Api.Security;

public static class RankingAuthentication
{
    public const string ReadPolicy = "StoriesRead";
    public const string ReadScope = "stories:read";
    public const string ReadRole = "Stories.Read";
    public const string DelegatedReadScope = "Stories.Read.Delegated";
    private const string EntraScheme = "EntraId";
    private const string Issuer = "dotnet-user-jwts";
    private const string Audience = "hackernews-api";

    public static IServiceCollection AddRankingAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        var signingKeys = configuration.GetSection("Authentication:Schemes:Bearer:SigningKeys")
            .GetChildren()
            .Where(key => key["Issuer"] == Issuer)
            .Select(key => key["Value"])
            .ToArray();

        if (signingKeys.Length != 1 || string.IsNullOrWhiteSpace(signingKeys[0]))
            throw new InvalidOperationException("Configure the local JWT signing key before starting the API.");

        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(signingKeys[0]!);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("The JWT signing key must be Base64 encoded.");
        }

        if (keyBytes.Length < 32)
            throw new InvalidOperationException("The JWT signing key must contain at least 256 bits.");

        // Entra ID is opt-in so existing deployments and legacy-only tests keep working.
        var tenantId = configuration["EntraId:TenantId"];
        var apiClientId = configuration["EntraId:ApiClientId"];
        var consumerClientId = configuration["EntraId:ConsumerClientId"];
        var interactiveClientId = configuration["EntraId:InteractiveClientId"];
        var entraEnabled = configuration.GetValue<bool>("EntraId:Enabled");

        if (entraEnabled && (!Guid.TryParse(tenantId, out _) ||
            !Guid.TryParse(apiClientId, out _) ||
            !Guid.TryParse(consumerClientId, out _)))
            throw new InvalidOperationException("Configure valid Entra ID tenant, API and consumer IDs.");

        // Delegated access is optional and does not change existing M2M deployments.
        var delegatedEnabled = entraEnabled && !string.IsNullOrWhiteSpace(interactiveClientId);
        if (delegatedEnabled && (!Guid.TryParse(interactiveClientId, out var interactiveId) ||
            interactiveId == Guid.Parse(consumerClientId!)))
            throw new InvalidOperationException("Configure a valid, distinct Entra ID interactive client ID.");

        var entraIssuer = $"https://sts.windows.net/{tenantId}/";

        var authentication = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = Issuer,
                    ValidateAudience = true,
                    ValidAudience = Audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.Zero
                };
            });

        if (entraEnabled)
        {
            authentication.AddJwtBearer(EntraScheme, options =>
            {
                options.Authority = $"https://login.microsoftonline.com/{tenantId}";
                options.RequireHttpsMetadata = true;
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = entraIssuer,
                    ValidateAudience = true,
                    ValidAudience = $"api://{apiClientId}",
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    RoleClaimType = "roles",
                    ClockSkew = TimeSpan.Zero
                };
            });
        }

        services.AddAuthorization(options => options.AddPolicy(ReadPolicy, policy =>
        {
            policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
            if (entraEnabled)
                policy.AddAuthenticationSchemes(EntraScheme);

            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.Identities.Any(identity =>
                identity.IsAuthenticated &&
                (
                    (identity.HasClaim("iss", Issuer) &&
                     identity.FindAll("scope")
                        .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        .Contains(ReadScope, StringComparer.Ordinal))
                    || //By Application Role   
                    (entraEnabled &&
                     identity.HasClaim("iss", entraIssuer) &&
                     identity.HasClaim("ver", "1.0") &&
                     identity.HasClaim("appid", consumerClientId!) &&
                     identity.HasClaim("roles", ReadRole) &&
                     !identity.HasClaim(claim => claim.Type == "scp"))
                    || //By Delegated Scope 
                    (delegatedEnabled &&
                     identity.HasClaim("iss", entraIssuer) &&
                     identity.HasClaim("ver", "1.0") &&
                     identity.HasClaim("appid", interactiveClientId!) &&
                     identity.FindAll("scp")
                        .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        .Contains(DelegatedReadScope, StringComparer.Ordinal))
                )));
        }));

        return services;
    }
}
