using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core;
using SchoolFlow.Core.Expressions;
using SchoolFlow.Core.Freshservice;
using SchoolFlow.Core.Workflows;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages.Requests;

public class DetailModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly RunService _runs;
    private readonly IFreshserviceClient _freshservice;
    private readonly IConfiguration _config;
    private readonly AccessService _access;
    private readonly AuditService _audit;
    private readonly SchoolCalendar _calendar;
    private readonly IStudentRoster _roster;

    public DetailModel(AppDbContext db, RunService runs, IFreshserviceClient freshservice, IConfiguration config, AccessService access, AuditService audit,
        SchoolCalendar calendar, IStudentRoster roster)
    {
        _calendar = calendar;
        _roster = roster;
        _access = access;
        _audit = audit;
        _db = db;
        _runs = runs;
        _freshservice = freshservice;
        _config = config;
    }

    /// <summary>Every stop on the request's journey, from submission to the end (the train-stop track).</summary>
    public List<JourneyStop> Stops { get; private set; } = new();
    /// <summary>The student roster could not be reached, so students show by number only.</summary>
    public bool RosterProblem { get; private set; }

    public sealed record FileLink(string Name, string Size, string Url);
    public sealed record Answer(string Label, string Value, List<string>? Columns = null, List<List<string>>? Rows = null, List<FileLink>? Files = null, bool Heading = false,
        string? PreviousValue = null, DateTime? SignedAt = null, string? SignatureUrl = null, bool Waiting = false);
    /// <summary>Tasks (fill-in steps) waiting for this person on this request.</summary>
    public List<ApprovalTask> MyWork { get; private set; } = new();
    public string TaskFormJson { get; private set; } = "{}";
    /// <summary>The task's answers so far (when it was sent back to be done again), to prefill it.</summary>
    public string TaskValuesJson { get; private set; } = "{}";
    /// <summary>How those answers read, for the "Was: …" note shown when one is changed.</summary>
    public string TaskPreviousJson { get; private set; } = "{}";
    /// <summary>Where "Send back for changes" on the task goes: an earlier task's name, or null for the requester.</summary>
    public string? TaskReturnsTo { get; private set; }
    /// <summary>Approvals already given on this request (an approver sending it back may ask for them all again).</summary>
    public bool HasEarlierApprovals { get; private set; }
    /// <summary>Waiting steps this person may pass to someone else that are not already shown as theirs.</summary>
    public List<ApprovalTask> OthersWaiting { get; private set; } = new();
    /// <summary>Waiting steps this person may pass to someone else.</summary>
    public HashSet<int> CanForward { get; private set; } = new();
    /// <summary>Link to every file on the request as one .zip, when there are two or more.</summary>
    public string? ZipUrl { get; private set; }

    public WorkflowRun Run { get; private set; } = null!;
    /// <summary>The form's letterhead (shown on the printout).</summary>
    public string? LetterheadUrl { get; protected set; }
    public List<RunEventRow> Events { get; private set; } = new();
    public List<ApprovalTask> MyTasks { get; private set; } = new();
    public List<string> PendingAssignees { get; private set; } = new();
    public List<Answer> Fields { get; private set; } = new();
    public List<RunComment> Comments { get; private set; } = new();
    /// <summary>Approval steps that have been decided, oldest first (for the printable record).</summary>
    public List<ApprovalTask> Decisions { get; private set; } = new();
    /// <summary>The requester may take the request back while it is still waiting for approval or for their own changes.</summary>
    public bool CanWithdraw { get; private set; }
    /// <summary>Queue #90: the requester or a manager may cancel an approved request ("the trip is off"), with a reason.</summary>
    public bool CanCancelApproved { get; private set; }
    /// <summary>Queue #94: the other requests in this one's group that this person may open (others are only counted).</summary>
    public List<WorkflowRun> Group { get; private set; } = new();
    public int GroupHidden { get; private set; }
    /// <summary>Requests in the group with a step waiting on this person.</summary>
    public HashSet<int> GroupWaitingOnMe { get; private set; } = new();
    /// <summary>Queue #94: the requester or a manager may link this request with others, or take it out of its group.</summary>
    public bool CanEditGroup { get; private set; }
    /// <summary>An approver sent it back and this is the requester: they can edit and resubmit.</summary>
    public bool CanRevise { get; private set; }
    /// <summary>What the approver asked to be changed, when the request has been sent back.</summary>
    public ApprovalTask? ReturnedBy { get; private set; }
    /// <summary>Approval step id → the label of the form's signature line that approving it signs (queue #49).</summary>
    public Dictionary<string, string> SignsOnApprove { get; private set; } = new();
    public bool HasSignaturePicture { get; private set; }
    /// <summary>Retry and cancel are for the workflow's owners and admins.</summary>
    public bool CanManage { get; private set; }
    /// <summary>"Email a link" (queue #50): a finished, real request; its requester or someone who manages it.</summary>
    public bool CanShareLink { get; private set; }
    /// <summary>Saving this request's PDF to its network folder gave up (queue #51); admins can try again.</summary>
    public string? PdfProblem { get; private set; }
    public string? TicketUrl { get; private set; }
    /// <summary>The request's memos (queue #58), newest last; replaced ones are left out.</summary>
    public List<RunMemo> Memos { get; private set; } = new();
    public List<MemoView> MemoViews { get; private set; } = new();
    /// <summary>The person looking is the one who sent the request (no private messages for them).</summary>
    public bool IsRequester { get; private set; }
    /// <summary>The draft memo this person's task asks them to check (queue #59), as editable paragraphs.</summary>
    public RunMemo? MemoToReview { get; private set; }
    public string MemoReviewJson { get; private set; } = "[]";
    /// <summary>The answers as loaded, with students' details put back when this person may see them.</summary>
    protected Dictionary<string, object?> LoadedContext { get; private set; } = new();
    /// <summary>Whether this person may see the request's students (always true when it has none).</summary>
    public bool SeesStudents { get; private set; }
    /// <summary>Link to start a new request prefilled from this one, when the form allows it for this person.</summary>
    public string? CopyUrl { get; private set; }

    /// <summary>Loads the run if the current user may see it: the submitter, anyone asked to approve it, builders and admins.</summary>
    protected async Task<bool> LoadAsync(int id)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
        if (run is null) return false;
        await HttpContext.RequestServices.GetRequiredService<DefinitionStore>().FillAsync(_db, run);
        var email = User.Email();
        var tasks = await _db.ApprovalTasks.AsNoTracking().Where(t => t.RunId == id).ToListAsync();
        if (!await _access.CanViewRunAsync(User, run)) return false;
        CanManage = await _access.CanManageRunAsync(User, run);
        CanShareLink = RunStatus.IsFinished(run.Status) && !run.IsTest && (CanManage || run.SubmitterEmail == email);
        if (User.IsAdmin())
            // Any failed PDF (the request's printout or one of its memos), not just the newest one.
            PdfProblem = await _db.PdfExports.AsNoTracking().Where(x => x.RunId == id && x.Status == PdfExportStatus.Failed)
                .OrderByDescending(x => x.Id).Select(x => x.LastError ?? "").FirstOrDefaultAsync();

        Run = run;
        LetterheadUrl = await Letterhead.UrlAsync(_db, run.WorkflowId);
        var pending = tasks.Where(t => t.Status == ApprovalStatus.Pending).ToList();
        // Someone who has already approved an "all must approve" step has nothing left to do.
        var mine = pending.Where(t => (t.CanBeDecidedBy(email) && !t.IsDoneFor(email)) || (User.IsAdmin() && !t.CanBeDecidedBy(email))).ToList();
        MyTasks = mine.Where(t => t.Kind != TaskKinds.Task).ToList();
        MyWork = mine.Where(t => t.Kind == TaskKinds.Task).ToList();
        // Anyone asked can pass their place on; owners and admins can pass any waiting step on.
        foreach (var t in pending.Where(t => CanManage || (t.CanBeDecidedBy(email) && !t.IsDoneFor(email)))) CanForward.Add(t.Id);
        OthersWaiting = pending.Where(t => CanForward.Contains(t.Id) && !mine.Contains(t)).ToList();
        if (await _db.Attachments.AsNoTracking().CountAsync(a => a.RunId == id) >= 2) ZipUrl = $"/files/run/{id}/zip";
        PendingAssignees = pending.SelectMany(t => t.AssigneeList.Where(a => !t.HasApproved(a)).Concat(t.StandInPairs.Select(p => p.StandIn)).Concat(t.EscalatedList)).Distinct().ToList();
        // Queue #71: the requester never sees private messages.
        IsRequester = string.Equals(Run.SubmitterEmail, User.Email(), StringComparison.OrdinalIgnoreCase);
        Comments = await _db.RunComments.AsNoTracking().Where(c => c.RunId == id && (!IsRequester || !c.Private)).OrderBy(c => c.Id).ToListAsync();
        Decisions = tasks.Where(t => t.Status is ApprovalStatus.Approved or ApprovalStatus.Rejected or ApprovalStatus.Returned).OrderBy(t => t.Id).ToList();
        var isSubmitter = email.Length > 0 && run.SubmitterEmail == email;
        CanWithdraw = isSubmitter && run.Status is RunStatus.WaitingApproval or RunStatus.ChangesRequested;
        CanCancelApproved = (isSubmitter || CanManage) && RunService.CanCancelAfterApproval(run.Status);
        CanRevise = isSubmitter && run.Status == RunStatus.ChangesRequested;
        CanEditGroup = (isSubmitter || CanManage) && !run.IsTest;
        if (run.GroupId is int group)
        {
            var others = await _db.Runs.AsNoTracking().Where(r => r.GroupId == group && r.Id != id && !r.IsTest).OrderBy(r => r.Id)
                .Take(RunService.MaxGroupSize).Select(WorkflowRun.ListColumns).ToListAsync();
            foreach (var other in others)
                if (await _access.CanViewRunAsync(User, other)) Group.Add(other);
                else GroupHidden++;
            var ids = Group.Select(r => r.Id).ToList();
            var needle = ";" + email + ";";
            GroupWaitingOnMe = (await _db.ApprovalTasks.AsNoTracking().Where(t => ids.Contains(t.RunId) && t.Status == ApprovalStatus.Pending
                && email != "" && (t.Assignees.Contains(needle) || t.Extra.Contains(needle))).Select(t => t.RunId).ToListAsync()).ToHashSet();
        }
        if (run.Status == RunStatus.ChangesRequested)
            ReturnedBy = tasks.Where(t => t.Status == ApprovalStatus.Returned).OrderByDescending(t => t.Id).FirstOrDefault();
        Events = await _db.RunEvents.AsNoTracking().Where(e => e.RunId == id).OrderBy(e => e.At).ThenBy(e => e.Id).ToListAsync();

        if (run.TicketId is long ticketId && !run.IsTest && _freshservice.IsLive && !string.IsNullOrWhiteSpace(_config["Freshservice:Domain"]))
            TicketUrl = new Uri(FreshserviceClient.BaseAddressFor(_config["Freshservice:Domain"]!), $"a/tickets/{ticketId}").ToString();

        var workflow = await _db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == run.WorkflowId);
        if (workflow is { IsLive: true, TriggerType: TriggerTypes.Form } && run.Status != RunStatus.Cancelled && run.SubmitterEmail.Length > 0 && !run.IsTest)
        {
            // Same rule as the picker on the form: the current published setting decides.
            var mode = Json.ParseDefinition(workflow.PublishedJson!).Form.AllowCopy;
            if (mode == CopyModes.Everyone || (mode == CopyModes.Own && run.SubmitterEmail == email))
                CopyUrl = $"/Start/{workflow.Id}?copy={run.Id}";
        }

        var def = Json.ParseDefinition(run.DefinitionJson);
        var context = Json.ToValues(run.ContextJson);
        HasEarlierApprovals = context.GetValueOrDefault("approvals") is List<object?> { Count: > 0 };
        Memos = await _db.RunMemos.AsNoTracking().Where(m => m.RunId == id && m.Status != RunMemoStatus.Replaced).OrderBy(m => m.Id).ToListAsync();
        if (MyWork.FirstOrDefault() is { } memoWork && def.Flow.Nodes.FirstOrDefault(n => n.Id == memoWork.NodeId) is { Type: NodeTypes.Memo } memoNode)
        {
            // Queue #59: the task is checking the memo's wording.
            MemoToReview = Memos.LastOrDefault(m => m.NodeId == memoNode.Id && m.Status == RunMemoStatus.Draft);
            if (MemoToReview is not null)
            {
                var draft = System.Text.Json.JsonSerializer.Deserialize<FrozenMemo>(MemoToReview.ContentJson, Json.Options) ?? new FrozenMemo();
                MemoReviewJson = Json.Serialize(draft.Paragraphs.Select(SchoolFlow.Core.Workflows.Memos.ToEditText).ToList()).Replace("<", "\\u003c");
            }
        }
        else if (MyWork.FirstOrDefault() is { } work && def.Flow.Nodes.FirstOrDefault(n => n.Id == work.NodeId) is { } workNode)
        {
            TaskFormJson = Json.Serialize(new FormDefinition { Fields = workNode.Fields ?? new List<FieldDef>(), SubmitLabel = "Complete task" }).Replace("<", "\\u003c");
            // Sent back to be done again: start from what was entered last time.
            var again = Values.NewDict();
            var shown = new Dictionary<string, string>();
            foreach (var f in (workNode.Fields ?? new List<FieldDef>()).Where(f => !FieldTypes.IsLayout(f.Type) && f.Type != FieldTypes.Calculated))
            {
                if (!context.TryGetValue(f.Key, out var v) || Values.IsBlank(v)) continue;
                again[f.Key] = v;
                shown[f.Key] = Ui.Display(v, f.Type, f.Format, f.Decimals);
            }
            TaskValuesJson = Json.Serialize(again).Replace("<", "\\u003c");
            TaskPreviousJson = Json.Serialize(shown).Replace("<", "\\u003c");
            TaskReturnsTo = tasks.Where(t => t.Kind == TaskKinds.Task && t.Status == ApprovalStatus.Done && t.NodeId != work.NodeId
                    && def.Flow.Nodes.Any(n => n.Id == t.NodeId && n.Type == NodeTypes.Task))
                .OrderByDescending(t => t.DecidedAt).ThenByDescending(t => t.Id).Select(t => t.Title).FirstOrDefault();
        }

        // Student fields, and anything worked out from them, are hidden from people without student access.
        var studentKeys = SchoolFlow.Core.Forms.StudentData.KeysOf(def);
        // A request keeps only the student number. The details are looked up now, for people who may see
        // this student: anyone asked to act on the request, the requester if they have student access, and
        // otherwise people whose student access covers the student's location or district.
        var seesStudents = studentKeys.Count == 0;
        if (!seesStudents)
        {
            // The PDF saved for the document repository shows the students (owner, Dec 2, 2026, queue #53).
            var actsOnIt = PdfExportPasses.RunOf(User) == run.Id || tasks.Any(t => StudentVisibility.Involves(t, email));
            var filter = await HttpContext.RequestServices.GetRequiredService<StudentScopeService>().FilterForAsync(email, HttpContext.RequestAborted);
            var answers = new StudentAnswers(_roster, _calendar);
            var ids = StudentAnswers.IdsOf(def, context).ToList();
            IReadOnlyDictionary<string, SchoolFlow.Core.StudentInfo> known = new Dictionary<string, SchoolFlow.Core.StudentInfo>();
            try { known = await answers.LookupAsync(ids, HttpContext.RequestAborted); }
            catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException) { RosterProblem = true; HttpContext.Items[PdfExportPasses.RosterProblemItem] = true; }
            seesStudents = StudentVisibility.MaySee(actsOnIt, isSubmitter, filter, ids, known);
            if (seesStudents && !RosterProblem) await answers.RestoreAsync(def, context, known, HttpContext.RequestAborted);
        }
        LoadedContext = context;
        SeesStudents = seesStudents && !RosterProblem;
        // Queue #70: memos are shown on the request page, above the approval, so the approver reads them first.
        MemoViews = Memos.Select(m => MemoView.Build(m, LoadedContext, SeesStudents, RosterProblem)).ToList();
        // How answers read before the latest change ("Edited · was: …").
        var previous = context.GetValueOrDefault("_previous") as Dictionary<string, object?>;
        // The journey: what has happened, where it is now (and whose desk), and what is still to come.
        var nameOf = await Journey.NamesAsync(_db, tasks.SelectMany(t => t.AssigneeList.Concat(t.StandInPairs.Select(p => p.StandIn)).Concat(t.EscalatedList)
            .Append(t.DecidedBy ?? ""))
            // and the people the request names (chain approvers, the requester) for stops still to come
            .Concat(System.Text.RegularExpressions.Regex.Matches(run.ContextJson, @"[A-Za-z0-9._%+\-']+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}").Select(m => m.Value)));
        Stops = Journey.Build(def, run, context, tasks, DateTime.UtcNow, await _calendar.ClosedDaysAsync(), nameOf,
            seesStudents ? new HashSet<string>() : studentKeys);
        string? Was(string key) => previous is not null && previous.TryGetValue(key, out var was) && !studentKeys.Contains(key) ? Values.ToText(was) : null;
        // Signature lines an approval step signs (queue #49): signed when that step was approved.
        var approverLines = SchoolFlow.Core.Workflows.ApproverSignatures.Lines(def);
        // The step waiting now, and what approving it signs (an approval step, or this position of a chain).
        foreach (var node in def.Flow.Nodes.Where(n => n.Id == run.CurrentNodeId))
            if (SchoolFlow.Core.Workflows.ApproverSignatures.LineAt(def, node, SchoolFlow.Core.Workflows.ApproverSignatures.SlotNow(node, context)) is { } signsNow)
                SignsOnApprove[node.Id] = signsNow.Label;
        if (SignsOnApprove.Count > 0) HasSignaturePicture = await Signatures.CurrentAsync(_db, User.Email(), HttpContext.RequestAborted) is not null;
        // Task answers the form shows in a spot of their own (queue #61): not repeated under the task below.
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddAnswers(def.Form.Fields, run.CreatedAt);
        // What was added along the way by completed tasks (the latest time each task was done).
        foreach (var done in tasks.Where(t => t.Kind == TaskKinds.Task && t.Status == ApprovalStatus.Done).GroupBy(t => t.NodeId).Select(g => g.OrderBy(t => t.Id).Last()).OrderBy(t => t.Id))
        {
            if (def.Flow.Nodes.FirstOrDefault(n => n.Id == done.NodeId)?.Fields is not { Count: > 0 } taskFields) continue;
            var heading = Fields.Count;
            AddAnswers(taskFields.Where(f => !placed.Contains(f.Key)), done.DecidedAt ?? run.UpdatedAt);
            // No heading when every answer of the task already has its own spot on the form (nothing left under it).
            if (Fields.Count > heading)
                Fields.Insert(heading, new Answer(done.Title, $"Completed by {done.DecidedBy}{(done.DecidedAt is DateTime at ? " · " + Ui.Local(at).ToString("MMM d, yyyy h:mm tt") : "")}", Heading: true));
        }
        return true;

        void AddAnswers(IEnumerable<FieldDef> answered, DateTime signedAt)
        {
        foreach (var listed in answered.Where(f => !FieldTypes.IsLayout(f.Type) || f.Type == FieldTypes.TaskAnswer))
        {
            var f = listed;
            var fieldSignedAt = signedAt;
            if (listed.Type == FieldTypes.TaskAnswer)
            {
                // The task's answer, shown under this spot's label (queue #61).
                var key = (listed.Source ?? "").Trim();
                var step = def.Flow.Nodes.FirstOrDefault(n => n.Type == NodeTypes.Task && (n.Fields ?? new List<FieldDef>()).Any(x => !FieldTypes.IsLayout(x.Type) && string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)));
                if (step is null) continue;
                var source = step.Fields!.First(x => !FieldTypes.IsLayout(x.Type) && string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                placed.Add(source.Key);
                var stepDone = tasks.Where(t => t.NodeId == step.Id && t.Kind == TaskKinds.Task && t.Status == ApprovalStatus.Done).OrderBy(t => t.Id).LastOrDefault();
                if (Values.IsBlank(context.GetValueOrDefault(source.Key)))
                {
                    if (!RunStatus.IsFinished(run.Status))
                        Fields.Add(new Answer(listed.Label, "Filled in by " + (string.IsNullOrWhiteSpace(step.Label) ? "a later task" : step.Label), Waiting: true));
                    continue;
                }
                f = new FieldDef { Key = source.Key, Label = listed.Label, Type = source.Type, Format = source.Format, Decimals = source.Decimals, Columns = source.Columns };
                fieldSignedAt = stepDone?.DecidedAt ?? signedAt;
            }
            var value = context.GetValueOrDefault(f.Key);
            if (f.Type == FieldTypes.Signature && approverLines.TryGetValue(f.Key, out var signingStep))
            {
                if (Values.IsBlank(value))
                {
                    Fields.Add(new Answer(f.Label, RunStatus.IsFinished(run.Status) ? "Not signed"
                        : $"To be signed by {SchoolFlow.Core.Workflows.ApproverSignatures.Who(signingStep)}", Waiting: true));
                    continue;
                }
                fieldSignedAt = SchoolFlow.Core.Workflows.ApproverSignatures.SignedAt(context, f.Key) ?? tasks.Where(t => t.NodeId == signingStep.Node.Id && t.Status == ApprovalStatus.Approved)
                    .OrderBy(t => t.Id).LastOrDefault()?.DecidedAt ?? signedAt;
            }
            if (Values.IsBlank(value)) continue; // hidden or unanswered (an unticked box is "No", not blank)
            if (!seesStudents && studentKeys.Contains(f.Key))
            {
                Fields.Add(new Answer(f.Label, "Restricted — you do not have access to student information."));
                continue;
            }
            if (f.Type == FieldTypes.Attachments && value is List<object?> uploaded)
            {
                Fields.Add(new Answer(f.Label, "", Files: uploaded.OfType<Dictionary<string, object?>>().Select(file => new FileLink(
                    Values.ToText(file.GetValueOrDefault("name")),
                    AttachmentService.DisplaySize(Values.TryToNumber(file.GetValueOrDefault("size"), out var bytes) ? (long)bytes : 0),
                    "/files/" + Uri.EscapeDataString(Values.ToText(file.GetValueOrDefault("id"))))).ToList(), PreviousValue: Was(f.Key)));
            }
            else if (f.Type == FieldTypes.Table && value is List<object?> rows)
            {
                var columns = f.Columns ?? new List<ColumnDef>();
                Fields.Add(new Answer(f.Label, "", columns.Select(c => c.Label).ToList(),
                    rows.OfType<Dictionary<string, object?>>()
                        .Select(r => columns.Select(c => Ui.Display(r.GetValueOrDefault(c.Key), c.Type, c.Format, c.Decimals)).ToList()).ToList(),
                    PreviousValue: Was(f.Key)));
            }
            else if (f.Type == FieldTypes.Signature)
            {
                Fields.Add(new Answer(f.Label, Values.ToText(value).Trim(), PreviousValue: Was(f.Key), SignedAt: fieldSignedAt,
                    SignatureUrl: Signatures.PictureFor(context, f.Key) is not null ? Signatures.UrlFor(run.Id, f.Key) : null));
            }
            else
            {
                Fields.Add(new Answer(f.Label, Ui.Display(value, f.Type, f.Format, f.Decimals), PreviousValue: Was(f.Key)));
            }
        }
        }
    }

    /// <summary>The live help desk ticket (status and public replies), when the request opened one.</summary>
    public TicketView? Ticket { get; private set; }

    public virtual async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id)) return NotFound();
        // A test request's ticket is pretend (queue #28), so the real help desk is never asked about it.
        if (Run.TicketId is long ticketId && !Run.IsTest)
            Ticket = await TicketView.LoadAsync(_freshservice, HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
                HttpContext.RequestServices.GetRequiredService<TicketStatusNames>(), ticketId, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostCommentAsync(int id, string? body, string? visibility, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        // Queue #71: private unless "public" is chosen; the requester's own messages are always public (RunService).
        Flash(await _runs.CommentAsync(run, User.Email(), User.DisplayName(), body, ct, isPrivate: visibility != "public"), "Message added.");
        return Redirect($"/Requests/Detail/{id}#discussion");
    }

    public async Task<IActionResult> OnPostShareLinkAsync(int id, string? to, string? note, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        if (run.SubmitterEmail != User.Email() && !await _access.CanManageRunAsync(User, run, ct)) return NotFound();
        var domains = HttpContext.RequestServices.GetRequiredService<DomainPolicy>().Domains;
        Flash(await _runs.ShareLinkAsync(id, User.Email(), User.DisplayName(), to, note, domains, ct), "Link sent. They can now open this request.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostWithdrawAsync(int id, CancellationToken ct)
    {
        Flash(await _runs.WithdrawAsync(id, User.Email(), User.DisplayName(), ct), "Request withdrawn.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostReturnTaskAsync(int id, int taskId, string? comment, CancellationToken ct)
    {
        var belongs = await _db.ApprovalTasks.AsNoTracking().AnyAsync(t => t.Id == taskId && t.RunId == id, ct);
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (!belongs || run is null || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        Flash(await _runs.ReturnTaskAsync(taskId, User.Email(), User.DisplayName(), User.IsAdmin(), comment, ct), "Sent back. They have been told what to change.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostForwardAsync(int id, int taskId, string? to, string? note, CancellationToken ct)
    {
        var belongs = await _db.ApprovalTasks.AsNoTracking().AnyAsync(t => t.Id == taskId && t.RunId == id, ct);
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (!belongs || run is null || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        var canManage = await _access.CanManageRunAsync(User, run, ct);
        var domains = HttpContext.RequestServices.GetRequiredService<DomainPolicy>().Domains;
        Flash(await _runs.ForwardAsync(taskId, User.Email(), User.DisplayName(), User.IsAdmin(), canManage, to, note, domains, ct),
            $"Passed on. {(to ?? "").Trim()} has been told.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostDecideAsync(int id, int taskId, string? decision, string? comment, bool restart, CancellationToken ct)
    {
        // The task must belong to this request; RunService checks the assignee.
        var belongs = await _db.ApprovalTasks.AsNoTracking().AnyAsync(t => t.Id == taskId && t.RunId == id, ct);
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (!belongs || run is null || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        var action = decision switch { "approve" => ApprovalAction.Approve, "return" => ApprovalAction.Return, "reject" => ApprovalAction.Reject, _ => (ApprovalAction?)null };
        if (action is null) return BadRequest();
        var result = await _runs.DecideAsync(taskId, User.Email(), User.DisplayName(), User.IsAdmin(), action.Value, comment, ct, restart);
        Flash(result, action switch
        {
            ApprovalAction.Approve => "Approved. The request has moved on.",
            ApprovalAction.Return => "Sent back. The requester has been told what to change.",
            _ => "Rejected. The requester will see your decision.",
        });
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostRetryPdfAsync(int id, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null || !User.IsAdmin() || !await _access.CanViewRunAsync(User, run, ct)) return NotFound();
        var ok = await HttpContext.RequestServices.GetRequiredService<PdfExportService>().RetryAsync(id, ct);
        if (ok) _audit.Record(User, "request.pdf-retried", $"{run.WorkflowName} #{run.Id}", "");
        await _db.SaveChangesAsync(ct);
        Flash(ok ? new SchoolFlow.Web.Services.ActionResult(true) : SchoolFlow.Web.Services.ActionResult.Fail("There is no failed PDF to save again."), "The PDF will be saved again within a minute. The request's history shows how it went.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostRetryAsync(int id, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null || !await _access.CanManageRunAsync(User, run, ct)) return NotFound();
        _audit.Record(User, "request.retried", $"{run.WorkflowName} #{run.Id}", run.Error ?? "");
        await _db.SaveChangesAsync(ct);
        Flash(await _runs.RetryAsync(id, ct), "Retried.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostCancelApprovedAsync(int id, string? reason, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        var email = User.Email();
        if (run is null || !((run.SubmitterEmail == email && email.Length > 0) || await _access.CanManageRunAsync(User, run, ct))) return NotFound();
        Flash(await _runs.CancelAfterApprovalAsync(id, email, User.DisplayName(), reason, ct), "Request cancelled. Everyone who worked on it has been told.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostLinkGroupAsync(int id, string? other, CancellationToken ct)
    {
        if (await RunICanChangeAsync(id, ct) is null) return NotFound();
        if (!int.TryParse((other ?? "").Trim().TrimStart('#'), out var otherId) || otherId <= 0)
        {
            Flash(Services.ActionResult.Fail("Enter the other request's number, for example 412."), "");
            return RedirectToPage(new { id });
        }
        Flash(await _runs.LinkGroupAsync(id, otherId, User.DisplayName(), ct), $"Linked with #{otherId}.");
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostUnlinkGroupAsync(int id, CancellationToken ct)
    {
        if (await RunICanChangeAsync(id, ct) is null) return NotFound();
        Flash(await _runs.UnlinkGroupAsync(id, User.DisplayName(), ct), "Taken out of the group.");
        return RedirectToPage(new { id });
    }

    /// <summary>Queue #94: the request, if this person is its requester or manages it (else null → 404).</summary>
    private async Task<WorkflowRun?> RunICanChangeAsync(int id, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        var email = User.Email();
        if (run is null || run.IsTest) return null;
        return (run.SubmitterEmail == email && email.Length > 0) || await _access.CanManageRunAsync(User, run, ct) ? run : null;
    }

    public async Task<IActionResult> OnPostCancelAsync(int id, CancellationToken ct)
    {
        var run = await _db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null || !await _access.CanManageRunAsync(User, run, ct)) return NotFound();
        var result = await _runs.CancelAsync(id, User.DisplayName(), ct);
        if (result.Ok)
        {
            _audit.Record(User, "request.cancelled", $"{run.WorkflowName} #{run.Id}", $"Submitted by {run.SubmitterName}.");
            await _db.SaveChangesAsync(ct);
        }
        Flash(result, "Request cancelled.");
        return RedirectToPage(new { id });
    }

    private void Flash(Services.ActionResult result, string success)
    {
        TempData["Flash"] = result.Ok ? success : result.Error;
        TempData["FlashKind"] = result.Ok ? "ok" : "bad";
    }
}
