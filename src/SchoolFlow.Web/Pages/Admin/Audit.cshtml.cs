using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Web.Data;

namespace SchoolFlow.Web.Pages.Admin;

public class AuditModel : PageModel
{
    private const int PageSize = 50;
    private readonly AppDbContext _db;
    public AuditModel(AppDbContext db) => _db = db;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true, Name = "p")] public int PageNumber { get; set; } = 1;
    public List<AuditEntry> Entries { get; private set; } = new();
    public bool HasMore { get; private set; }

    public string PageUrl(int page) => $"/Admin/Audit?p={page}{(string.IsNullOrEmpty(Q) ? "" : "&q=" + Uri.EscapeDataString(Q))}";

    /// <summary>Plain-language name for an action code.</summary>
    public static string Describe(string action) => action switch
    {
        "role.changed" => "Role changed",
        "group.registered" => "Group registered",
        "group.changed" => "Group changed",
        "group.removed" => "Group removed",
        "workflow.created" => "Workflow created",
        "workflow.published" => "Workflow published",
        "workflow.deleted" => "Workflow deleted",
        "students.access-granted" => "Student access given",
        "students.access-removed" => "Student access removed",
        "students.access-scope" => "Student access changed",
        "students.imported" => "Student roster imported",
        "team.added" => "Team added",
        "team.changed" => "Team members changed",
        "team.removed" => "Team removed",
        "task.override-completed" => "Task completed on someone's behalf",
        "rate.changed" => "Rate changed",
        "rate.added" => "Rate added",
        "rate.removed" => "Rate removed",
        "retention.purged" => "Old requests deleted (retention)",
        "workflow.restored" => "Earlier version restored",
        "workflow.imported" => "Workflow imported",
        "workflow.switched-on" => "Workflow switched on",
        "workflow.switched-off" => "Workflow switched off",
        "workflow.owners" => "Workflow owners changed",
        "workflow.audience" => "Who can submit changed",
        "department.created" => "Department added",
        "department.approvers" => "Final approvers changed",
        "request.cancelled" => "Request cancelled",
        "request.retried" => "Request retried",
        "approval.override-approved" => "Approved on someone's behalf",
        "approval.override-rejected" => "Rejected on someone's behalf",
        "approval.override-returned" => "Sent back on someone's behalf",
        "calendar.closed" => "Closed days added",
        "calendar.reopened" => "Closed days removed",
        "requests.exported" => "Requests exported",
        // Queue #81: codes added since the list was first written.
        "category.added" => "Category added",
        "category.renamed" => "Category renamed",
        "category.removed" => "Category removed",
        "chain.updated" => "Shared approval chain changed",
        "chain.deleted" => "Shared approval chain deleted",
        "chain.shared" => "Approval chain made a shared template",
        "department.district" => "Department district changed",
        "letterhead.added" => "Letterhead added",
        "letterhead.renamed" => "Letterhead renamed",
        "letterhead.replaced" => "Letterhead picture replaced",
        "letterhead.removed" => "Letterhead removed",
        "workflow.letterhead" => "Form letterhead changed",
        "rate.foreign_uploaded" => "International per diem rates uploaded",
        "rate.foreign_fetched" => "International per diem rates updated",
        "request.link-emailed" => "Request link emailed",
        "request.pdf-retried" => "PDF save retried",
        "retention.tests" => "Old test requests deleted",
        "settings.changed" => "Settings changed",
        "signature.set" => "Signature picture added",
        "signature.removed" => "Signature picture removed",
        "site.live" => "Site went live",
        "task.override-returned" => "Task sent back on someone's behalf",
        "task.forwarded" => "Task passed to someone else",
        "approval.forwarded" => "Approval passed to someone else",
        "request.cancelled-after-approval" => "Request cancelled after approval",
        "person.replaced" => "Person replaced (left or changed role)",
        "delegation.added" => "Stand-in set for someone else",
        "delegation.removed" => "Someone else's stand-in removed",
        "viewas.started" => "View As started",
        "viewas.stopped" => "View As stopped",
        _ => action,
    };

    public async Task OnGetAsync()
    {
        if (PageNumber < 1) PageNumber = 1;
        var query = _db.AuditEntries.AsNoTracking().AsQueryable();
        var q = (Q ?? "").Trim();
        if (q.Length > 100) q = q[..100];
        if (q.Length > 0)
            query = query.Where(e => e.ActorEmail.Contains(q) || e.ActorName.Contains(q) || e.Target.Contains(q) || e.Action.Contains(q) || e.Detail.Contains(q));
        var rows = await query.OrderByDescending(e => e.Id).Skip((PageNumber - 1) * PageSize).Take(PageSize + 1).ToListAsync();
        HasMore = rows.Count > PageSize;
        Entries = rows.Take(PageSize).ToList();
    }
}
