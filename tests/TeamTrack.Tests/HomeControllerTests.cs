using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TeamTrack.Controllers;
using TeamTrack.Models;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class HomeControllerTests
{
    [Test]
    public void Index_WhenUserIsNotAuthenticated_ReturnsLandingPageView()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: false);

        // Act
        var result = controller.Index();

        // Assert
        Assert.That(result, Is.TypeOf<ViewResult>());
    }

    [Test]
    public void Index_WhenUserIsAuthenticated_RedirectsToProjects()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: true);

        // Act
        var result = controller.Index();

        // Assert
        var redirect = result as RedirectToActionResult;
        Assert.Multiple(() =>
        {
            Assert.That(redirect, Is.Not.Null);
            Assert.That(redirect!.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Projects"));
        });
    }

    [Test]
    public void Privacy_ReturnsView()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: false);

        // Act
        var result = controller.Privacy();

        // Assert
        Assert.That(result, Is.TypeOf<ViewResult>());
    }

    [Test]
    public void Error_ReturnsAnErrorViewWithARequestIdentifier()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.TraceIdentifier = "teamtrack-test-trace";

        // Act
        var result = controller.Error() as ViewResult;
        var model = result?.Model as ErrorViewModel;

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(model, Is.Not.Null);
            Assert.That(model!.RequestId, Is.Not.Null.And.Not.Empty);
        });
    }

    private static HomeController CreateController(bool isAuthenticated)
    {
        var identity = isAuthenticated
            ? new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "Student") }, "TestAuth")
            : new ClaimsIdentity();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity)
        };

        return new HomeController
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }
}
