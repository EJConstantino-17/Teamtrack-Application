using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamTrack.Data;
using TeamTrack.Models;
using TeamTrack.Services;

namespace TeamTrack.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ActivityHistoryController(ApplicationDbContext db, UserManager<ApplicationUser> users) : Controller
{
    private const int PageSize = 25;

    [HttpGet]
    public async Task<IActionResult> Index(int projectId, ActivityHistoryFilter filter, int page, CancellationToken ct)
    {
        var userId = users.GetUserId(User);
        var projectTitle = await db.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == projectId && member.UserId == userId && member.RemovedAt == null)
            .Select(member => member.Project.Title).SingleOrDefaultAsync(ct);
        if (projectTitle is null)
        {
            return NotFound();
        }

        var events = db.ProjectActivities.AsNoTracking().Where(item => item.ProjectId == projectId);
        var members = await db.ProjectMembers.AsNoTracking()
            .Where(item => item.ProjectId == projectId)
            .OrderBy(item => item.User.FullName).ThenBy(item => item.Id)
            .Select(item => new ActivityMemberOption(item.Id, item.User.FullName, item.RemovedAt.HasValue))
            .ToListAsync(ct);
        var eventTypes = await events.Select(item => item.EventType).Distinct().OrderBy(item => item).ToListAsync(ct);

        if (filter.From is DateOnly fromDate && filter.To is DateOnly toDate && fromDate > toDate)
        {
            ModelState.AddModelError(nameof(filter.From), "The start date must be on or before the end date.");
        }

        if (!ModelState.IsValid)
        {
            return View(new ActivityHistoryPage(projectId, projectTitle, filter, members, eventTypes, [], 1, 1));
        }

        if (filter.MemberId is int memberId)
        {
            events = events.Where(item => item.ActorMemberId == memberId);
        }

        if (filter.EventType is { Length: > 0 } eventType)
        {
            events = events.Where(item => item.EventType == eventType);
        }

        if (filter.From is DateOnly from && from > DateOnly.MinValue)
        {
            var start = PhilippineMidnight(from);
            events = events.Where(item => item.OccurredAt >= start);
        }

        if (filter.To is DateOnly to && to < DateOnly.MaxValue)
        {
            var endExclusive = PhilippineMidnight(to.AddDays(1));
            events = events.Where(item => item.OccurredAt < endExclusive);
        }

        var count = await events.CountAsync(ct);
        var totalPages = Math.Max(1, (int)Math.Ceiling(count / (double)PageSize));
        page = Math.Clamp(page, 1, totalPages);
        var entries = await events.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
            .Skip((page - 1) * PageSize).Take(PageSize)
            .Select(item => new ActivityHistoryEntry(item.Actor.User.FullName, item.EventType,
                item.Description, item.OccurredAt)).ToListAsync(ct);
        return View(new ActivityHistoryPage(projectId, projectTitle, filter, members, eventTypes, entries, page, totalPages));
    }

    private static DateTimeOffset PhilippineMidnight(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MinValue), ProjectTaskService.DeadlineOffset);
}
