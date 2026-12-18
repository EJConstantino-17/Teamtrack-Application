using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class AntiforgeryTests
{
    private ServiceProvider _provider = null!;

    [SetUp]
    public void SetUp()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDataProtection();
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "TeamTrack.Antiforgery.Test";
        });

        _provider = services.BuildServiceProvider();
    }

    [TearDown]
    public void TearDown()
    {
        _provider.Dispose();
    }

    [Test]
    public async Task ValidToken_IsAccepted()
    {
        using var scope = _provider.CreateScope();

        var antiforgery = scope.ServiceProvider
            .GetRequiredService<IAntiforgery>();

        var context = CreateContext(scope.ServiceProvider);
        var tokens = antiforgery.GetTokens(context);
        context = CreateContext(scope.ServiceProvider);

        context.Request.Headers.Cookie =
            $"TeamTrack.Antiforgery.Test={tokens.CookieToken}";

        context.Request.Headers["RequestVerificationToken"] =
            tokens.RequestToken!;

        Assert.That(
            await antiforgery.IsRequestValidAsync(context),
            Is.True);
    }

    [Test]
    public async Task MissingToken_IsRejected()
    {
        using var scope = _provider.CreateScope();

        var antiforgery = scope.ServiceProvider
            .GetRequiredService<IAntiforgery>();

        var context = CreateContext(scope.ServiceProvider);
        var tokens = antiforgery.GetTokens(context);

        context.Request.Headers.Cookie =
            $"TeamTrack.Antiforgery.Test={tokens.CookieToken}";

        Assert.That(
            await antiforgery.IsRequestValidAsync(context),
            Is.False);
    }

    [Test]
    public async Task InvalidToken_IsRejected()
    {
        using var scope = _provider.CreateScope();

        var antiforgery = scope.ServiceProvider
            .GetRequiredService<IAntiforgery>();

        var context = CreateContext(scope.ServiceProvider);
        var tokens = antiforgery.GetTokens(context);

        context.Request.Headers.Cookie =
            $"TeamTrack.Antiforgery.Test={tokens.CookieToken}";

        context.Request.Headers["RequestVerificationToken"] =
            "invalid-token";

        Assert.That(
            await antiforgery.IsRequestValidAsync(context),
            Is.False);
    }

    private static DefaultHttpContext CreateContext(
        IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };

        context.Request.Method = HttpMethods.Post;

        return context;
    }
}