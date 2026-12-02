using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace HackerNewsBestStories.Api.Security;

public static class RankingAuthentication
{
    public const string ReadPolicy = "StoriesRead";
    public const string ReadScope = "stories:read";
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

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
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

        services.AddAuthorization(options => options.AddPolicy(ReadPolicy, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.FindAll("scope")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(ReadScope, StringComparer.Ordinal));
        }));

        return services;
    }
}
