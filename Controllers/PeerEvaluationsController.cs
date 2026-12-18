using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PeerEvaluationsController(
    ApplicationDbContext db, UserManager<ApplicationUser> users, PeerEvaluationService evaluations) : Controller
{
    private string UserId => users.GetUserId(User)!;

    public async Task<IActionResult> Index(int projectId, CancellationToken ct)
    {
        var members = db.ProjectMembers.AsNoTracking().Where(member =>
            member.ProjectId == projectId && member.RemovedAt == null);
        var actor = await members.Include(member => member.Project)
            .SingleOrDefaultAsync(member => member.UserId == UserId, ct);
        if (actor is null)
        {
            return NotFound();
        }

        var evaluation = await db.PeerEvaluations.AsNoTracking().SingleOrDefaultAsync(
            item => item.ProjectId == projectId, ct);
        var readOnly = ProjectWorkspaceService.IsReadOnly(actor.Project);
        var isOpen = evaluation is { ClosedAt: null } && !readOnly;
        var count = await members.CountAsync(ct);
        var submittedCount = isOpen ? await db.PeerEvaluationSubmissions.CountAsync(item =>
            item.ProjectId == projectId && item.Rater.RemovedAt == null, ct) : 0;
        var ratings = db.PeerRatings.AsNoTracking().Where(item => item.ProjectId == projectId);
        var saved = isOpen ? await ratings.Where(item => item.RaterMemberId == actor.Id)
            .Select(item => new PeerRatingInput
            {
                MemberId = item.RatedMemberId, QualityOfWork = item.QualityOfWork, Reliability = item.Reliability,
                Teamwork = item.Teamwork, Participation = item.Participation, Comment = item.Comment
            }).ToDictionaryAsync(item => item.MemberId, ct) : [];
        var targets = isOpen
            ? await members.Where(item => item.Id != actor.Id).OrderBy(item => item.User.FullName)
                .ThenBy(item => item.Id).Select(item => new PeerRatingTarget(item.Id, item.User.FullName, null)).ToArrayAsync(ct)
            : [];
        foreach (var (index, target) in targets.Index())
            targets[index] = target with { Saved = saved.GetValueOrDefault(target.MemberId) };

        var isClosed = evaluation?.ClosedAt is not null;
        var minimum = PeerEvaluationService.MinimumRatingsToPublish;
        if (isClosed)
        {
            // Every accepted submission rates the entire evaluation roster except the rater.
            var teammatesPerSubmission = await ratings.GroupBy(item => item.RaterMemberId)
                .Select(group => (int?)group.Count()).MaxAsync(ct);
            minimum = Math.Min(minimum, teammatesPerSubmission ?? minimum);
        }

        var receivedComments = isClosed
            ? await ratings.Where(item => item.RatedMemberId == actor.Id && item.Comment != null && item.Comment != "")
                .Select(item => item.Comment!).OrderBy(comment => comment).ToArrayAsync(ct)
            : [];

        var averages = isClosed
            ? await ratings
                .GroupBy(item => new { item.RatedMemberId, item.RatedMember.User.FullName })
                .Where(group => group.Count() >= minimum)
                .OrderBy(group => group.Key.FullName).ThenBy(group => group.Key.RatedMemberId)
                .Select(group => new PeerEvaluationAverage(group.Key.FullName,
                    group.Average(item => (decimal)item.QualityOfWork),
                    group.Average(item => (decimal)item.Reliability),
                    group.Average(item => (decimal)item.Teamwork),
                    group.Average(item => (decimal)item.Participation))).ToArrayAsync(ct)
            : [];

        return View(new PeerEvaluationWorkspace(projectId, actor.Project.Title,
            actor.IsLeader && !readOnly && evaluation is null && count >= 2,
            actor.IsLeader && !readOnly, isOpen, saved.Count > 0, evaluation is not null, count, submittedCount, targets, averages, minimum, receivedComments));
    }

    [HttpPost]
    public async Task<IActionResult> Open(int projectId, CancellationToken ct) =>
        Respond(projectId, await evaluations.SetOpenAsync(projectId, UserId, open: true, ct), "Peer evaluation opened.");

    [HttpPost]
    public async Task<IActionResult> Close(int projectId, CancellationToken ct, [FromForm] bool confirmed = false) =>
        !confirmed ? BadRequest() :
        Respond(projectId, await evaluations.SetOpenAsync(projectId, UserId, open: false, ct), "Peer evaluation closed.");

    [HttpPost]
    public async Task<IActionResult> Submit(int projectId, SubmitPeerEvaluationInput input, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return Respond(projectId, EvaluationResult.InvalidTeam, string.Empty);
        }

        return Respond(projectId, await evaluations.SubmitAsync(projectId, UserId, input.Ratings, ct),
            "Your evaluation has been saved.");
    }

    private IActionResult Respond(int projectId, EvaluationResult result, string message)
    {
        if (result == EvaluationResult.NotFound)
        {
            return NotFound();
        }

        TempData["EvaluationNotice"] = result switch
        {
            EvaluationResult.Success => message,
            EvaluationResult.Incomplete => "Every active member must submit before you can close the evaluation.",
            EvaluationResult.NotEnoughMembers => "At least two active members are required.",
            EvaluationResult.InvalidTeam => "Rate every teammate once, using a score of 1 to 5 for each criterion and comments up to 1,000 characters.",
            _ => "This evaluation action is unavailable."
        };
        return RedirectToAction(nameof(Index), new { projectId });
    }
}
