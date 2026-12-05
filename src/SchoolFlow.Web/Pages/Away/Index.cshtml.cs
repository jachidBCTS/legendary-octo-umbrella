using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core.Workflows;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages.Away;

public class IndexModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly NotificationService _notifications;
    private readonly AuditService _audit;

    public IndexModel(AppDbContext db, NotificationService notifications, AuditService audit)
    {
        _db = db;
        _audit = audit;
        _notifications = notifications;
    }

    public List<Delegation> Mine { get; private set; } = new();
    public List<Delegation> ForOthers { get; private set; } = new();
    /// <summary>Queue #89: for admins, every stand-in that is active or upcoming, whoever set it.</summary>
    public List<Delegation> Everyone { get; private set; } = new();
    public Func<string, string> NameOf { get; private set; } = e => e;

    public async Task OnGetAsync()
    {
        var email = User.Email();
        var today = DateTime.Now.Date;
        Mine = await _db.Delegations.AsNoTracking().Where(d => d.FromEmail == email && email != "").OrderByDescending(d => d.EndsOn).Take(30).ToListAsync();
        ForOthers = await _db.Delegations.AsNoTracking().Where(d => d.ToEmail == email && email != "" && d.EndsOn >= today).OrderBy(d => d.StartsOn).ToListAsync();
        if (User.IsAdmin())
            Everyone = await _db.Delegations.AsNoTracking().Where(d => d.EndsOn >= today).OrderBy(d => d.StartsOn).Take(200).ToListAsync();
        NameOf = await Journey.NamesAsync(_db, Everyone.Concat(ForOthers).SelectMany(d => new[] { d.FromEmail, d.ToEmail }));
    }

    /// <param name="forEmail">
    /// Queue #89 (feature review, Dec 5, 2026): an admin may name a stand-in for someone else who is away without
    /// warning (out sick). Blank = for the person signed in. Recorded in the audit log, and the person is told.
    /// </param>
    public async Task<IActionResult> OnPostAddAsync(string? to, DateTime? startsOn, DateTime? endsOn, string? forEmail, CancellationToken ct)
    {
        var me = User.Email();
        if (me.Length == 0) return Fail("Your account has no email address.");
        to = (to ?? "").Trim().ToLowerInvariant();
        forEmail = (forEmail ?? "").Trim().ToLowerInvariant();
        var byAdmin = forEmail.Length > 0 && forEmail != me;
        if (byAdmin && !User.IsAdmin()) return NotFound();
        var email = byAdmin ? forEmail : me;
        var domains = HttpContext.RequestServices.GetRequiredService<DomainPolicy>();
        if (byAdmin && (email.Length > 320 || !IsEmail(email) || !domains.IsAllowed(email))) return Fail("Enter the district email address of the person who is away.");
        var awayName = byAdmin ? (await Journey.NamesAsync(_db, new[] { email }, ct))(email) : User.DisplayName();
        if (to.Length > 320 || !IsEmail(to)) return Fail("Enter the stand-in's email address.");
        if (!domains.IsAllowed(to)) return Fail($"The stand-in must have a district address ({domains.Describe()}).");
        if (to == email) return Fail(byAdmin ? "Someone cannot be their own stand-in." : "You cannot be your own stand-in.");
        if (startsOn is null || endsOn is null) return Fail("Choose both dates.");
        var start = startsOn.Value.Date;
        var end = endsOn.Value.Date;
        if (end < start) return Fail("The end date is before the start date.");
        if (end < DateTime.Now.Date) return Fail("Those dates are already in the past.");
        if ((end - start).TotalDays > 366) return Fail("A stand-in can cover at most a year at a time.");
        // Passing approvals along a chain of stand-ins would be impossible to follow; one hop only.
        if (await _db.Delegations.AnyAsync(d => d.FromEmail == to && d.StartsOn <= end && d.EndsOn >= start, ct))
            return Fail($"{to} has named a stand-in of their own for those dates. Choose someone who will be in.");

        var delegation = new Delegation { FromEmail = email, ToEmail = to, StartsOn = start, EndsOn = end, CreatedAt = DateTime.UtcNow };
        _db.Delegations.Add(delegation);

        // Approvals already waiting on this person are opened to the stand-in straight away.
        var opened = 0;
        if (delegation.IsActiveOn(DateTime.Now))
        {
            var needle = ";" + email + ";";
            var waiting = await _db.ApprovalTasks.Where(t => t.Status == ApprovalStatus.Pending && t.Assignees.Contains(needle)).ToListAsync(ct);
            var runIds = waiting.Select(t => t.RunId).ToList();
            var runs = await _db.Runs.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
            foreach (var task in waiting)
            {
                // Test requests (queue #28) only ever go to the person testing (security review, Nov 30, 2026).
                if (!runs.TryGetValue(task.RunId, out var run) || run.IsTest || !RunStatus.IsWaitingOnPeople(run.Status)) continue;
                if (run.SubmitterEmail == to || task.CanBeDecidedBy(to) || task.HasApproved(email)) continue;
                task.StandIns = (task.StandIns.Length == 0 ? ";" : task.StandIns) + $"{to}={email};";
                task.RebuildExtra();
                _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow, NodeId = task.NodeId, Kind = "info", Message = $"{email} is away, so {to} can decide in their place." });
                await _notifications.NotifyAsync(new[] { to }, $"Approval needed: {run.Label}",
                    $"You are standing in for {awayName}. {(string.IsNullOrEmpty(run.SubmitterName) ? "A request" : run.SubmitterName + "’s request")} is waiting for a decision: {task.Title}.",
                    $"/Requests/Detail/{run.Id}", ct, card: RunService.Card(run, "Approval needed", EmailTones.Blue, $"{run.Label} needs your decision",
                        $"You are standing in for **{awayName}**, who is away. This request is waiting for a decision.", "Review and decide",
                        byAdmin ? $"You got this because an admin named you as {awayName}’s stand-in." : $"You got this because {awayName} named you as their stand-in.",
                        new[] { new EmailRow("Step", RunService.StepText(task.Title, task.Position)), new EmailRow("Standing in for", awayName) },
                        new[] { new EmailNote("Instructions for this step", task.Instructions) }));
                opened++;
            }
        }
        await _notifications.NotifyAsync(new[] { to }, $"You are {awayName}’s stand-in",
            $"{(byAdmin ? "An admin" : awayName)} has named you to approve requests in {(byAdmin ? awayName + "’s" : "their")} place from {start:MMM d, yyyy} to {end:MMM d, yyyy}.", "/Away", ct,
            card: new EmailCard
            {
                Tag = "Stand-in", Tone = EmailTones.Blue, Headline = $"You are {awayName}’s stand-in",
                Intro = byAdmin ? $"An admin has named you to approve requests in **{awayName}**’s place while they are away. Approvals that reach them in this time will also come to you." : $"**{awayName}** has named you to approve requests in their place while they are away. Approvals that reach them in this time will also come to you.",
                Rows = new() { new("From", start.ToString("dddd, MMM d, yyyy")), new("To", end.ToString("dddd, MMM d, yyyy")) },
                Button = "Open Greenlight", Preview = byAdmin ? $"You can approve in {awayName}’s place from {start:MMM d} to {end:MMM d}." : $"{awayName} named you to approve in their place from {start:MMM d} to {end:MMM d}.",
                Why = byAdmin ? $"You got this because an admin named you as {awayName}’s stand-in." : $"You got this because {awayName} named you on their Away page.",
            });
        if (byAdmin)
        {
            _audit.Record(User, "delegation.added", email, $"{to} stands in for {email} from {start:yyyy-MM-dd} to {end:yyyy-MM-dd}; {opened} waiting approval(s) opened to them.");
            // The person who is away hears about it too, so they can remove it when they are back.
            await _notifications.NotifyAsync(new[] { email }, $"{to} is standing in for you",
                $"While you are away, an admin ({User.DisplayName()}) named {to} to approve requests in your place from {start:MMM d, yyyy} to {end:MMM d, yyyy}. You can still decide them yourself, and you can remove the stand-in on your Away page.",
                "/Away", ct);
            await _db.SaveChangesAsync(ct);
            TempData["Flash"] = $"{to} can approve for {awayName} from {start:MMM d} to {end:MMM d}." + (opened > 0 ? $" {opened} waiting approval{(opened == 1 ? "" : "s")} opened to them." : "");
            return RedirectToPage();
        }
        await _db.SaveChangesAsync(ct);
        TempData["Flash"] = $"{to} can approve for you from {start:MMM d} to {end:MMM d}." + (opened > 0 ? $" {opened} approval{(opened == 1 ? "" : "s")} already waiting on you {(opened == 1 ? "has" : "have")} been opened to them." : "");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct)
    {
        var me = User.Email();
        // Queue #89: admins may remove anyone's stand-in (audited); others only their own.
        var delegation = await _db.Delegations.FirstOrDefaultAsync(d => d.Id == id && ((d.FromEmail == me && me != "") || User.IsAdmin()), ct);
        if (delegation is null) return NotFound();
        var email = delegation.FromEmail;
        var mine = email == me;
        if (!mine) _audit.Record(User, "delegation.removed", email, $"{delegation.ToEmail} no longer stands in for {email}.");
        _db.Delegations.Remove(delegation);
        // Approvals the stand-in could act on go back to being this person's alone.
        var pair = $"{delegation.ToEmail}={email}";
        foreach (var task in await _db.ApprovalTasks.Where(t => t.Status == ApprovalStatus.Pending && t.StandIns.Contains(pair)).ToListAsync(ct))
        {
            var kept = task.StandInPairs.Where(p => !(p.StandIn == delegation.ToEmail && p.For == email)).ToList();
            task.StandIns = kept.Count == 0 ? "" : ";" + string.Join(";", kept.Select(p => $"{p.StandIn}={p.For}")) + ";";
            task.RebuildExtra();
        }
        await _db.SaveChangesAsync(ct);
        TempData["Flash"] = mine ? $"{delegation.ToEmail} is no longer your stand-in." : $"{delegation.ToEmail} no longer stands in for {email}.";
        return RedirectToPage();
    }

    private static bool IsEmail(string s) => System.Text.RegularExpressions.Regex.IsMatch(s, @"^[^@\s]+@[^@\s]+\.[^@\s]+$");

    private IActionResult Fail(string message)
    {
        TempData["Flash"] = message;
        TempData["FlashKind"] = "bad";
        return RedirectToPage();
    }
}
