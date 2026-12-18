using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TeamTrack.Areas.Identity.Pages.Account;
using TeamTrack.Areas.Identity.Pages.Account.Manage;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Tests;

[TestFixture]
public sealed class AccountDeletionPageTests
{
    private const string UserId = "authenticated-account";
    private const string Password = "private-input-not-for-redisplay";
    private const string PasswordKey = "Input.Password";

    [TestCase(false)]
    [TestCase(true)]
    public async Task OnGet_LoadsTheAuthenticatedAccountsCurrentEligibility(bool requirePassword)
    {
        // Arrange
        using var fixture = CreatePage();
        fixture.Service.Eligibility = new(true, requirePassword, [Blocker()]);

        // Act
        var result = await fixture.Page.OnGetAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<PageResult>());
            Assert.That(fixture.Service.EligibilityUsers, Is.EqualTo(new[] { UserId }));
            Assert.That(fixture.Page.RequirePassword, Is.EqualTo(requirePassword));
            Assert.That(fixture.Page.CanDelete, Is.False);
            Assert.That(fixture.Page.Blockers, Is.EqualTo(fixture.Service.Eligibility.Blockers));
            Assert.That(fixture.Service.DeleteCalls, Is.Empty);
        });
    }

    [Test]
    public async Task OnGet_WithoutAnAccountClaim_SignsOutWithoutCallingTheService()
    {
        // Arrange
        using var fixture = CreatePage(authenticated: false);

        // Act
        var result = await fixture.Page.OnGetAsync();

        // Assert
        AssertLoginRedirect(result);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.SignIn.SignOutCalls, Is.EqualTo(1));
            Assert.That(fixture.Service.EligibilityUsers, Is.Empty);
            Assert.That(fixture.Service.DeleteCalls, Is.Empty);
        });
    }

    [Test]
    public async Task OnGet_AccountNoLongerExists_SignsOutInsteadOfDisplayingDeletionControls()
    {
        // Arrange
        using var fixture = CreatePage();
        fixture.Service.Eligibility = new(false, false, []);

        // Act
        var result = await fixture.Page.OnGetAsync();

        // Assert
        AssertLoginRedirect(result);
        Assert.That(fixture.SignIn.SignOutCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task OnPost_WithoutConfirmation_DoesNotDeleteAndClearsThePostedPassword()
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page, confirm: false);

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<PageResult>());
            Assert.That(fixture.Service.DeleteCalls, Is.Empty);
            Assert.That(fixture.Service.EligibilityUsers, Is.EqualTo(new[] { UserId }));
            Assert.That(fixture.Page.ModelState.IsValid, Is.False);
            Assert.That(fixture.SignIn.SignOutCalls, Is.Zero);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [TestCase(PasswordKey)]
    [TestCase("OtherField")]
    public async Task OnPost_InvalidModelState_DoesNotDeleteOrRedisplaySecretValues(string errorKey)
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page);
        fixture.Page.ModelState.AddModelError(errorKey, "Invalid input.");

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<PageResult>());
            Assert.That(fixture.Service.DeleteCalls, Is.Empty);
            Assert.That(fixture.Page.ModelState.IsValid, Is.False);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [TestCase(AccountDeletionStatus.ConfirmationRequired)]
    [TestCase(AccountDeletionStatus.InvalidPassword)]
    [TestCase(AccountDeletionStatus.Blocked)]
    [TestCase(AccountDeletionStatus.Conflict)]
    [TestCase(AccountDeletionStatus.Failed)]
    public async Task OnPost_RejectedDeletion_ReloadsEligibilityWithoutSigningOutOrRetainingPassword(
        AccountDeletionStatus status)
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page);
        fixture.Service.Result = new(status);
        fixture.Service.Eligibility = new(true, true, [Blocker()]);

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<PageResult>());
            Assert.That(fixture.Service.DeleteCalls.Single().UserId, Is.EqualTo(UserId));
            Assert.That(fixture.Service.DeleteCalls.Single().Request, Is.EqualTo(new AccountDeletionRequest(true, Password)));
            Assert.That(fixture.Service.EligibilityUsers, Is.EqualTo(new[] { UserId }));
            Assert.That(fixture.Page.Blockers, Is.EqualTo(fixture.Service.Eligibility.Blockers));
            Assert.That(fixture.Page.ModelState.IsValid, Is.False);
            Assert.That(fixture.SignIn.SignOutCalls, Is.Zero);
            Assert.That(fixture.Page.TempData.ContainsKey(AccountDeletedModel.SuccessFlagKey), Is.False);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [Test]
    public async Task OnPost_Success_UsesAuthenticatedIdAndSignsOutBeforeTheSuccessRedirect()
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page);
        fixture.Page.HttpContext.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["userId"] = "another-persons-account"
        });

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        var redirect = result as RedirectToPageResult;
        Assert.Multiple(() =>
        {
            Assert.That(redirect, Is.Not.Null);
            Assert.That(redirect!.PageName, Is.EqualTo("/Account/AccountDeleted"));
            Assert.That(redirect.RouteValues!["area"], Is.EqualTo("Identity"));
            Assert.That(fixture.Service.DeleteCalls.Single().UserId, Is.EqualTo(UserId));
            Assert.That(fixture.SignIn.SignOutCalls, Is.EqualTo(1));
            Assert.That(fixture.Page.TempData[AccountDeletedModel.SuccessFlagKey], Is.EqualTo(true));
            Assert.That(fixture.Service.EligibilityUsers, Is.Empty);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [Test]
    public async Task OnPost_AccountDisappeared_SignsOutWithoutClaimingSuccessfulDeletion()
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page);
        fixture.Service.Result = new(AccountDeletionStatus.NotFound);

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        AssertLoginRedirect(result);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.SignIn.SignOutCalls, Is.EqualTo(1));
            Assert.That(fixture.Page.TempData.ContainsKey(AccountDeletedModel.SuccessFlagKey), Is.False);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [Test]
    public async Task OnPost_WithoutAnAccountClaim_NeverCallsDeletion()
    {
        // Arrange
        using var fixture = CreatePage(authenticated: false);
        PostPassword(fixture.Page);

        // Act
        var result = await fixture.Page.OnPostAsync();

        // Assert
        AssertLoginRedirect(result);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.DeleteCalls, Is.Empty);
            Assert.That(fixture.SignIn.SignOutCalls, Is.EqualTo(1));
            AssertPasswordCleared(fixture.Page);
        });
    }

    [Test]
    public void OnPost_WhenTheWorkflowThrows_StillRemovesThePostedPassword()
    {
        // Arrange
        using var fixture = CreatePage();
        PostPassword(fixture.Page);
        fixture.Service.DeleteError = new InvalidOperationException("Simulated workflow failure.");

        // Act
        var error = Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Page.OnPostAsync());

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Is.EqualTo("Simulated workflow failure."));
            Assert.That(fixture.SignIn.SignOutCalls, Is.Zero);
            Assert.That(fixture.Page.TempData.ContainsKey(AccountDeletedModel.SuccessFlagKey), Is.False);
            AssertPasswordCleared(fixture.Page);
        });
    }

    [TestCase(null, false)]
    [TestCase(false, false)]
    [TestCase("true", false)]
    [TestCase(true, true)]
    public void SuccessPage_OnGet_RequiresTheBooleanSuccessFlag(object? flag, bool expectedPage)
    {
        // Arrange
        var page = CreateSuccessPage(new MemoryTempDataProvider());
        page.TempData[AccountDeletedModel.SuccessFlagKey] = flag;

        // Act
        var result = page.OnGet();

        // Assert
        if (expectedPage)
        {
            Assert.That(result, Is.TypeOf<PageResult>());
        }
        else
        {
            AssertHomeRedirect(result);
        }
    }

    [Test]
    public void SuccessPage_ConsumesTheFlag_AndCannotBeRevisitedOnANewRequest()
    {
        // Arrange
        var provider = new MemoryTempDataProvider();
        var firstPage = CreateSuccessPage(provider);
        firstPage.TempData[AccountDeletedModel.SuccessFlagKey] = true;

        // Act
        var firstResult = firstPage.OnGet();
        firstPage.TempData.Save();
        var nextResult = CreateSuccessPage(provider).OnGet();

        // Assert
        Assert.That(firstResult, Is.TypeOf<PageResult>());
        AssertHomeRedirect(nextResult);
    }

    [TestCase("GET", null, false)]
    [TestCase("GET", true, true)]
    [TestCase("HEAD", true, true)]
    [TestCase("POST", true, false)]
    [TestCase("DELETE", true, false)]
    public void SuccessPage_HandlerFilter_ProtectsUnknownHandlersAndUnsupportedMethods(
        string method,
        object? flag,
        bool expectedAllowed)
    {
        // Arrange
        var page = CreateSuccessPage(new MemoryTempDataProvider());
        page.HttpContext.Request.Method = method;
        page.TempData[AccountDeletedModel.SuccessFlagKey] = flag;
        var context = new PageHandlerExecutingContext(
            page.PageContext, new List<IFilterMetadata>(), handlerMethod: null,
            new Dictionary<string, object?>(), page);

        // Act
        page.OnPageHandlerExecuting(context);

        // Assert
        if (expectedAllowed)
        {
            Assert.That(context.Result, Is.Null);
            Assert.That(page.OnGet(), Is.TypeOf<PageResult>());
        }
        else
        {
            AssertHomeRedirect(context.Result!);
        }
    }

    private static AccountDeletionBlocker Blocker() =>
        new(4, "Team project", AccountDeletionBlockerKind.ReassignTasks, "Reassign the unfinished task.");

    private static void PostPassword(DeletePersonalDataModel page, bool confirm = true)
    {
        page.Input = new() { Password = Password, ConfirmDeletion = confirm };
        page.ModelState.SetModelValue(PasswordKey, Password, Password);
        // Direct handler tests do not run MVC's model-validation pipeline.
        page.ModelState.MarkFieldValid(PasswordKey);
    }

    private static void AssertPasswordCleared(DeletePersonalDataModel page)
    {
        Assert.That(page.Input.Password, Is.Null);
        if (page.ModelState.TryGetValue(PasswordKey, out var entry))
        {
            Assert.That(entry.RawValue, Is.Null);
            Assert.That(entry.AttemptedValue, Is.Null);
        }
        Assert.That(page.ModelState.Values.SelectMany(value => value.Errors)
            .Any(error => error.ErrorMessage.Contains(Password, StringComparison.Ordinal)), Is.False);
    }

    private static void AssertLoginRedirect(IActionResult result)
    {
        var redirect = result as RedirectToPageResult;
        Assert.Multiple(() =>
        {
            Assert.That(redirect, Is.Not.Null);
            Assert.That(redirect!.PageName, Is.EqualTo("/Account/Login"));
            Assert.That(redirect.RouteValues!["area"], Is.EqualTo("Identity"));
        });
    }

    private static void AssertHomeRedirect(IActionResult result)
    {
        var redirect = result as RedirectToActionResult;
        Assert.Multiple(() =>
        {
            Assert.That(redirect, Is.Not.Null);
            Assert.That(redirect!.ActionName, Is.EqualTo("Index"));
            Assert.That(redirect.ControllerName, Is.EqualTo("Home"));
        });
    }

    private static PageFixture CreatePage(bool authenticated = true) => new(authenticated);

    private static AccountDeletedModel CreateSuccessPage(MemoryTempDataProvider provider)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        return new AccountDeletedModel
        {
            PageContext = CreatePageContext(context),
            TempData = new TempDataDictionary(context, provider)
        };
    }

    private static PageContext CreatePageContext(HttpContext context) => new()
    {
        HttpContext = context,
        RouteData = new RouteData(),
        ActionDescriptor = new CompiledPageActionDescriptor()
    };

    private sealed class PageFixture : IDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        private readonly UserManager<ApplicationUser> users;

        public FakeDeletionService Service { get; } = new();
        public RecordingSignInManager SignIn { get; }
        public DeletePersonalDataModel Page { get; }

        public PageFixture(bool authenticated)
        {
            var options = Options.Create(new IdentityOptions());
            users = new(new UnusedUserStore(), options, new PasswordHasher<ApplicationUser>(),
                [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), services,
                NullLogger<UserManager<ApplicationUser>>.Instance);
            var context = new DefaultHttpContext
            {
                User = authenticated
                    ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId)], "Test"))
                    : new ClaimsPrincipal(new ClaimsIdentity())
            };
            SignIn = new(users, context, options);
            Page = new(users, SignIn, Service)
            {
                PageContext = CreatePageContext(context),
                TempData = new TempDataDictionary(context, new MemoryTempDataProvider())
            };
        }

        public void Dispose()
        {
            users.Dispose();
            services.Dispose();
        }
    }

    private sealed class FakeDeletionService : IAccountDeletionService
    {
        public AccountDeletionEligibility Eligibility { get; set; } = new(true, true, []);
        public AccountDeletionResult Result { get; set; } = new(AccountDeletionStatus.Succeeded);
        public Exception? DeleteError { get; set; }
        public List<string> EligibilityUsers { get; } = [];
        public List<(string UserId, AccountDeletionRequest Request)> DeleteCalls { get; } = [];

        public Task<AccountDeletionEligibility> GetEligibilityAsync(string userId, CancellationToken ct = default)
        {
            EligibilityUsers.Add(userId);
            return Task.FromResult(Eligibility);
        }

        public Task<AccountDeletionResult> DeleteAsync(
            string userId, AccountDeletionRequest request, CancellationToken ct = default)
        {
            DeleteCalls.Add((userId, request));
            return DeleteError is null ? Task.FromResult(Result) : Task.FromException<AccountDeletionResult>(DeleteError);
        }
    }

    private sealed class RecordingSignInManager(
        UserManager<ApplicationUser> users,
        HttpContext context,
        IOptions<IdentityOptions> options) : SignInManager<ApplicationUser>(
            users, new HttpContextAccessor { HttpContext = context },
            new UserClaimsPrincipalFactory<ApplicationUser>(users, options), options,
            NullLogger<SignInManager<ApplicationUser>>.Instance,
            new AuthenticationSchemeProvider(
                global::Microsoft.Extensions.Options.Options.Create(new AuthenticationOptions())),
            new DefaultUserConfirmation<ApplicationUser>())
    {
        public int SignOutCalls { get; private set; }

        public override Task SignOutAsync()
        {
            SignOutCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryTempDataProvider : ITempDataProvider
    {
        private Dictionary<string, object> data = [];

        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>(data);

        public void SaveTempData(HttpContext context, IDictionary<string, object> values) => data = new(values);
    }

    // GetUserId(ClaimsPrincipal) uses claims only. Any accidental store operation fails this page test.
    private sealed class UnusedUserStore : IUserStore<ApplicationUser>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task SetUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByNameAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    }
}
