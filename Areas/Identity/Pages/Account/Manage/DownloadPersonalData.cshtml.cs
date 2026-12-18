using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TeamTrack.Areas.Identity.Pages.Account.Manage;

[Authorize]
public class DownloadPersonalDataModel : PageModel
{
    public IActionResult OnGet()
    {
        return NotFound();
    }

    public IActionResult OnPost()
    {
        return NotFound();
    }
}