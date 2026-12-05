using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SchoolFlow.Core.Workflows;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages;

public class ApprovalsModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly SchoolCalendar _calendar;
    private readonly RunService _runs;
    public ApprovalsModel(AppDbContext db, SchoolCalendar calendar, RunService runs)
    {
        _db = db;
        _calendar = calendar;
        _runs = runs;
    }

    /// <summary>How many approvals are waiting (tasks are not counted: they need someone to fill them in).</summary>
    public int ApprovalCount => Pending.Count(p => p.Task.Kind != TaskKinds.Task);

    /// <summary>
    /// Queue #30: approve several at once from the inbox, with one optional note. Each is decided exactly as
    /// if approved on its own request page (and recorded there). Tasks are never included; anything that
    /// cannot be approved any more is skipped and the reason given.
    /// </summary>
    public async Task<IActionResult> OnPostApproveSelectedAsync(int[]? taskIds, string? comment, CancellationToken ct)
    {
        var ids = (taskIds ?? Array.Empty<int>()).Distinct().Take(100).ToList();
        if (ids.Count == 0)
        {
            TempData["Flash"] = "Tick the approvals you want to approve first.";
            TempData["FlashKind"] = "bad";
            return RedirectToPage();
        }
        var email = User.Email();
        // Only the person's own waiting items are named in the reply; anything else is counted, never described,
        // so posting other numbers reveals nothing (security review, Nov 30, 2026).
        var mine = (await _db.ApprovalTasks.AsNoTracking().Where(t => ids.Contains(t.Id) && t.Status == ApprovalStatus.Pending).ToListAsync(ct))
            .Where(t => t.CanBeDecidedBy(email)).ToDictionary(t => t.Id);
        var approved = 0;
        var skipped = new List<string>();
        var notMine = 0;
        foreach (var id in ids)
        {
            if (!mine.TryGetValue(id, out var t)) { notMine++; continue; }
            if (t.Kind == TaskKinds.Task) { skipped.Add($"#{t.RunId} “{t.Title}” is a task to complete on its request page"); continue; }
            // Never as an administrator's override: only what is the person's own (or theirs to stand in for) to approve.
            var result = await _runs.DecideAsync(id, email, User.DisplayName(), isAdmin: false, ApprovalAction.Approve, comment, ct);
            if (result.Ok) approved++;
            else skipped.Add($"#{t.RunId} “{t.Title}”: {result.Error}");
        }
        if (notMine > 0) skipped.Add($"{notMine} that {(notMine == 1 ? "is" : "are")} no longer waiting for you");
        TempData["Flash"] = (approved > 0 ? $"Approved {approved} request{(approved == 1 ? "" : "s")}." : "Nothing was approved.")
            + (skipped.Count > 0 ? " Not approved: " + string.Join("; ", skipped) + "." : "");
        TempData["FlashKind"] = skipped.Count > 0 ? "bad" : "ok";
        return RedirectToPage();
    }

    /// <summary>Per request: the stop, who it is waiting on (others too, on "all must approve" steps) and for how long.</summary>
    public Dictionary<int, CurrentStop> Stops { get; private set; } = new();

    public List<(ApprovalTask Task, WorkflowRun Run)> Pending { get; private set; } = new();
    public List<ApprovalTask> Decided { get; private set; } = new();
    /// <summary>
    /// Queue #33 (owner, Nov 30, 2026): "Your recent decisions" shows the last 30 days unless ?older=true.
    /// Anything still waiting on the person always shows, however old (owner's choice).
    /// </summary>
    [BindProperty(SupportsGet = true)] public bool Older { get; set; }
    public const int RecentDays = 30;

    public async Task OnGetAsync()
    {
        var email = User.Email();
        if (email.Length == 0) return;
        var needle = ";" + email + ";";
        var tasks = await _db.ApprovalTasks.AsNoTracking()
            .Where(t => t.Status == ApprovalStatus.Pending && (t.Assignees.Contains(needle) || t.Extra.Contains(needle)) && !t.ApprovedBy.Contains(needle)).OrderBy(t => t.CreatedAt).ToListAsync();
        var runIds = tasks.Select(t => t.RunId).ToList();
        var runs = await _db.Runs.AsNoTracking().Where(r => runIds.Contains(r.Id)).Select(WorkflowRun.ListColumns).ToDictionaryAsync(r => r.Id);
        Pending = tasks.Where(t => runs.ContainsKey(t.RunId)).Select(t => (t, runs[t.RunId])).ToList();
        // Queue #94: requests in the same group sit together, where the group's oldest waiting item is.
        var firstAt = new Dictionary<int, int>();
        for (var i = 0; i < Pending.Count; i++)
            if (Pending[i].Run.GroupId is int g) firstAt.TryAdd(g, i);
        Pending = Pending.Select((p, i) => (p, Key: p.Run.GroupId is int g ? firstAt[g] : i, i)).OrderBy(x => x.Key).ThenBy(x => x.i).Select(x => x.p).ToList();
        Stops = await Journey.CurrentStopsAsync(_db, _calendar, runs.Values.ToList());
        var since = DateTime.UtcNow.AddDays(-RecentDays);
        Decided = await _db.ApprovalTasks.AsNoTracking().Where(t => t.DecidedBy == email && (Older || t.DecidedAt >= since))
            .OrderByDescending(t => t.DecidedAt).Take(Older ? 200 : 50).ToListAsync();
    }
}
