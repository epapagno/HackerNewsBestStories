using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using HackerNewsBestStories.Api.Controllers;
using HackerNewsBestStories.Api.Models;
using HackerNewsBestStories.Api.Options;
using HackerNewsBestStories.Api.Security;
using HackerNewsBestStories.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

namespace HackerNewsBestStories.Tests;

public class JwtAuthenticationTests
{
    private const string Issuer = "dotnet-user-jwts";
    private const string Audience = "hackernews-api";
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    [Theory]
    [InlineData("missing", 401)]
    [InlineData("malformed", 401)]
    [InlineData("expired", 401)]
    [InlineData("wrong-signature", 401)]
    [InlineData("wrong-issuer", 401)]
    [InlineData("wrong-audience", 401)]
    [InlineData("missing-scope", 403)]
    [InlineData("wrong-scope", 403)]
    [InlineData("valid", 200)]
    [InlineData("multiple-scopes", 200)]
    public async Task StoriesEndpoint_EnforcesJwtAuthenticationAndScope(string scenario, int expectedStatus)
    {
        var service = new Mock<IBestStoriesService>(MockBehavior.Strict);
        service.Setup(x => x.GetBestStoriesResultAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BestStoriesResult([], DateTimeOffset.UtcNow, DataOrigin.Cache, false));

        using var server = CreateServer(service.Object);
        using var client = server.CreateClient();
        if (scenario != "missing")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", scenario == "malformed" ? "not-a-jwt" : CreateToken(scenario));

        using var response = await client.GetAsync("/api/stories/best?qtyStories=10");

        Assert.Equal((HttpStatusCode)expectedStatus, response.StatusCode);
        service.Verify(x => x.GetBestStoriesResultAsync(10, It.IsAny<CancellationToken>()),
            expectedStatus == 200 ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task HealthEndpoint_RemainsAccessibleWithoutToken()
    {
        using var server = CreateServer(new Mock<IBestStoriesService>(MockBehavior.Strict).Object);
        using var client = server.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void MissingSigningKey_PreventsStartup()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => services.AddRankingAuthentication(configuration));
    }

    private TestServer CreateServer(IBestStoriesService service)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = Issuer,
                ["Authentication:Schemes:Bearer:SigningKeys:0:Value"] = Convert.ToBase64String(_key)
            }).Build();

        return new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddControllers().AddApplicationPart(typeof(StoriesController).Assembly);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
                    new HackerNewsOptions { MaxRequestedStories = 500 }));
                services.AddSingleton(service);
                services.AddHealthChecks();
                services.AddRankingAuthentication(configuration);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapControllers();
                    endpoints.MapHealthChecks("/health/ready").AllowAnonymous();
                });
            }));
    }

    private string CreateToken(string scenario)
    {
        var now = DateTime.UtcNow;
        var claims = new List<Claim> { new("sub", "test-client") };
        if (scenario != "missing-scope")
            claims.Add(new Claim("scope", scenario switch
            {
                "wrong-scope" => "stories:write",
                "multiple-scopes" => "profile stories:read",
                _ => "stories:read"
            }));

        var key = scenario == "wrong-signature" ? RandomNumberGenerator.GetBytes(32) : _key;
        var jwt = new JwtSecurityToken(
            issuer: scenario == "wrong-issuer" ? "other-issuer" : Issuer,
            audience: scenario == "wrong-audience" ? "other-api" : Audience,
            claims: claims,
            notBefore: now.AddMinutes(-10),
            expires: scenario == "expired" ? now.AddMinutes(-1) : now.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }
}
