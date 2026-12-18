using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TeamTrack.Areas.Identity.Pages.Account;

[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountDeletedModel : PageModel
{
    public const string SuccessFlagKey = "AccountDeleted";
    private bool deletionConfirmed;

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        // Also guard unknown handlers and HTTP methods that could otherwise render the page.
        if ((!HttpMethods.IsGet(Request.Method) && !HttpMethods.IsHead(Request.Method))
            || !ConfirmSuccessfulDeletion())
        {
            context.Result = RedirectHome();
        }
    }

    public IActionResult OnGet() => ConfirmSuccessfulDeletion() ? Page() : RedirectHome();

    private bool ConfirmSuccessfulDeletion()
    {
        if (!deletionConfirmed)
        {
            deletionConfirmed = TempData[SuccessFlagKey] is true;
        }
        return deletionConfirmed;
    }

    private RedirectToActionResult RedirectHome() =>
        RedirectToAction("Index", "Home", new { area = "" });
}
