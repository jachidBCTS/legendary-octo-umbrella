using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core;
using SchoolFlow.Core.Expressions;
using SchoolFlow.Core.Forms;
using SchoolFlow.Core.Freshservice;
using SchoolFlow.Core.Workflows;
using SchoolFlow.Web.Data;

namespace SchoolFlow.Web.Services;

public sealed record ActionResult(bool Ok, string? Error = null, int? RunId = null)
{
    public static ActionResult Fail(string error) => new(false, error);
}

/// <summary>Starts, resumes and persists workflow runs. All state changes to runs go through here.</summary>
public sealed class RunService
{
    private readonly AppDbContext _db;
    private readonly IFreshserviceClient _freshservice;
    private readonly SchoolCalendar _calendar;
    private WorkflowEngine? _engine;
    private readonly NotificationService _notifications;
    private readonly ILogger<RunService> _log;

    private readonly AttachmentService _attachments;

    public RunService(AppDbContext db, IFreshserviceClient freshservice, NotificationService notifications, AttachmentService attachments,
        SchoolCalendar calendar, ILogger<RunService> log, DomainPolicy? domains = null, PerDiemService? perDiem = null,
        IStudentRoster? roster = null, StudentScopeService? scope = null, DefinitionStore? definitions = null, StaffLookup? staff = null)
    {
        _staff = staff;
        _defs = definitions ?? new DefinitionStore();
        _scope = scope;
        _roster = roster;
        _perDiem = perDiem;
        _domains = domains?.Domains;
        _calendar = calendar;
        _db = db;
        _freshservice = freshservice;
        _notifications = notifications;
        _attachments = attachments;
        _log = log;
    }

    private readonly PerDiemService? _perDiem;
    private readonly StaffLookup? _staff;
    private readonly IStudentRoster? _roster;

    /// <summary>The staff list entries a form's staff fields name (null when there is no staff lookup, as in some tests).</summary>
    private async Task<StaffDirectory?> StaffForAsync(IEnumerable<FieldDef> fields, IDictionary<string, object?> input, CancellationToken ct, params string?[] also) =>
        _staff is null ? null : await _staff.ForAsync(fields, input, ct, also);
    private readonly StudentScopeService? _scope;
    private readonly DefinitionStore _defs;

    /// <summary>District email domains approvers chosen on a form must use; null or empty for any.</summary>
    private readonly IReadOnlyList<string>? _domains;

    /// <summary>
    /// The engine, built once per request with the school calendar as it is now. Test requests (queue #28)
    /// get their own engine whose Freshservice is the simulator, so a test never touches the help desk.
    /// </summary>
    private async Task<WorkflowEngine> EngineAsync(WorkflowRun run, CancellationToken ct) => run.IsTest
        ? _testEngine ??= await BuildEngineAsync(new SimulatedFreshserviceClient(), ct)
        : _engine ??= await BuildEngineAsync(_freshservice, ct);

    private WorkflowEngine? _testEngine;

    private async Task<WorkflowEngine> BuildEngineAsync(IFreshserviceClient freshservice, CancellationToken ct)
    {
        var site = await SiteSettings.LoadAsync(_db, ct);
        return new(freshservice, directory: new ApprovalDirectory(_db), files: _attachments,
            closedDays: await _calendar.ClosedDaysAsync(ct))
        {
            Teams = await TeamsAsync(ct), AllowedDomains = _domains,
            RemindDaysWhenBlank = site.RemindDays, EscalateDaysWhenBlank = site.EscalateDays,
        };
    }

    /// <summary>
    /// The form's "When a request is finished, also email" list (queue #50): a link to the request, which they
    /// may then open. A team that cannot be found is noted on the timeline; it never stops the request.
    /// </summary>
    private async Task NotifyWhenDoneAsync(WorkflowRun run, string link, CancellationToken ct)
    {
        var list = Json.ParseDefinition(run.DefinitionJson).Form.NotifyWhenDone;
        if (string.IsNullOrWhiteSpace(list)) return;
        List<string> people;
        try { people = (await EngineAsync(run, ct)).ResolvePeople(list, "When finished, also email"); }
        catch (ExpressionException ex)
        {
            _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow.AddTicks(1000), Kind = "warning", Message = ex.Message + " Nobody else was emailed." });
            return;
        }
        people = people.Where(p => !string.Equals(p, run.SubmitterEmail, StringComparison.OrdinalIgnoreCase)).Take(50).ToList();
        if (people.Count == 0) return;
        if (!run.IsTest) run.ShareWith(people);
        _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow.AddTicks(1000), Kind = "info", Message = $"Emailed a link to {string.Join(", ", people)} (form setting “When a request is finished”)." });
        await NotifyAsync(run, people, $"Complete: {run.Label}", $"{run.Label} is complete. Open it to see the details, print it or save it as a PDF.", link, ct,
            card: Card(run, "Complete", EmailTones.Green, $"{run.Label} is complete",
                "Every step of this request is done. Open it to see the details, or use **Print** to print it or save it as a PDF.", "View request",
                $"You got this because the form “{run.WorkflowName}” is set to tell you when its requests are finished."));
    }

    /// <summary>
    /// Every notification about a request goes through here. On a test request (queue #28) it goes to the
    /// tester alone, marked [Test], and says who it would really have gone to.
    /// </summary>
    private Task NotifyAsync(WorkflowRun run, IEnumerable<string> emails, string title, string body, string link, CancellationToken ct, bool urgent = false,
        EmailCard? card = null)
    {
        if (!run.IsTest) return _notifications.NotifyAsync(emails, title, body, link, ct, urgent, card);
        var others = emails.Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Contains('@') && e != run.SubmitterEmail.ToLowerInvariant()).Distinct().ToList();
        var note = others.Count == 0 ? "" : $"\n\n(Test request: this would have gone to {string.Join(", ", others)}.)";
        if (card is not null)
            card = card with
            {
                Tag = "Test · " + card.Tag,
                Rows = card.Rows.Append(new EmailRow("Test request", others.Count == 0 ? "Sent to you only" : "Would have gone to " + string.Join(", ", others))).ToList(),
                Why = "You got this because you sent a test request: every email it makes comes to you instead.",
            };
        return _notifications.NotifyAsync(new[] { run.SubmitterEmail }, "[Test] " + title, body + note, link, ct, urgent, card);
    }

    /// <summary>
    /// The usual email for a request (queue #35): tag, headline, the request's details (which request, who sent
    /// it, when) and any extra rows and notes.
    /// </summary>
    public static EmailCard Card(WorkflowRun run, string tag, string tone, string headline, string intro, string button, string why,
        IEnumerable<EmailRow>? rows = null, IEnumerable<EmailNote>? notes = null)
    {
        var from = string.IsNullOrWhiteSpace(run.SubmitterName) ? run.SubmitterEmail : run.SubmitterName;
        if (run.DepartmentName.Length > 0) from += " · " + run.DepartmentName;
        var all = new List<EmailRow> { new("Request", run.Label), new("From", from) };
        if (run.CreatedAt != default) all.Add(new("Sent", Ui.Local(run.CreatedAt).ToString("ddd, MMM d 'at' h:mm tt")));
        if (rows is not null) all.AddRange(rows);
        var preview = System.Text.RegularExpressions.Regex.Replace(intro, @"\*\*", "");
        return new EmailCard
        {
            Tag = tag, Tone = tone, Headline = headline, Intro = intro, Button = button, Why = why, Rows = all,
            Notes = notes?.Where(n => !string.IsNullOrWhiteSpace(n.Text)).ToList() ?? new(),
            Preview = preview.Length > 140 ? preview[..140] + "…" : preview,
        };
    }

    public static string StepText(string title, string position) =>
        title + (position.Length > 0 ? $" ({position.ToLowerInvariant()})" : "");

    private const string Raced = "Someone else acted on this request at the same moment. Refresh to see the latest.";

    private const string WhySubmitter = "You got this because you sent this request.";

    /// <summary>Every team by name, for steps that name a team as [Team name].</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> TeamsAsync(CancellationToken ct) =>
        (await _db.Teams.AsNoTracking().ToListAsync(ct))
        .ToDictionary(t => t.Name, t => (IReadOnlyList<string>)t.MemberList.ToList(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Active departments (id → name), the list a Department field accepts.</summary>
    public Task<Dictionary<long, string>> ActiveDepartmentsAsync(CancellationToken ct) => _calendar.ActiveDepartmentsAsync(ct);

    public static Dictionary<string, object?> SubmitterRecord(string email, string name)
    {
        var record = Values.NewDict();
        record["email"] = email;
        record["name"] = name;
        return record;
    }

    /// <summary>Active locations (id → name), the list a Location field accepts.</summary>
    public Task<Dictionary<long, string>> ActiveLocationsAsync(CancellationToken ct) => _calendar.ActiveLocationsAsync(ct);

    // ---- starting --------------------------------------------------------------------

    /// <summary>Validates the submitted form against the published definition and, if valid, starts a run.</summary>
    /// <param name="test">A test request (queue #28): runs the workflow's draft; see <see cref="WorkflowRun.IsTest"/>.</param>
    public async Task<(FormResult Form, int? RunId)> SubmitFormAsync(Workflow workflow, Dictionary<string, object?> input,
        string email, string name, CancellationToken ct, bool test = false)
    {
        // The approvers' signature lines are read-only for the requester (queue #49).
        var def = ApproverSignatures.LockForRequester(Json.ParseDefinition((test ? workflow.DraftJson : workflow.PublishedJson) ?? "{}"));
        var ambient = Values.NewDict();
        ambient["submitter"] = SubmitterRecord(email, name);
        ambient["rates"] = await _calendar.RatesAsync(ct);
        var form = FormEvaluator.Evaluate(def.Form, input, ambient, departments: await ActiveDepartmentsAsync(ct),
            locations: await ActiveLocationsAsync(ct),
            attachments: await _attachments.PendingForAsync(email, workflow.Id, ct),
            closedDays: await _calendar.ClosedDaysAsync(ct),
            students: await new AccessService(_db, _roster).StudentsForAsync(def.Form, input, email, ct, _scope), allowedDomains: _domains,
            perDiem: _perDiem is null ? null : await _perDiem.DirectoryForAsync(def.Form, input, ct),
            staff: await StaffForAsync(def.Form.Fields, input, ct, email), places: await _calendar.PlacesAsync(ct));
        DistrictAddresses.Check(def, form, _domains);
        if (!form.IsValid) return (form, null);

        var context = Values.NewDict();
        foreach (var kv in form.Values) context[kv.Key] = kv.Value;
        context["submitter"] = SubmitterRecord(email, name);
        // "Sign" with an uploaded signature picture: the server attaches the signer's own picture.
        await Signatures.MarkUsedAsync(_db, Signatures.Stamp(context, def.Form.Fields, form.Values, null, name,
            await Signatures.CurrentAsync(_db, email, ct)), ct);

        var run = NewRun(workflow, email, name, test);
        run.Title = WorkflowRun.CleanTitle(input.GetValueOrDefault(WorkflowRun.TitleKey));
        // The first Department field on the form categorises the request.
        var departmentField = def.Form.Fields.FirstOrDefault(f => f.Type == FieldTypes.Department && form.Values.GetValueOrDefault(f.Key) is Dictionary<string, object?>);
        if (departmentField is not null && form.Values[departmentField.Key] is Dictionary<string, object?> department
            && Values.TryToNumber(department.GetValueOrDefault("id"), out var departmentId))
        {
            // A test request is filed under no department, so department approvers never see it in their lists.
            if (!test) run.DepartmentId = (long)departmentId;
            run.DepartmentName = Values.ToText(department.GetValueOrDefault("name"));
        }
        // Every uploaded file on the form, as one list flow steps can use (e.g. to attach them to a ticket).
        var files = CollectFiles(def.Form, form.Values);
        context["attachments"] = files;

        // The files now belong to this request: claim them before any step runs, so they can never be
        // deleted or attached to a second request while this one is in progress.
        var fileIds = files.OfType<Dictionary<string, object?>>().Select(f => Values.ToText(f.GetValueOrDefault("id"))).ToList();
        var warning = PerDiemService.WarningFor(def.Form, form.Values);
        var id = await StartAsync(run, def, context, ct, warning: warning, beforeFirstStep: async runId =>
        {
            if (fileIds.Count == 0) return;
            var claimed = await _db.Attachments.Where(a => fileIds.Contains(a.PublicId) && a.OwnerEmail == email && a.RunId == null).ToListAsync(ct);
            foreach (var attachment in claimed) attachment.RunId = runId;
            await _db.SaveChangesAsync(ct);
        });
        return (form, id);
    }

    private static WorkflowRun NewRun(Workflow workflow, string email, string name, bool test = false) => new()
    {
        WorkflowId = workflow.Id,
        WorkflowName = workflow.Name,
        WorkflowVersion = workflow.PublishedVersion,
        DefinitionJson = (test ? workflow.DraftJson : workflow.PublishedJson) ?? "{}",
        IsTest = test,
        SubmitterEmail = email,
        SubmitterName = name,
        Status = RunStatus.Running,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private async Task<int> StartAsync(WorkflowRun run, WorkflowDefinition def, Dictionary<string, object?> context, CancellationToken ct,
        Func<int, Task>? beforeFirstStep = null, string? warning = null)
    {
        // Save first so the run has an ID that formulas (run.id) and the timeline can use. The definition is
        // stored once and shared by every run on this version.
        run.DefinitionId ??= await _defs.IdForAsync(_db, run.DefinitionJson, ct);
        run.ContextJson = Stored(run, context);
        _db.Runs.Add(run);
        await _db.SaveChangesAsync(ct);

        var runInfo = Values.NewDict();
        runInfo["id"] = (decimal)run.Id;
        runInfo["workflow"] = run.WorkflowName;
        runInfo["title"] = run.Title;
        context["run"] = runInfo;

        if (beforeFirstStep is not null) await beforeFirstStep(run.Id);

        var state = new RunState { Context = context, PrivateKeys = StudentData.KeysOf(def) };
        state.NewEvents.Add(new RunEvent(DateTime.Now, null, "info",
            string.IsNullOrEmpty(run.SubmitterEmail) ? "Started by a Freshservice ticket event." : $"Submitted by {run.SubmitterName}."));
        if (run.IsTest)
            state.NewEvents.Add(new RunEvent(DateTime.Now, null, "info",
                "Test request, using the workflow's draft. Every approval, task and notification comes to you instead; help desk steps are pretend. It is deleted automatically after 7 days."));
        if (warning is not null) state.NewEvents.Add(new RunEvent(DateTime.Now, null, "warning", warning));
        await (await EngineAsync(run, ct)).StartAsync(def.Flow, state, ct);
        await SaveAsync(run, state, ct);
        return run.Id;
    }

    // ---- approvals -------------------------------------------------------------------

    public Task<ActionResult> DecideAsync(int taskId, string email, string name, bool isAdmin, bool approved, string? comment, CancellationToken ct) =>
        DecideAsync(taskId, email, name, isAdmin, approved ? ApprovalAction.Approve : ApprovalAction.Reject, comment, ct);

    // ---- task steps ------------------------------------------------------------------------

    /// <summary>The pending task, its request and its fields, if this person may work on it.</summary>
    private async Task<(ApprovalTask Task, WorkflowRun Run, NodeDef Node, bool OnBehalf)?> OpenTaskAsync(int taskId, string email, bool isAdmin, CancellationToken ct)
    {
        var task = await _db.ApprovalTasks.FirstOrDefaultAsync(t => t.Id == taskId && t.Kind == TaskKinds.Task, ct);
        if (task is null || task.Status != ApprovalStatus.Pending) return null;
        if (!task.CanBeDecidedBy(email) && !isAdmin) return null;
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == task.RunId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null || run.Status != RunStatus.WaitingTask || run.CurrentNodeId != task.NodeId) return null;
        if (run.IsTest && run.SubmitterEmail != email) return null; // only the person testing works on a test request
        var node = Json.ParseDefinition(run.DefinitionJson).Flow.Nodes.FirstOrDefault(n => n.Id == task.NodeId && n.Type is NodeTypes.Task or NodeTypes.Memo);
        return node is null ? null : (task, run, node, !task.CanBeDecidedBy(email));
    }

    private static FormDefinition TaskForm(NodeDef node) => new() { Fields = node.Fields ?? new List<FieldDef>(), SubmitLabel = "Complete task" };

    private async Task<FormResult> EvaluateTaskAsync(WorkflowRun run, NodeDef node, IDictionary<string, object?> input, string email, bool applyDefaults, CancellationToken ct)
    {
        // Formulas in the task's fields can use everything already on the request (the form's answers,
        // earlier steps), so "required when total >= 150" works here too.
        var ambient = Json.ToValues(run.ContextJson);
        await Students.RestoreAsync(Json.ParseDefinition(run.DefinitionJson), ambient, ct);
        ambient["rates"] = await _calendar.RatesAsync(ct);
        // Files already on the request stay usable whoever uploaded them: a task done again by a stand-in
        // or an admin must be able to keep the receipts the first person attached.
        var usable = await _attachments.UsableForRunAsync(email, run, ct);
        foreach (var a in await _db.Attachments.AsNoTracking().Where(a => a.RunId == run.Id)
                     .Select(a => new { a.PublicId, a.FileName, a.Size }).ToListAsync(ct))
            usable.TryAdd(a.PublicId, new AttachmentInfo(a.PublicId, a.FileName, a.Size));
        var result = FormEvaluator.Evaluate(TaskForm(node), input, ambient, applyDefaults: applyDefaults,
            attachments: usable, closedDays: await _calendar.ClosedDaysAsync(ct),
            staff: await StaffForAsync(TaskForm(node).Fields, input, ct, email, run.SubmitterEmail), places: await _calendar.PlacesAsync(ct),
            locked: ambient);   // a task done again keeps its read-only answers
        DistrictAddresses.Check(Json.ParseDefinition(run.DefinitionJson), result, _domains);
        return result;
    }

    public async Task<FormResult?> EvaluateTaskAsync(int taskId, IDictionary<string, object?> input, string email, bool isAdmin, bool applyDefaults, CancellationToken ct) =>
        await OpenTaskAsync(taskId, email, isAdmin, ct) is { } open ? await EvaluateTaskAsync(open.Run, open.Node, input, email, applyDefaults, ct) : null;

    /// <summary>The request a pending task belongs to, if this person may upload a file to it.</summary>
    public async Task<(WorkflowRun Run, FormDefinition Form)?> TaskUploadTargetAsync(int taskId, string email, bool isAdmin, CancellationToken ct) =>
        await OpenTaskAsync(taskId, email, isAdmin, ct) is { } open ? (open.Run, TaskForm(open.Node)) : null;

    /// <summary>Completes a task: checks its fields, adds the answers (and any files) to the request, and moves on.</summary>
    public async Task<(FormResult? Form, ActionResult Result)> CompleteTaskAsync(int taskId, IDictionary<string, object?> input, string email, string name, bool isAdmin, CancellationToken ct)
    {
        if (await OpenTaskAsync(taskId, email, isAdmin, ct) is not { } open)
            return (null, ActionResult.Fail("This task is no longer waiting for you. Refresh to see the latest."));
        var (task, run, node, onBehalf) = open;
        var form = await EvaluateTaskAsync(run, node, input, email, applyDefaults: false, ct);
        if (!form.IsValid) return (form, ActionResult.Fail("Please fix the highlighted fields."));
        // Checking a memo's wording (queue #59): the reviewer's paragraphs replace the draft's, and it becomes final.
        RunMemo? reviewed = null;
        if (node.Type == NodeTypes.Memo)
        {
            reviewed = await _db.RunMemos.Where(m => m.RunId == run.Id && m.NodeId == node.Id && m.Status == RunMemoStatus.Draft)
                .OrderByDescending(m => m.Id).FirstOrDefaultAsync(ct);
            if (reviewed is null) return (null, ActionResult.Fail("The memo to check was not found. Refresh to see the latest."));
            var content = System.Text.Json.JsonSerializer.Deserialize<FrozenMemo>(reviewed.ContentJson, Json.Options) ?? new FrozenMemo();
            var edited = (input.TryGetValue("_memo", out var raw) ? raw as List<object?> : null)?.Select(Values.ToText).ToList();
            if (edited is null) return (form, ActionResult.Fail("The memo's paragraphs were not sent. Refresh and try again."));
            if (Memos.ApplyEdits(content, edited) is { } problem) return (form, ActionResult.Fail(problem));
            content.Draft = false;
            reviewed.ContentJson = Json.Serialize(content);
            reviewed.Status = RunMemoStatus.Final;
            reviewed.ReviewedBy = email;
            reviewed.ReviewedAt = DateTime.UtcNow;
        }

        var who = string.IsNullOrWhiteSpace(name) ? email : $"{name} ({email})";
        if (task.StandsInFor(email) is { } original) who += $", standing in for {original}";
        else if (task.IsEscalatedTo(email)) who += ", after the step was escalated";
        else if (onBehalf)
        {
            who += ", an admin acting on behalf of " + string.Join(", ", task.AssigneeList);
            _db.AuditEntries.Add(new AuditEntry
            {
                At = DateTime.UtcNow, ActorEmail = email, ActorName = name, Action = "task.override-completed",
                Target = $"{run.WorkflowName} #{run.Id}", Detail = $"Task “{task.Title}”, on behalf of {string.Join(", ", task.AssigneeList)}.",
            });
        }
        task.Status = ApprovalStatus.Done;
        task.DecidedBy = email;
        task.DecidedAt = DateTime.UtcNow;

        var def = Json.ParseDefinition(run.DefinitionJson);
        var state = await LoadAsync(run, ct);
        // A task done before (and sent back since) shows what changed, like a resubmitted form.
        var doneBefore = await _db.ApprovalTasks.AnyAsync(t => t.RunId == run.Id && t.NodeId == node.Id && t.Id != task.Id && t.Kind == TaskKinds.Task
            && t.Status == ApprovalStatus.Done, ct);
        if (doneBefore)
        {
            var fields = node.Fields ?? new List<FieldDef>();
            var (adjusted, previous) = Changes(fields, state.Context, form.Values, StudentData.KeysOf(def));
            RememberPrevious(state.Context, fields, previous);
            if (adjusted.Count > 0)
                state.NewEvents.Add(new RunEvent(DateTime.Now, node.Id, "info", $"{task.Title}: answers updated{Adjusted(adjusted)}."));
        }
        // The request's files, worked out again from the form and every task (with this task's new
        // answers), so a task done twice never lists a file twice. New uploads now belong to the request.
        var answers = new Dictionary<string, object?>(state.Context, StringComparer.OrdinalIgnoreCase);
        foreach (var field in (node.Fields ?? new List<FieldDef>()).Where(f => !FieldTypes.IsLayout(f.Type) && !string.IsNullOrWhiteSpace(f.Key)))
            answers[field.Key] = form.Values.TryGetValue(field.Key, out var v) ? v : null;
        var files = AllFiles(def, answers);
        state.Context["attachments"] = files;
        var fileIds = files.OfType<Dictionary<string, object?>>().Select(f => Values.ToText(f.GetValueOrDefault("id"))).ToList();
        foreach (var attachment in await _db.Attachments.Where(a => fileIds.Contains(a.PublicId) && a.OwnerEmail == email && a.RunId == null).ToListAsync(ct))
            attachment.RunId = run.Id;
        // Done again after being sent back: files taken off the task are deleted, not left downloadable.
        var removedFiles = doneBefore
            ? await _db.Attachments.Where(a => a.RunId == run.Id && !fileIds.Contains(a.PublicId)).ToListAsync(ct)
            : new List<Attachment>();
        if (removedFiles.Count > 0)
        {
            _db.Attachments.RemoveRange(removedFiles);
            state.NewEvents.Add(new RunEvent(DateTime.Now, node.Id, "info",
                $"Removed {removedFiles.Count} file{(removedFiles.Count == 1 ? "" : "s")} taken off the task: {string.Join(", ", removedFiles.Select(f => f.FileName))}."));
        }
        await Signatures.MarkUsedAsync(_db, Signatures.Stamp(state.Context, node.Fields ?? new List<FieldDef>(), form.Values,
            new Dictionary<string, object?>(state.Context, StringComparer.OrdinalIgnoreCase), name, await Signatures.CurrentAsync(_db, email, ct)), ct);
        await (await EngineAsync(run, ct)).ResumeWithTaskAsync(def.Flow, state, who, form.Values, ct);
        if (reviewed is not null && !Memos.WaitsForApproval(System.Text.Json.JsonSerializer.Deserialize<FrozenMemo>(reviewed.ContentJson, Json.Options) ?? new FrozenMemo()))
            EnqueueMemoPdf(run, reviewed, DateTime.UtcNow);
        if (!await TrySaveAsync(run, state, ct))
            return (form, ActionResult.Fail(Raced));
        _attachments.DeleteFiles(removedFiles);   // only once the database agrees they are gone
        return (form, new ActionResult(true, RunId: run.Id));
    }

    /// <summary>
    /// Records an approver's decision. The person may be one of the step's approvers, someone standing
    /// in for one, someone the step was escalated to, or an admin acting on their behalf.
    /// </summary>
    public async Task<ActionResult> DecideAsync(int taskId, string email, string name, bool isAdmin, ApprovalAction action, string? comment, CancellationToken ct,
        bool restartApprovals = false)
    {
        var task = await _db.ApprovalTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return ActionResult.Fail("That approval no longer exists.");
        if (task.Kind == TaskKinds.Task) return ActionResult.Fail("This is a task to complete, not an approval.");
        if (!task.CanBeDecidedBy(email) && !isAdmin) return ActionResult.Fail("This approval is not assigned to you.");
        if (task.Status != ApprovalStatus.Pending) return ActionResult.Fail($"This was already {task.Status.ToLowerInvariant()} by {task.DecidedBy}.");

        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == task.RunId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null || run.Status != RunStatus.WaitingApproval || run.CurrentNodeId != task.NodeId)
            return ActionResult.Fail("The request is no longer waiting on this approval.");
        if (run.IsTest && run.SubmitterEmail != email) return ActionResult.Fail("This approval is not assigned to you.");

        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (comment?.Length > 2000) comment = comment[..2000];
        if (action == ApprovalAction.Return && comment is null)
            return ActionResult.Fail("Say what needs changing, so the requester knows what to fix.");

        var approved = action == ApprovalAction.Approve;
        var who = string.IsNullOrWhiteSpace(name) ? email : $"{name} ({email})";
        // Whose approval this counts as when every approver must sign: their own, or the person they stand in for.
        var countsAs = email;
        var completesStep = false; // escalation and admin override decide the whole step, whatever its rule
        if (task.IsAssignedTo(email))
        {
        }
        else if (task.StandsInFor(email) is { } original)
        {
            who += $", standing in for {original}";
            countsAs = original;
        }
        else if (task.IsEscalatedTo(email))
        {
            who += ", after the step was escalated";
            completesStep = true;
        }
        else
        {
            // An admin deciding a step they were not asked to approve is allowed, but never invisible:
            // the request's timeline says so and it goes in the audit log.
            who += ", an admin acting on behalf of " + string.Join(", ", task.AssigneeList);
            completesStep = true;
            _db.AuditEntries.Add(new AuditEntry
            {
                At = DateTime.UtcNow, ActorEmail = email, ActorName = name,
                Action = action switch { ApprovalAction.Approve => "approval.override-approved", ApprovalAction.Reject => "approval.override-rejected", _ => "approval.override-returned" },
                Target = $"{run.WorkflowName} #{run.Id}",
                Detail = $"Step “{task.Title}”, on behalf of {string.Join(", ", task.AssigneeList)}." + (comment is null ? "" : $" Comment: {comment}"),
            });
        }

        if (action == ApprovalAction.Return)
        {
            // Back to the requester. The step is not decided; it will be asked again after they resubmit.
            task.Status = ApprovalStatus.Returned;
            task.DecidedBy = email;
            task.Comment = comment;
            task.DecidedAt = DateTime.UtcNow;
            var state = await LoadAsync(run, ct);
            state.Status = RunStatus.ChangesRequested;
            // The approver can ask for every approval to be given again once the request comes back.
            var restart = restartApprovals && state.Context.GetValueOrDefault("approvals") is List<object?> { Count: > 0 };
            if (restart) state.Context["_restart"] = true;
            state.NewEvents.Add(new RunEvent(DateTime.Now, task.NodeId, "returned", $"Sent back for changes by {who} — “{comment}”" +
                (restart ? " Approvals will start again from the beginning when it is resubmitted." : "")));
            var returner = string.IsNullOrWhiteSpace(name) ? email : name;
            await NotifyAsync(run, new[] { run.SubmitterEmail }, $"Changes needed: {run.Label}",
                $"{returner} sent your request back for changes:\n\n{comment}\n\nOpen the request, choose “Edit and resubmit”, and it will go back to " +
                (restart ? "the first approver." : "the same approver."),
                $"/Requests/Detail/{run.Id}", ct, urgent: true,
                Card(run, "Changes needed", EmailTones.Amber, "Your request was sent back for changes",
                    $"**{returner}** looked at your request and needs some changes before it can go on.", "Edit and resubmit", WhySubmitter,
                    new[] { new EmailRow("Next", restart ? "Approvals start again from the first approver when you resubmit" : $"Goes back to {returner} when you resubmit") },
                    new[] { new EmailNote($"{returner} wrote", comment ?? "", EmailTones.Amber) }));
            return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail(Raced);
        }

        // "All must approve": collect approvals until everyone has; a rejection still ends it at once.
        if (approved && task.Rule == ApprovalRules.All && !completesStep)
        {
            if (task.HasApproved(countsAs))
                return ActionResult.Fail(countsAs == email ? "You have already approved this. It is waiting for the other approvers."
                    : $"{countsAs} has already approved this. It is waiting for the other approvers.");
            var approvedBy = task.ApprovedByList.Append(countsAs).Distinct().ToList();
            var remaining = task.AssigneeList.Except(approvedBy).ToList();
            task.ApprovedBy = ApprovalTask.Pack(approvedBy);
            if (remaining.Count > 0)
            {
                var note = comment is null ? "" : $" — “{comment}”";
                _db.RunEvents.Add(new RunEventRow
                {
                    RunId = run.Id, At = DateTime.UtcNow, NodeId = task.NodeId, Kind = "approved",
                    Message = $"Approved by {who}{note} ({approvedBy.Count} of {approvedBy.Count + remaining.Count}). Still waiting for {string.Join(", ", remaining)}.",
                });
                run.UpdatedAt = DateTime.UtcNow;
                run.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return new ActionResult(true, RunId: run.Id);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.ChangeTracker.Clear();
                    return ActionResult.Fail(Raced);
                }
            }
        }

        task.Status = approved ? ApprovalStatus.Approved : ApprovalStatus.Rejected;
        task.DecidedBy = email;
        task.Comment = comment;
        task.DecidedAt = DateTime.UtcNow;

        var def = Json.ParseDefinition(run.DefinitionJson);
        var resumed = await LoadAsync(run, ct);
        // Approving signs the form's line assigned to this step (queue #49) or to this position of a chain (#56),
        // with the approver's own name and picture.
        if (approved && def.Flow.Nodes.FirstOrDefault(n => n.Id == task.NodeId) is { } decidedNode
            && ApproverSignatures.LineAt(def, decidedNode, ApproverSignatures.SlotNow(decidedNode, resumed.Context)) is { } line)
        {
            var signer = string.IsNullOrWhiteSpace(name) ? email : name.Trim();
            resumed.Context[line.Key] = signer;
            await Signatures.MarkUsedAsync(_db, Signatures.Stamp(resumed.Context, new[] { line },
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [line.Key] = signer }, null, signer,
                await Signatures.CurrentAsync(_db, email, ct)), ct);
            ApproverSignatures.MarkSigned(resumed.Context, line.Key, DateTime.UtcNow);
            resumed.NewEvents.Add(new RunEvent(DateTime.Now, task.NodeId, "info", $"“{line.Label}” signed by {signer}."));
        }
        await (await EngineAsync(run, ct)).ResumeWithDecisionAsync(def.Flow, resumed, new ApprovalDecision { Approved = approved, By = who, Email = email, Comment = comment }, ct);
        return await TrySaveAsync(run, resumed, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail(Raced);
    }

    /// <summary>
    /// Sends a task back. When an earlier task step was done on this request (for example the traveller's
    /// "after the trip" details, now being reconciled), it goes back to that step and its assignee is told
    /// why; otherwise it goes back to the requester to edit and resubmit, like an approver's "send back".
    /// </summary>
    public async Task<ActionResult> ReturnTaskAsync(int taskId, string email, string name, bool isAdmin, string? comment, CancellationToken ct)
    {
        if (await OpenTaskAsync(taskId, email, isAdmin, ct) is not { } open)
            return ActionResult.Fail("This task is no longer waiting for you. Refresh to see the latest.");
        var (task, run, node, onBehalf) = open;
        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (comment is null) return ActionResult.Fail("Say what needs changing, so the person knows what to fix.");
        if (comment.Length > 2000) comment = comment[..2000];

        var who = string.IsNullOrWhiteSpace(name) ? email : $"{name} ({email})";
        if (task.StandsInFor(email) is { } original) who += $", standing in for {original}";
        else if (task.IsEscalatedTo(email)) who += ", after the step was escalated";
        else if (onBehalf)
        {
            who += ", an admin acting on behalf of " + string.Join(", ", task.AssigneeList);
            _db.AuditEntries.Add(new AuditEntry
            {
                At = DateTime.UtcNow, ActorEmail = email, ActorName = name, Action = "task.override-returned",
                Target = $"{run.WorkflowName} #{run.Id}", Detail = $"Task “{task.Title}”, on behalf of {string.Join(", ", task.AssigneeList)}. Comment: {comment}",
            });
        }
        task.Status = ApprovalStatus.Returned;
        task.DecidedBy = email;
        task.Comment = comment;
        task.DecidedAt = DateTime.UtcNow;

        var def = Json.ParseDefinition(run.DefinitionJson);
        var state = await LoadAsync(run, ct);
        var sender = string.IsNullOrWhiteSpace(name) ? email : name;
        var earlier = (await _db.ApprovalTasks.AsNoTracking()
                .Where(t => t.RunId == run.Id && t.Kind == TaskKinds.Task && t.Status == ApprovalStatus.Done && t.NodeId != node.Id)
                .OrderByDescending(t => t.DecidedAt).ThenByDescending(t => t.Id).ToListAsync(ct))
            .FirstOrDefault(t => def.Flow.Nodes.Any(n => n.Id == t.NodeId && n.Type == NodeTypes.Task));
        if (earlier is not null)
        {
            state.NewEvents.Add(new RunEvent(DateTime.Now, node.Id, "returned", $"Sent back to “{earlier.Title}” by {who} — “{comment}”"));
            await (await EngineAsync(run, ct)).ReturnToTaskAsync(def.Flow, state, earlier.NodeId, ct);
            // The comment travels with the task, so it is in the email and on the task itself.
            if (state.PendingApproval is { } again)
                again.Instructions = $"Sent back by {sender}: {comment}" + (again.Instructions.Length > 0 ? "\n\n" + again.Instructions : "");
        }
        else
        {
            state.Status = RunStatus.ChangesRequested;
            state.NewEvents.Add(new RunEvent(DateTime.Now, node.Id, "returned", $"Sent back for changes by {who} — “{comment}”"));
            await NotifyAsync(run, new[] { run.SubmitterEmail }, $"Changes needed: {run.Label}",
                $"{sender} sent your request back for changes:\n\n{comment}\n\nOpen the request, choose “Edit and resubmit”, and it will go back to the same step.",
                $"/Requests/Detail/{run.Id}", ct, urgent: true,
                Card(run, "Changes needed", EmailTones.Amber, "Your request was sent back for changes",
                    $"**{sender}** looked at your request and needs some changes before it can go on.", "Edit and resubmit", WhySubmitter,
                    new[] { new EmailRow("Next", $"Goes back to “{task.Title}” when you resubmit") },
                    new[] { new EmailNote($"{sender} wrote", comment ?? "", EmailTones.Amber) }));
        }
        return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail(Raced);
    }

    private static readonly System.Text.RegularExpressions.Regex EmailShape = new(@"^[^@\s;,<>]+@[^@\s;,<>]+\.[^@\s;,<>]+$");

    /// <summary>
    /// Hands a waiting approval or task to someone else. A person it is assigned to hands over their own
    /// place; a workflow owner or an admin (or a stand-in, or someone it was escalated to) replaces
    /// everyone it is waiting for. Recorded on the timeline and in the audit log.
    /// </summary>
    /// <param name="placeOf">Queue #88: an admin hands over this person's own place (someone who left or changed role).</param>
    public async Task<ActionResult> ForwardAsync(int taskId, string email, string name, bool isAdmin, bool canManage, string? to, string? note,
        IReadOnlyList<string>? allowedDomains, CancellationToken ct, string? placeOf = null)
    {
        var task = await _db.ApprovalTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null || task.Status != ApprovalStatus.Pending) return ActionResult.Fail("This is no longer waiting on anyone. Refresh to see the latest.");
        if (!task.CanBeDecidedBy(email) && !isAdmin && !canManage) return ActionResult.Fail("This is not yours to pass on.");
        if (placeOf is not null && (!isAdmin || !task.IsAssignedTo(placeOf))) return ActionResult.Fail($"{placeOf} is not asked on this step.");
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == task.RunId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null || !RunStatus.IsWaitingOnPeople(run.Status) || run.CurrentNodeId != task.NodeId)
            return ActionResult.Fail("The request is no longer waiting on this step.");
        if (run.IsTest) return ActionResult.Fail("A test request cannot be passed to someone else: it only ever goes to the person testing.");

        to = (to ?? "").Trim().ToLowerInvariant();
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > 1000) note = note[..1000];
        if (!EmailShape.IsMatch(to) || to.Length > 254) return ActionResult.Fail("Enter one email address to pass this on to.");
        if (allowedDomains is { Count: > 0 } domains && !domains.Any(d => to.EndsWith("@" + d, StringComparison.OrdinalIgnoreCase)))
            return ActionResult.Fail($"Only district addresses can be chosen ({string.Join(" or ", domains.Select(d => "@" + d))}).");
        if (to == run.SubmitterEmail.ToLowerInvariant()) return ActionResult.Fail("A request cannot be passed to the person who asked for it.");
        if (task.IsAssignedTo(to)) return ActionResult.Fail($"{to} is already being asked.");

        var isTask = task.Kind == TaskKinds.Task;
        // The place being handed over: the person's own, or the one they stand in for. Owners, admins and
        // people it was escalated to have no place of their own, so they replace everyone.
        var slot = placeOf is not null ? placeOf.Trim().ToLowerInvariant()
            : task.IsAssignedTo(email) ? email.ToLowerInvariant() : task.StandsInFor(email)?.ToLowerInvariant();
        var ownPlace = slot is not null;
        if (ownPlace && task.HasApproved(slot!)) return ActionResult.Fail("This step has already been approved for your place, so there is nothing to pass on.");
        var before = task.AssigneeList.ToList();
        var after = ownPlace ? before.Select(a => a == slot ? to : a).Distinct().ToList() : new List<string> { to };
        task.Assignees = ApprovalTask.Pack(after);
        task.ApprovedBy = ApprovalTask.Pack(task.ApprovedByList.Where(after.Contains));
        if (task.ApprovedBy == ";;") task.ApprovedBy = "";
        // Stand-ins follow the people now asked: worked out again for the new list.
        var standIns = await StandInsForAsync(after, run.SubmitterEmail, ct);
        task.StandIns = standIns.Count == 0 ? "" : ";" + string.Join(";", standIns.Select(p => $"{p.StandIn}={p.For}")) + ";";
        task.RebuildExtra();
        task.ReminderCount = 0;
        task.LastReminderAt = null;

        var state = await LoadAsync(run, ct);
        // An approval chain remembers who each step asks; keep it in step with the change.
        if (!isTask && state.Context.GetValueOrDefault("chain") is Dictionary<string, object?> chain
            && chain.GetValueOrDefault("steps") is List<object?> steps && Values.TryToNumber(chain.GetValueOrDefault("index"), out var position)
            && position >= 0 && position < steps.Count && steps[(int)position] is Dictionary<string, object?> step)
            step["approvers"] = after.Cast<object?>().ToList();

        var who = string.IsNullOrWhiteSpace(name) ? email : $"{name} ({email})";
        var replaced = slot ?? string.Join(", ", before);
        state.NewEvents.Add(new RunEvent(DateTime.Now, task.NodeId, "info",
            $"{task.Title}: passed from {replaced} to {to} by {who}{(note is null ? "" : $" — “{note}”")}"));
        _db.AuditEntries.Add(new AuditEntry
        {
            At = DateTime.UtcNow, ActorEmail = email, ActorName = name, Action = isTask ? "task.forwarded" : "approval.forwarded",
            Target = $"{run.WorkflowName} #{run.Id}", Detail = $"“{task.Title}” passed from {replaced} to {to}." + (note is null ? "" : $" Note: {note}"),
        });
        var label = run.Label;
        var sender = string.IsNullOrWhiteSpace(name) ? email : name;
        await NotifyAsync(run, new[] { to }.Concat(standIns.Select(p => p.StandIn)), isTask ? $"Task for you: {label}" : $"Approval needed: {label}",
            $"{sender} passed this to you: {StepText(task.Title, task.Position)}." +
            (note is null ? "" : $"\n\nNote: {note}") + (task.Instructions.Length > 0 ? "\n\n" + task.Instructions : ""),
            $"/Requests/Detail/{run.Id}", ct, card: Card(run, isTask ? "Task for you" : "Approval needed", EmailTones.Blue,
                $"{label} was passed to you", $"**{sender}** passed this {(isTask ? "task" : "approval")} to you. " +
                (isTask ? "Open it to complete it." : "Nothing happens until you approve, send it back, or reject it."),
                isTask ? "Open task" : "Review and decide", "You got this because the step was passed to you (or to someone you are standing in for).",
                new[] { new EmailRow("Your step", StepText(task.Title, task.Position)) },
                new[] { new EmailNote($"Note from {sender}", note ?? ""), new EmailNote("Instructions for this step", task.Instructions) }));
        return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail(Raced);
    }

    // ---- change tracking --------------------------------------------------------------

    /// <summary>
    /// The fields whose answer changed: their labels (for the timeline) and how each read before (for
    /// "Edited · was: …"). Student details are listed by label but their old values are not kept.
    /// </summary>
    internal static (List<string> Labels, Dictionary<string, string> Previous) Changes(IEnumerable<FieldDef> fields,
        IDictionary<string, object?> before, IDictionary<string, object?> after, HashSet<string> tainted)
    {
        var labels = new List<string>();
        var previous = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (FieldTypes.IsLayout(field.Type) || string.IsNullOrWhiteSpace(field.Key)) continue;
            var old = before.TryGetValue(field.Key, out var o) ? o : null;
            var now = after.TryGetValue(field.Key, out var n) ? n : null;
            if (ResubmitGuard.SameAnswer(field, old, now)) continue;
            labels.Add(string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label.Trim());
            if (tainted.Contains(field.Key) || field.Type == FieldTypes.Student) continue;
            var shown = field.Type == FieldTypes.Table && old is List<object?> rows
                ? $"{rows.Count} row{(rows.Count == 1 ? "" : "s")}"
                : Ui.Display(old, field.Type, field.Format, field.Decimals);
            previous[field.Key] = shown.Length > 300 ? shown[..300] + "…" : shown;
        }
        return (labels, previous);
    }

    /// <summary>Replaces the remembered "before" values for these fields with this round's changes.</summary>
    private static void RememberPrevious(Dictionary<string, object?> context, IEnumerable<FieldDef> fields, Dictionary<string, string> previous)
    {
        var store = context.GetValueOrDefault("_previous") as Dictionary<string, object?> ?? Values.NewDict();
        foreach (var field in fields) store.Remove(field.Key);
        foreach (var (key, value) in previous) store[key] = value;
        if (store.Count == 0) context.Remove("_previous"); else context["_previous"] = store;
    }

    private static string Adjusted(List<string> labels) => labels.Count == 0 ? "" :
        $" (adjusted: {string.Join(", ", labels.Take(8))}{(labels.Count > 8 ? $" and {labels.Count - 8} more" : "")})";

    // ---- the requester's own actions ---------------------------------------------------

    /// <summary>
    /// Resubmits a request that an approver sent back. The answers are checked against the version of the
    /// form the request started on, and the request returns to the approval step that asked for changes.
    /// </summary>
    public async Task<(FormResult? Form, ActionResult Result)> ResubmitAsync(int runId, Dictionary<string, object?> input, string email, string name, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null || run.SubmitterEmail != email || email.Length == 0) return (null, ActionResult.Fail("Request not found."));
        if (run.Status != RunStatus.ChangesRequested) return (null, ActionResult.Fail("This request is not waiting for changes."));

        var def = ApproverSignatures.LockForRequester(Json.ParseDefinition(run.DefinitionJson));
        var ambient = Values.NewDict();
        ambient["submitter"] = SubmitterRecord(email, run.SubmitterName);
        ambient["rates"] = await _calendar.RatesAsync(ct);
        var form = FormEvaluator.Evaluate(def.Form, input, ambient, departments: await ActiveDepartmentsAsync(ct), locations: await ActiveLocationsAsync(ct),
            attachments: await _attachments.UsableForRunAsync(email, run, ct), closedDays: await _calendar.ClosedDaysAsync(ct),
            students: await new AccessService(_db, _roster).StudentsForAsync(def.Form, input, email, ct, _scope), allowedDomains: _domains,
            perDiem: _perDiem is null ? null : await _perDiem.DirectoryForAsync(def.Form, input, ct),
            staff: await StaffForAsync(def.Form.Fields, input, ct, email), places: await _calendar.PlacesAsync(ct),
            locked: Json.ToValues(run.ContextJson));   // read-only answers keep what the request was submitted with
        DistrictAddresses.Check(def, form, _domains);
        if (!form.IsValid) return (form, ActionResult.Fail("Please fix the highlighted fields."));

        var state = await LoadAsync(run, ct);
        var before = new Dictionary<string, object?>(state.Context, StringComparer.OrdinalIgnoreCase);
        // What the approver will see as "Edited · was: …", and whether approvals already given still count.
        var (adjusted, previous) = Changes(def.Form.Fields, before, form.Values, StudentData.KeysOf(def));
        var restart = state.Context.Remove("_restart") ||
            (before.GetValueOrDefault("approvals") is List<object?> { Count: > 0 }
             && ResubmitGuard.Reasons(def.Flow, run.CurrentNodeId, def.Form.Fields, before, form.Values).Count > 0);
        // Approvals start again: the lines approvers signed are cleared, to be signed again (queue #49).
        if (restart) foreach (var line in ApproverSignatures.Lines(def).Keys) form.Values[line] = null;
        foreach (var kv in form.Values) state.Context[kv.Key] = kv.Value;
        if (input.ContainsKey(WorkflowRun.TitleKey))
        {
            run.Title = WorkflowRun.CleanTitle(input[WorkflowRun.TitleKey]);
            // {{run.title}} in later steps, emails and tickets reads the new title.
            if (state.Context.GetValueOrDefault("run") is Dictionary<string, object?> runInfo) runInfo["title"] = run.Title;
        }
        RememberPrevious(state.Context, def.Form.Fields, previous);
        await Signatures.MarkUsedAsync(_db, Signatures.Stamp(state.Context, def.Form.Fields, form.Values, before, name,
            await Signatures.CurrentAsync(_db, email, ct)), ct);
        // The request's files: the form's (as resubmitted) and any that completed tasks added.
        var files = AllFiles(def, state.Context);
        state.Context["attachments"] = files;
        var fileIds = files.OfType<Dictionary<string, object?>>().Select(f => Values.ToText(f.GetValueOrDefault("id"))).ToList();
        foreach (var attachment in await _db.Attachments.Where(a => fileIds.Contains(a.PublicId) && a.OwnerEmail == email && a.RunId == null).ToListAsync(ct))
            attachment.RunId = run.Id;
        // Files the requester took off the request are deleted, not left attached and downloadable.
        var removedFiles = await _db.Attachments.Where(a => a.RunId == run.Id && !fileIds.Contains(a.PublicId)).ToListAsync(ct);
        if (removedFiles.Count > 0)
        {
            _db.Attachments.RemoveRange(removedFiles);
            state.NewEvents.Add(new RunEvent(DateTime.Now, state.CurrentNodeId, "info",
                $"Removed {removedFiles.Count} file{(removedFiles.Count == 1 ? "" : "s")} taken off the request: {string.Join(", ", removedFiles.Select(f => f.FileName))}."));
        }

        var department = def.Form.Fields.Where(f => f.Type == FieldTypes.Department).Select(f => form.Values.GetValueOrDefault(f.Key)).OfType<Dictionary<string, object?>>().FirstOrDefault();
        if (department is not null && Values.TryToNumber(department.GetValueOrDefault("id"), out var departmentId))
        {
            if (!run.IsTest) run.DepartmentId = (long)departmentId;
            run.DepartmentName = Values.ToText(department.GetValueOrDefault("name"));
        }

        state.NewEvents.Add(new RunEvent(DateTime.Now, state.CurrentNodeId, "info",
            $"Resubmitted with changes by {name}{Adjusted(adjusted)}."));
        if (PerDiemService.WarningFor(def.Form, form.Values) is string perDiemWarning)
            state.NewEvents.Add(new RunEvent(DateTime.Now, state.CurrentNodeId, "warning", perDiemWarning));
        await (await EngineAsync(run, ct)).ReenterApprovalAsync(def.Flow, state, ct, restart);
        if (!await TrySaveAsync(run, state, ct))
            return (form, ActionResult.Fail("The request changed while you were editing. Refresh and try again."));
        _attachments.DeleteFiles(removedFiles);   // only once the database agrees they are gone
        return (form, new ActionResult(true, RunId: run.Id));
    }

    /// <summary>Lets the requester take back a request that is still waiting for approval (or for their own changes).</summary>
    public async Task<ActionResult> WithdrawAsync(int runId, string email, string name, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null || run.SubmitterEmail != email || email.Length == 0) return ActionResult.Fail("Request not found.");
        if (run.Status is not (RunStatus.WaitingApproval or RunStatus.ChangesRequested))
            return ActionResult.Fail("This request can no longer be withdrawn: it has already been approved or has finished.");

        // The people who were being asked no longer need to do anything.
        var waiting = await _db.ApprovalTasks.AsNoTracking().Where(t => t.RunId == run.Id && t.Status == ApprovalStatus.Pending).ToListAsync(ct);
        var approvers = waiting.SelectMany(t => t.AssigneeList.Concat(t.StandInPairs.Select(p => p.StandIn)).Concat(t.EscalatedList)).Distinct().ToList();
        var state = await LoadAsync(run, ct);
        state.Status = RunStatus.Cancelled;
        state.PendingApproval = null;
        state.NewEvents.Add(new RunEvent(DateTime.Now, null, "cancelled", $"Withdrawn by {name}."));
        await NotifyAsync(run, approvers, $"Withdrawn: {run.Label}",
            $"{name} withdrew this request, so it no longer needs your decision.", $"/Requests/Detail/{run.Id}", ct,
            card: Card(run, "Withdrawn", EmailTones.Grey, $"{run.Label} was withdrawn",
                $"**{name}** withdrew this request, so it no longer needs your decision. There is nothing more to do.", "View request",
                "You got this because this request was waiting on you."));
        return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id)
            : ActionResult.Fail("The request changed at the same moment. Refresh to see the latest.");
    }

    /// <summary>
    /// "Email a link" on a finished request (queue #50): the requester or someone who manages the request sends
    /// a link to up to 10 district addresses, who may then open it (read-only). Recorded on the timeline and audited.
    /// The caller checks who may send.
    /// </summary>
    public async Task<ActionResult> ShareLinkAsync(int runId, string email, string name, string? to, string? note,
        IReadOnlyCollection<string>? allowedDomains, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return ActionResult.Fail("That request no longer exists.");
        if (!RunStatus.IsFinished(run.Status)) return ActionResult.Fail("A link can be emailed once the request is finished.");
        if (run.IsTest) return ActionResult.Fail("A test request cannot be shared: it only ever goes to the person testing.");
        var people = (to ?? "").Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        if (people.Count == 0) return ActionResult.Fail("Enter at least one email address.");
        if (people.Count > 10) return ActionResult.Fail("Up to 10 people at a time.");
        if (people.FirstOrDefault(p => !EmailShape.IsMatch(p) || p.Length > 254) is { } bad) return ActionResult.Fail($"“{bad}” is not an email address.");
        if (allowedDomains is { Count: > 0 } domains && people.FirstOrDefault(p => !domains.Any(d => p.EndsWith("@" + d, StringComparison.OrdinalIgnoreCase))) is { } outsider)
            return ActionResult.Fail($"Only district addresses can be chosen ({string.Join(" or ", domains.Select(d => "@" + d))}); “{outsider}” is not one.");
        people.Remove(email);
        if (people.Count == 0) return ActionResult.Fail("You already have this request.");
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > 1000) note = note[..1000];

        run.ShareWith(people);
        run.UpdatedAt = DateTime.UtcNow;
        run.Version++;
        var sender = string.IsNullOrWhiteSpace(name) ? email : name;
        _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow, Kind = "info",
            Message = $"{sender} emailed a link to {string.Join(", ", people)}." + (note is null ? "" : $" — “{note}”") });
        _db.AuditEntries.Add(new AuditEntry { At = DateTime.UtcNow, ActorEmail = email, ActorName = name, Action = "request.link-emailed",
            Target = $"{run.WorkflowName} #{run.Id}", Detail = $"To {string.Join(", ", people)}." + (note is null ? "" : $" Note: {note}") });
        await NotifyAsync(run, people, $"Shared with you: {run.Label}",
            $"{sender} sent you a link to {run.Label}." + (note is null ? "" : $"\n\n{note}") + "\n\nOpen it to see the details, print it or save it as a PDF.",
            $"/Requests/Detail/{run.Id}", ct,
            card: Card(run, "Shared with you", EmailTones.Brand, $"{sender} sent you {run.Label}",
                $"**{sender}** sent you a link to this request. Open it to see the details, or use **Print** to print it or save it as a PDF.", "View request",
                $"You got this because {sender} chose to send it to you.",
                notes: note is null ? null : new[] { new EmailNote($"{sender} wrote", note) }));
        try
        {
            await _db.SaveChangesAsync(ct);
            return new ActionResult(true, RunId: run.Id);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ActionResult.Fail("The request changed at the same moment. Refresh and try again.");
        }
    }

    /// <summary>Adds a message to a request's discussion and tells the other people involved.</summary>
    /// <param name="isPrivate">Queue #71: everyone who can open the request sees it except the requester (whose own messages are always public).</param>
    public async Task<ActionResult> CommentAsync(WorkflowRun run, string email, string name, string? body, CancellationToken ct, bool isPrivate = false)
    {
        body = (body ?? "").Trim();
        if (body.Length == 0) return ActionResult.Fail("Write a message first.");
        if (body.Length > 4000) return ActionResult.Fail("That message is too long (4,000 characters at most).");
        if (string.Equals(email, run.SubmitterEmail, StringComparison.OrdinalIgnoreCase)) isPrivate = false;
        _db.RunComments.Add(new RunComment { RunId = run.Id, AuthorEmail = email, AuthorName = name, Body = body, CreatedAt = DateTime.UtcNow, Private = isPrivate });

        // The requester, whoever is being asked to decide right now, and anyone already in the conversation.
        var pending = await _db.ApprovalTasks.AsNoTracking().Where(t => t.RunId == run.Id && t.Status == ApprovalStatus.Pending).ToListAsync(ct);
        var people = pending.SelectMany(t => t.AssigneeList.Concat(t.StandInPairs.Select(p => p.StandIn)).Concat(t.EscalatedList))
            .Append(run.SubmitterEmail)
            .Concat(await _db.RunComments.AsNoTracking().Where(c => c.RunId == run.Id).Select(c => c.AuthorEmail).Distinct().ToListAsync(ct))
            .Where(p => p.Length > 0 && p != email)
            .Where(p => !isPrivate || !string.Equals(p, run.SubmitterEmail, StringComparison.OrdinalIgnoreCase))
            .Distinct().ToList();
        var excerpt = body.Length > 600 ? body[..600] + "…" : body;
        await NotifyAsync(run, people, $"New {(isPrivate ? "private " : "")}message: {run.Label}",
            $"{name} wrote:\n\n{excerpt}", $"/Requests/Detail/{run.Id}", ct,
            card: Card(run, isPrivate ? "Private message" : "New message", EmailTones.Brand, $"New {(isPrivate ? "private " : "")}message on {run.Label}",
                isPrivate ? $"**{name}** wrote a private message on this request (the requester cannot see it)." : $"**{name}** wrote a message on this request.", "Reply in Greenlight",
                "You got this because you are part of this request (you sent it, are asked to act on it, or wrote in it).",
                notes: new[] { new EmailNote($"{name} wrote", excerpt) }));
        await _db.SaveChangesAsync(ct);
        return new ActionResult(true, RunId: run.Id);
    }

    /// <summary>Every file on the request: the form's answers and every task's, as the flat list flow steps use.</summary>
    private static List<object?> AllFiles(WorkflowDefinition def, IDictionary<string, object?> answers)
    {
        var files = CollectFiles(def.Form, answers);
        var taskFields = new FormDefinition { Fields = def.Flow.Nodes.Where(n => n.Type == NodeTypes.Task).SelectMany(n => n.Fields ?? new List<FieldDef>()).ToList() };
        files.AddRange(CollectFiles(taskFields, answers));
        return files;
    }

    /// <summary>Every uploaded file among the form's answers, as the flat list flow steps use.</summary>
    private static List<object?> CollectFiles(FormDefinition form, IDictionary<string, object?> values)
    {
        var files = new List<object?>();
        foreach (var field in form.Fields.Where(f => f.Type == FieldTypes.Attachments))
        {
            if (!values.TryGetValue(field.Key, out var raw) || raw is not List<object?> list) continue;
            foreach (var file in list.OfType<Dictionary<string, object?>>())
            {
                var copy = Values.NewDict();
                foreach (var kv in file) copy[kv.Key] = kv.Value;
                copy["field"] = field.Key;
                files.Add(copy);
            }
        }
        return files;
    }

    // ---- follow-up: reminders, escalation, missed ticket events ---------------------------

    /// <summary>How many days before a due date the person is given a heads-up.</summary>
    public const int DueSoonDays = 3;

    /// <summary>
    /// Sends reminders for approvals that have sat unanswered and escalates the ones that have sat too
    /// long. Ages are counted in school days. Returns (reminders sent, steps escalated).
    /// </summary>
    public async Task<(int Reminded, int Escalated)> FollowUpApprovalsAsync(DateTime nowUtc, CancellationToken ct)
    {
        int reminded = 0, escalated = 0;
        // Only items that can still get a reminder, an escalation or a due-date notice are read, and in
        // pages, so items that have had everything they will ever get can never crowd out newer ones.
        for (int lastId = 0, page = 0; page < 40; page++)
        {
            var tasks = await _db.ApprovalTasks.Where(t => t.Status == ApprovalStatus.Pending && t.Id > lastId
                    && ((t.RemindDays > 0 && t.ReminderCount < MaxReminders)
                        || (t.EscalateDays > 0 && t.EscalatedAt == null && t.EscalateTo != "")
                        || (t.DueOn != null && t.OverdueSentAt == null)))
                .OrderBy(t => t.Id).Take(500).ToListAsync(ct);
            if (tasks.Count == 0) break;
            lastId = tasks[^1].Id;
            var (r, e) = await FollowUpPageAsync(tasks, nowUtc, ct);
            reminded += r;
            escalated += e;
        }
        return (reminded, escalated);
    }

    private const int MaxReminders = 5;

    private async Task<(int Reminded, int Escalated)> FollowUpPageAsync(List<ApprovalTask> tasks, DateTime nowUtc, CancellationToken ct)
    {
        var runIds = tasks.Select(t => t.RunId).Distinct().ToList();
        var runs = await _db.Runs.Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        await _defs.FillAsync(_db, runs.Values, ct);
        int reminded = 0, escalated = 0;

        foreach (var task in tasks)
        {
            if (!runs.TryGetValue(task.RunId, out var run) || !RunStatus.IsWaitingOnPeople(run.Status)) continue;
            var link = $"/Requests/Detail/{run.Id}";
            var label = run.Label;
            var waitingDays = await _calendar.SchoolDaysBetweenAsync(Ui.Local(task.CreatedAt), Ui.Local(nowUtc), ct);

            if (task.EscalateDays > 0 && task.EscalatedAt is null && waitingDays >= task.EscalateDays)
            {
                // The requester never becomes an approver of their own request.
                var targets = task.EscalateToList.Where(e => e != run.SubmitterEmail && !task.CanBeDecidedBy(e)).ToList();
                task.EscalatedAt = nowUtc;
                if (targets.Count > 0)
                {
                    task.Escalated = ApprovalTask.Pack(task.EscalatedList.Concat(targets).Distinct());
                    task.RebuildExtra();
                    _db.RunEvents.Add(new RunEventRow
                    {
                        RunId = run.Id, At = nowUtc, NodeId = task.NodeId, Kind = "waiting",
                        Message = $"No decision after {waitingDays} school day{(waitingDays == 1 ? "" : "s")}: escalated to {string.Join(", ", targets)}, who can now decide this step.",
                    });
                    await NotifyAsync(run, targets, $"Escalated to you: {label}",
                        $"“{task.Title}” has had no decision from {string.Join(", ", task.AssigneeList)} for {waitingDays} school day{(waitingDays == 1 ? "" : "s")}, so it has been escalated to you. You can now approve, reject or send it back.", link, ct, urgent: true,
                        card: Card(run, "Escalated", EmailTones.Red, $"{label} has been escalated to you",
                            $"“{task.Title}” has had no decision for **{waitingDays} school day{(waitingDays == 1 ? "" : "s")}**, so it has been escalated to you. You can now approve, reject or send it back.",
                            "Review and decide", "You got this because this step names you to take over when nobody decides in time.",
                            new[] { new EmailRow("Step", StepText(task.Title, task.Position)), new EmailRow("Waiting on", string.Join(", ", task.AssigneeList)) }));
                    run.UpdatedAt = nowUtc;
                    run.Version++;   // queue #83: escalation changes who may decide, so a decision read before it must refresh
                    escalated++;
                }
            }

            if (task.RemindDays > 0 && task.ReminderCount < MaxReminders)
            {
                var sinceLast = await _calendar.SchoolDaysBetweenAsync(Ui.Local(task.LastReminderAt ?? task.CreatedAt), Ui.Local(nowUtc), ct);
                if (sinceLast >= task.RemindDays)
                {
                    // Only the people who still owe a decision; under "all must approve" that excludes those who have signed.
                    var owing = task.AssigneeList.Where(a => !task.HasApproved(a))
                        .Concat(task.StandInPairs.Where(p => !task.HasApproved(p.For)).Select(p => p.StandIn))
                        .Concat(task.EscalatedList).Distinct().ToList();
                    task.LastReminderAt = nowUtc;
                    task.ReminderCount++;
                    var isTask = task.Kind == TaskKinds.Task;
                    await NotifyAsync(run, owing, isTask ? $"Reminder: task waiting — {label}" : $"Reminder: approval needed — {label}",
                        $"{(string.IsNullOrEmpty(run.SubmitterName) ? "A request" : run.SubmitterName + "’s request")} has been waiting {waitingDays} school day{(waitingDays == 1 ? "" : "s")} for {(isTask ? "you to complete" : "your decision")}: {task.Title}.", link, ct,
                        card: Card(run, "Reminder", EmailTones.Amber, $"{label} is still waiting for you",
                            $"This has been waiting **{waitingDays} school day{(waitingDays == 1 ? "" : "s")}** for {(isTask ? "you to complete it" : "your decision")}.",
                            isTask ? "Open task" : "Review and decide",
                            $"You got this because you are asked to {(isTask ? "complete" : "decide")} this step. Reminders stop once it is done (at most {MaxReminders}).",
                            new[] { new EmailRow("Your step", StepText(task.Title, task.Position)) },
                            new[] { new EmailNote("Instructions for this step", task.Instructions) }));
                    reminded++;
                }
            }

            // Due dates are calendar days ("within 3 weeks of the trip"), not school days.
            if (task.DueOn is DateTime dueOn)
            {
                var today = Ui.Local(nowUtc).Date;
                var owing = task.AssigneeList.Concat(task.StandInPairs.Select(p => p.StandIn)).Concat(task.EscalatedList).Distinct().ToList();
                var what = task.Kind == TaskKinds.Task ? "complete" : "decide";
                if (today >= dueOn && task.OverdueSentAt is null)
                {
                    task.OverdueSentAt = nowUtc;
                    task.DueSoonSentAt ??= nowUtc;
                    // The person who owes it, and whoever the step says should know (they are told it is overdue, not asked to act).
                    await NotifyAsync(run, owing, $"Overdue: {task.Title} — {label}",
                        $"This was due on {dueOn:dddd, MMMM d, yyyy} and is still waiting for you to {what} it: {task.Title}.", link, ct, urgent: true,
                        card: Card(run, "Overdue", EmailTones.Red, $"“{task.Title}” is overdue",
                            $"This was due on **{dueOn:dddd, MMMM d}** and is still waiting for you to {what} it.",
                            what == "complete" ? "Open task" : "Review and decide", "You got this because you are asked to act on this step.",
                            new[] { new EmailRow("Your step", StepText(task.Title, task.Position)), new EmailRow("Was due", $"{dueOn:dddd, MMMM d, yyyy}") }));
                    var others = task.DueNotifyList.Except(owing).Where(e => e != "").ToList();
                    if (others.Count > 0)
                        await NotifyAsync(run, others, $"Overdue: {task.Title} — {label}",
                            $"“{task.Title}” was due on {dueOn:dddd, MMMM d, yyyy} and has not been done yet. It is waiting for {string.Join(", ", task.AssigneeList)}.", link, ct, urgent: true,
                            card: Card(run, "Overdue", EmailTones.Red, $"“{task.Title}” is overdue",
                                $"This was due on **{dueOn:dddd, MMMM d}** and has not been done yet. You do not need to do anything; this is to keep you informed.",
                                "View request", "You got this because this step lists you to be told when it is overdue.",
                                new[] { new EmailRow("Step", task.Title), new EmailRow("Waiting on", string.Join(", ", task.AssigneeList)), new EmailRow("Was due", $"{dueOn:dddd, MMMM d, yyyy}") }));
                    _db.RunEvents.Add(new RunEventRow
                    {
                        RunId = run.Id, At = nowUtc, NodeId = task.NodeId, Kind = "waiting",
                        Message = $"{task.Title}: overdue (was due {dueOn:MMM d, yyyy}). Reminded {string.Join(", ", owing)}" + (others.Count > 0 ? $" and told {string.Join(", ", others)}." : "."),
                    });
                    run.UpdatedAt = nowUtc;
                    run.Version++;
                    reminded++;
                }
                else if (today < dueOn && today >= dueOn.AddDays(-DueSoonDays) && task.DueSoonSentAt is null)
                {
                    task.DueSoonSentAt = nowUtc;
                    await NotifyAsync(run, owing, $"Due {dueOn:MMM d}: {task.Title} — {label}",
                        $"A reminder that this is due on {dueOn:dddd, MMMM d, yyyy}: {task.Title}.", link, ct,
                        card: Card(run, "Due soon", EmailTones.Amber, $"“{task.Title}” is due {dueOn:dddd, MMMM d}",
                            $"A reminder that this is due on **{dueOn:dddd, MMMM d, yyyy}**.",
                            task.Kind == TaskKinds.Task ? "Open task" : "Review and decide", "You got this because you are asked to act on this step.",
                            new[] { new EmailRow("Your step", StepText(task.Title, task.Position)) },
                            new[] { new EmailNote("Instructions for this step", task.Instructions) }));
                    reminded++;
                }
            }
        }
        await _db.SaveChangesAsync(ct);
        return (reminded, escalated);
    }

    /// <summary>
    /// The safety net for a missed webhook: asks Freshservice directly about tickets that requests are
    /// waiting on, and moves on any request whose condition is now met. Returns how many moved on.
    /// </summary>
    public async Task<int> CheckWaitingTicketsAsync(DateTime nowUtc, CancellationToken ct)
    {
        if (!_freshservice.IsLive) return 0; // simulated tickets never change on their own
        var recently = nowUtc.AddMinutes(-10);
        var waiting = await _db.Runs.Where(r => !r.IsTest && r.Status == RunStatus.WaitingTicket && r.WaitingTicketId != null && (r.LastPolledAt == null || r.LastPolledAt < recently))
            .OrderBy(r => r.LastPolledAt).ThenBy(r => r.Id).Take(40).ToListAsync(ct);
        await _defs.FillAsync(_db, waiting, ct);
        var moved = 0;
        foreach (var run in waiting)
        {
            Dictionary<string, object?>? ticket;
            try
            {
                ticket = await _freshservice.GetTicketAsync(run.WaitingTicketId!.Value, ct);
            }
            catch (Exception ex) when (ex is FreshserviceException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _log.LogWarning("Could not check ticket {TicketId} for request {RunId}: {Message}", run.WaitingTicketId, run.Id, ex.Message);
                break; // Freshservice is unreachable or throttling; try again on the next pass
            }

            var state = await LoadAsync(run, ct);
            if (ticket is null)
            {
                // Deleted in Freshservice: nothing will ever arrive, so say so instead of waiting forever.
                state.Status = RunStatus.Failed;
                state.Error = $"Freshservice ticket #{run.WaitingTicketId} no longer exists, so this request cannot continue. Cancel it, or retry after restoring the ticket.";
                state.NewEvents.Add(new RunEvent(DateTime.Now, run.CurrentNodeId, "error", state.Error));
                if (await TrySaveAsync(run, state, ct)) moved++;
                continue;
            }
            ticket["id"] = (decimal)run.WaitingTicketId!.Value;
            var def = Json.ParseDefinition(run.DefinitionJson);
            var resumed = await (await EngineAsync(run, ct)).ResumeWithTicketEventAsync(def.Flow, state, ticket, ct);
            if (!resumed)
            {
                // Still waiting: remember that we looked, without disturbing anything else about the run. No
                // Version++ on purpose (queue #83): a webhook arriving for the same run at that moment must still win.
                run.LastPolledAt = nowUtc;
                await _db.SaveChangesAsync(ct);
                continue;
            }
            run.LastPolledAt = nowUtc;
            if (await TrySaveAsync(run, state, ct)) moved++;
        }
        return moved;
    }

    // ---- admin actions ---------------------------------------------------------------

    public async Task<ActionResult> RetryAsync(int runId, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null) return ActionResult.Fail("Request not found.");
        if (run.Status != RunStatus.Failed) return ActionResult.Fail("Only failed requests can be retried.");
        var def = Json.ParseDefinition(run.DefinitionJson);
        var state = await LoadAsync(run, ct);
        await (await EngineAsync(run, ct)).RetryAsync(def.Flow, state, ct);
        return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail("The request changed while retrying. Refresh and try again.");
    }

    public async Task<ActionResult> CancelAsync(int runId, string by, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null) return ActionResult.Fail("Request not found.");
        if (RunStatus.IsFinished(run.Status)) return ActionResult.Fail("This request has already finished.");

        var state = await LoadAsync(run, ct);
        state.Status = RunStatus.Cancelled;
        state.PendingApproval = null;
        state.WaitingTicketId = null;
        state.NewEvents.Add(new RunEvent(DateTime.Now, null, "cancelled", $"Cancelled by {by}."));
        return await TrySaveAsync(run, state, ct) ? new ActionResult(true, RunId: run.Id) : ActionResult.Fail("The request changed while cancelling. Refresh and try again.");
    }

    /// <summary>Queue #90: set while saving a cancellation whose own email already reached the requester.</summary>
    private bool _submitterAlreadyTold;

    /// <summary>Queue #90: the statuses "Cancel after approval" applies to (approvals before it are done or it has finished).</summary>
    public static bool CanCancelAfterApproval(string status) => status is RunStatus.WaitingTask or RunStatus.WaitingTicket or RunStatus.Completed;

    /// <summary>
    /// Queue #90 (feature review, Dec 5, 2026): "the trip is off" after approval. The requester or someone who
    /// manages the request cancels it with a reason; everyone who acted on it, anyone still asked, and anyone it
    /// was shared with is told. The record is kept (status Cancelled). A help desk ticket is left as it is and the
    /// message says so. The caller checks who may cancel.
    /// </summary>
    public async Task<ActionResult> CancelAfterApprovalAsync(int runId, string email, string name, string? reason, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        await _defs.FillAsync(_db, run, ct);
        if (run is null) return ActionResult.Fail("Request not found.");
        if (!CanCancelAfterApproval(run.Status)) return ActionResult.Fail("This request cannot be cancelled this way now. Refresh to see where it is.");
        reason = (reason ?? "").Trim();
        if (reason.Length == 0) return ActionResult.Fail("Say why it is being cancelled (for example “The conference was called off”).");
        if (reason.Length > 500) reason = reason[..500];
        var by = string.IsNullOrWhiteSpace(name) ? email : name;

        var tasks = await _db.ApprovalTasks.AsNoTracking().Where(t => t.RunId == run.Id).ToListAsync(ct);
        var told = tasks.SelectMany(t => t.Status == ApprovalStatus.Pending
                ? t.AssigneeList.Concat(t.StandInPairs.Select(p => p.StandIn)).Concat(t.EscalatedList)
                : t.ApprovedByList.Append(t.DecidedBy ?? ""))
            .Concat(run.SharedWith.Split(';', StringSplitOptions.RemoveEmptyEntries))
            .Append(run.SubmitterEmail)
            .Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Contains('@') && e != email.ToLowerInvariant()).Distinct().ToList();
        var ticketNote = run.TicketId is long ticket ? $" Help desk ticket #{ticket} was not changed: close it in Freshservice if it is no longer needed." : "";

        var state = await LoadAsync(run, ct);
        state.Status = RunStatus.Cancelled;
        state.PendingApproval = null;
        state.WaitingTicketId = null;
        state.NewEvents.Add(new RunEvent(DateTime.Now, null, "cancelled", $"Cancelled after approval by {by}: “{reason}”.{ticketNote}"));
        await NotifyAsync(run, told, $"Cancelled: {run.Label}",
            $"{by} cancelled this request after it was approved. Reason: {reason}{ticketNote} Anything arranged for it (purchase order, registration, booking) may need undoing.",
            $"/Requests/Detail/{run.Id}", ct,
            card: Card(run, "Cancelled", EmailTones.Grey, $"{run.Label} was cancelled",
                $"**{by}** cancelled this request after it was approved. Anything already arranged for it (a purchase order, a registration, a booking) may need undoing.{ticketNote}",
                "View request", "You got this because you approved, worked on or were sent this request.",
                notes: new[] { new EmailNote("Reason", reason) }));
        // The requester was just told (with the reason) above, or cancelled it themselves: no second "was cancelled" email.
        _submitterAlreadyTold = true;
        var saved = await TrySaveAsync(run, state, ct);
        _submitterAlreadyTold = false;
        if (!saved) return ActionResult.Fail("The request changed at the same moment. Refresh to see the latest.");
        _db.AuditEntries.Add(new AuditEntry { At = DateTime.UtcNow, ActorEmail = email, ActorName = name, Action = "request.cancelled-after-approval",
            Target = $"{run.WorkflowName} #{run.Id}", Detail = $"Submitted by {run.SubmitterName}. Reason: {reason}" });
        await _db.SaveChangesAsync(ct);
        return new ActionResult(true, RunId: run.Id);
    }

    /// <summary>Queue #94: at most this many requests in one group.</summary>
    public const int MaxGroupSize = 40;

    /// <summary>
    /// Queue #94 (feature review, Dec 5, 2026): links this request to request #<paramref name="otherId"/> (same trip,
    /// same purchase…), merging their groups. The caller checks the person may change <paramref name="runId"/>.
    /// Linking shows nothing new to anyone: a group lists only the requests each viewer may already open.
    /// </summary>
    public async Task<ActionResult> LinkGroupAsync(int runId, int otherId, string name, CancellationToken ct)
    {
        if (otherId == runId) return ActionResult.Fail("Enter the number of a different request.");
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        var other = await _db.Runs.FirstOrDefaultAsync(r => r.Id == otherId, ct);
        if (run is null) return ActionResult.Fail("Request not found.");
        // A test request, or one that does not exist, reads the same, so numbers reveal nothing.
        if (other is null || other.IsTest || run.IsTest) return ActionResult.Fail($"There is no request #{otherId} that can be linked.");
        if (run.GroupId is int g0 && g0 == other.GroupId) return ActionResult.Fail($"#{otherId} is already in this group.");
        var group = other.GroupId ?? run.GroupId ?? other.Id;
        var moving = new List<WorkflowRun> { run, other };
        foreach (var old in new[] { run.GroupId, other.GroupId }.OfType<int>().Distinct().Where(g => g != group))
            moving.AddRange(await _db.Runs.Where(r => r.GroupId == old).ToListAsync(ct));
        var size = await _db.Runs.CountAsync(r => r.GroupId == group, ct) + moving.Count(r => r.GroupId != group);
        if (size > MaxGroupSize) return ActionResult.Fail($"A group can hold at most {MaxGroupSize} requests.");
        var who = string.IsNullOrWhiteSpace(name) ? "someone" : name;
        foreach (var r in moving.DistinctBy(r => r.Id).Where(r => r.GroupId != group))
        {
            r.GroupId = group;
            r.Version++;
            r.UpdatedAt = DateTime.UtcNow;
        }
        _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow, Kind = "info", Message = $"{who} linked this request with #{other.Id} (group #{group})." });
        _db.RunEvents.Add(new RunEventRow { RunId = other.Id, At = DateTime.UtcNow, Kind = "info", Message = $"{who} linked request #{run.Id} with this one (group #{group})." });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return ActionResult.Fail(Raced); }
        return new ActionResult(true, RunId: run.Id);
    }

    /// <summary>Queue #94: takes this request out of its group. The caller checks the person may change it.</summary>
    public async Task<ActionResult> UnlinkGroupAsync(int runId, string name, CancellationToken ct)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run?.GroupId is not int group) return ActionResult.Fail("This request is not in a group.");
        run.GroupId = null;
        run.Version++;
        run.UpdatedAt = DateTime.UtcNow;
        _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = DateTime.UtcNow, Kind = "info", Message = $"{(string.IsNullOrWhiteSpace(name) ? "Someone" : name)} took this request out of group #{group}." });
        // A group of one is no group.
        var left = await _db.Runs.Where(r => r.GroupId == group && r.Id != run.Id).ToListAsync(ct);
        if (left.Count == 1) { left[0].GroupId = null; left[0].Version++; }
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return ActionResult.Fail(Raced); }
        return new ActionResult(true, RunId: run.Id);
    }

    // ---- Freshservice webhook --------------------------------------------------------

    /// <summary>
    /// Handles a ticket event: resumes runs waiting on that ticket and starts ticket-triggered workflows.
    /// Returns a short description of what happened, for the webhook log.
    /// </summary>
    public async Task<string> HandleTicketEventAsync(Dictionary<string, object?> payload, CancellationToken ct)
    {
        var ticket = payload.GetValueOrDefault("ticket") as Dictionary<string, object?> ?? Values.NewDict();
        var ticketId = ParseTicketId(ticket.GetValueOrDefault("id"));
        if (ticketId is null) return "Ignored: the payload has no ticket.id.";

        // Placeholders in Freshservice webhooks give display values ("Closed", "INC-12"); the API gives
        // the numeric fields formulas expect. Prefer the API copy and keep any extra payload fields.
        var merged = Values.NewDict();
        foreach (var kv in ticket) merged[kv.Key] = kv.Value;
        if (_freshservice.IsLive)
        {
            try
            {
                var fresh = await _freshservice.GetTicketAsync(ticketId.Value, ct);
                if (fresh is not null) foreach (var kv in fresh) merged[kv.Key] = kv.Value;
            }
            catch (Exception ex) when (ex is FreshserviceException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _log.LogWarning(ex, "Could not refresh ticket {TicketId} from Freshservice; using webhook payload only", ticketId);
            }
        }
        merged["id"] = (decimal)ticketId.Value;

        var resumed = 0;
        // Test requests wait on pretend tickets, so a real ticket's event never moves one on.
        var waiting = await _db.Runs.Where(r => !r.IsTest && r.Status == RunStatus.WaitingTicket && r.WaitingTicketId == ticketId).ToListAsync(ct);
        await _defs.FillAsync(_db, waiting, ct);
        foreach (var run in waiting)
        {
            var def = Json.ParseDefinition(run.DefinitionJson);
            var state = await LoadAsync(run, ct);
            if (payload.TryGetValue("event", out var ev)) state.Context["event"] = ev;
            var moved = await (await EngineAsync(run, ct)).ResumeWithTicketEventAsync(def.Flow, state, merged, ct);
            if (await TrySaveAsync(run, state, ct) && moved) resumed++;
        }

        var started = 0;
        var candidates = await _db.Workflows
            .Where(w => w.PublishedJson != null && w.IsEnabled && w.TriggerType == TriggerTypes.Ticket).ToListAsync(ct);
        foreach (var workflow in candidates)
        {
            var def = Json.ParseDefinition(workflow.PublishedJson!);
            var context = Values.NewDict();
            foreach (var kv in payload) if (!DefinitionValidator.Reserved.Contains(kv.Key) || kv.Key.Equals("event", StringComparison.OrdinalIgnoreCase)) context[kv.Key] = kv.Value;
            context["ticket"] = merged;

            if (!string.IsNullOrWhiteSpace(def.Trigger.Condition))
            {
                try
                {
                    if (!Values.ToBool(Formula.Evaluate(def.Trigger.Condition, new Scope(context)))) continue;
                }
                catch (ExpressionException ex)
                {
                    _log.LogWarning("Trigger condition of workflow {Id} failed: {Message}", workflow.Id, ex.Message);
                    continue;
                }
            }

            // One run per ticket per workflow: without this, a workflow that updates the ticket it was
            // triggered by would re-trigger itself through the webhook forever.
            if (await _db.Runs.AnyAsync(r => r.WorkflowId == workflow.Id && r.TriggerTicketId == ticketId, ct)) continue;

            var run = NewRun(workflow, "", "Freshservice");
            run.TriggerTicketId = ticketId;
            run.TicketId = ticketId;
            await StartAsync(run, def, context, ct);
            started++;
        }

        return $"Ticket #{ticketId}: resumed {resumed} waiting request(s), started {started} workflow(s).";
    }

    public static long? ParseTicketId(object? value)
    {
        if (value is decimal d && d > 0 && d == Math.Floor(d) && d < long.MaxValue) return (long)d;
        // Display IDs look like "INC-123" or "SR-45".
        var digits = new string(Values.ToText(value).Where(char.IsDigit).ToArray());
        return digits.Length is > 0 and <= 18 && long.TryParse(digits, out var id) && id > 0 ? id : null;
    }

    // ---- persistence -----------------------------------------------------------------

    /// <summary>Loads a request's state, with its students' details put back from the roster for the steps to use.</summary>
    private async Task<RunState> LoadAsync(WorkflowRun run, CancellationToken ct)
    {
        var state = Load(run);
        await Students.RestoreAsync(Json.ParseDefinition(run.DefinitionJson), state.Context, ct);
        return state;
    }

    private StudentAnswers Students => _students ??= new StudentAnswers(_roster ?? new NoStudentRoster(), _calendar);
    private StudentAnswers? _students;

    /// <summary>What is written to the database: student fields keep only the student number.</summary>
    private static string Stored(WorkflowRun run, Dictionary<string, object?> context)
    {
        var copy = new Dictionary<string, object?>(context, StringComparer.OrdinalIgnoreCase);
        StudentData.Minimize(Json.ParseDefinition(run.DefinitionJson), copy);
        return Json.Serialize(copy);
    }

    private static RunState Load(WorkflowRun run) => new()
    {
        PrivateKeys = StudentData.KeysOf(Json.ParseDefinition(run.DefinitionJson)),
        Status = run.Status,
        CurrentNodeId = run.CurrentNodeId,
        Context = Json.ToValues(run.ContextJson),
        WaitingTicketId = run.WaitingTicketId,
        Error = run.Error,
    };

    /// <summary>The approved line's name and title, from the staff list (else the person's Greenlight name).</summary>
    private async Task FillApproverAsync(FrozenMemo memo, CancellationToken ct)
    {
        if (memo.Approved is not { Email.Length: > 0 } line) return;
        if (_staff is not null && await _staff.FindAsync(line.Email, ct) is { } person)
        {
            if (person.Name.Length > 0) line.Name = PersonName.Tidy(person.Name);
            line.Title = person.Title;
            return;
        }
        var known = await _db.Users.AsNoTracking().Where(u => u.Email == line.Email).Select(u => u.Name).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(known)) line.Name = PersonName.Tidy(known);
        else if (line.Name.Length == 0) line.Name = line.Email;
    }

    /// <summary>
    /// Queue #66: a memo whose approved line names a later step (memo → checked → approved) gets the approver's name,
    /// title and date once they approve, and only then goes to the form's PDF folder. If the request completes without
    /// that approval, the memo is saved with the line blank; a rejected request saves none.
    /// </summary>
    private async Task<DateTime> FillLateApprovalsAsync(WorkflowRun run, RunState state, DateTime at, CancellationToken ct)
    {
        var open = await _db.RunMemos.Where(m => m.RunId == run.Id && m.Status != RunMemoStatus.Replaced).ToListAsync(ct);
        if (open.Count == 0) return at;
        var flow = Json.ParseDefinition(run.DefinitionJson).Flow;
        foreach (var row in open)
        {
            var memo = System.Text.Json.JsonSerializer.Deserialize<FrozenMemo>(row.ContentJson, Json.Options) ?? new FrozenMemo();
            if (!Memos.WaitsForApproval(memo)) continue;
            if (Memos.FindApproval(memo.Approved!.Ref, flow, state.Context) is { } found)
            {
                found.Label = memo.Approved.Label;
                found.Ref = memo.Approved.Ref;
                memo.Approved = found;
                await FillApproverAsync(memo, ct);
                row.ContentJson = Json.Serialize(memo);
                _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = at = at.AddTicks(1), Kind = "info",
                    Message = $"{row.Title}: the “{memo.Approved.Label.TrimEnd(':')}” line was filled in ({memo.Approved.Name})." });
                if (row.Status == RunMemoStatus.Final) EnqueueMemoPdf(run, row, at = at.AddTicks(1));
            }
            else if (state.Status == RunStatus.Completed && row.Status == RunMemoStatus.Final
                     && !await _db.PdfExports.AnyAsync(x => x.MemoId == row.Id, ct))
                EnqueueMemoPdf(run, row, at = at.AddTicks(1));
        }
        return at;
    }

    /// <summary>Queue #65: TO/FROM lines from the staff list — "Name, Title" for each person (else their Greenlight name, else the address).</summary>
    private async Task FillPeopleLinesAsync(FrozenMemo memo, CancellationToken ct)
    {
        foreach (var line in memo.Header.Where(l => l.Emails is { Count: > 0 }))
        {
            var shown = new List<string>();
            foreach (var email in line.Emails!)
            {
                var address = email.Trim().ToLowerInvariant();
                if (_staff is not null && await _staff.FindAsync(address, ct) is { } person && (person.Name.Length > 0 || person.Title.Length > 0))
                {
                    shown.Add(Memos.PersonLine(PersonName.Tidy(person.Name), person.Title));
                    continue;
                }
                var known = await _db.Users.AsNoTracking().Where(u => u.Email == address).Select(u => u.Name).FirstOrDefaultAsync(ct);
                shown.Add(string.IsNullOrWhiteSpace(known) ? address : PersonName.Tidy(known));
            }
            line.Parts = new List<MemoPart> { new() { T = string.Join("; ", shown) } };
        }
    }

    /// <summary>A final memo goes to the form's network folder too, when it has one (queue #58).</summary>
    private void EnqueueMemoPdf(WorkflowRun run, RunMemo memo, DateTime at)
    {
        var events = new List<RunEventRow>();
        PdfExportService.EnqueueMemo(_db, run, Json.ParseDefinition(run.DefinitionJson).Form, memo, events);
        foreach (var e in events) { e.At = at; _db.RunEvents.Add(e); }
    }

    private async Task<bool> TrySaveAsync(WorkflowRun run, RunState state, CancellationToken ct)
    {
        try
        {
            await SaveAsync(run, state, ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _log.LogWarning("Run {RunId} was changed concurrently; discarding this update", run.Id);
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>Stand-ins named by approvers who are away today. Never the requester, and never someone already asked.</summary>
    private async Task<List<(string StandIn, string For)>> StandInsForAsync(IReadOnlyCollection<string> approvers, string submitterEmail, CancellationToken ct)
    {
        var today = DateTime.Now.Date;
        var active = await _db.Delegations.AsNoTracking()
            .Where(d => approvers.Contains(d.FromEmail) && d.StartsOn <= today && d.EndsOn >= today).ToListAsync(ct);
        return active.Where(d => d.ToEmail != submitterEmail && !approvers.Contains(d.ToEmail))
            .GroupBy(d => d.FromEmail).Select(g => (g.First().ToEmail, g.Key)).ToList();
    }

    private async Task SaveAsync(WorkflowRun run, RunState state, CancellationToken ct)
    {
        var statusBefore = run.Status;
        var link = $"/Requests/Detail/{run.Id}";
        var label = run.Label;
        run.Status = state.Status;
        run.CurrentNodeId = state.CurrentNodeId;
        run.ContextJson = Stored(run, state.Context);
        // Kept after the wait ends (every lookup also checks Status == WaitingTicket): a finished request
        // that once waited on its ticket reads "Completed"; one that only opened a ticket reads "Submitted".
        run.WaitingTicketId = state.Status == RunStatus.WaitingTicket ? state.WaitingTicketId : run.WaitingTicketId;
        run.Error = state.Status == RunStatus.Failed ? state.Error : null;
        run.UpdatedAt = DateTime.UtcNow;
        run.Version++;
        if (state.Context.GetValueOrDefault("ticket") is Dictionary<string, object?> ticket && ParseTicketId(ticket.GetValueOrDefault("id")) is long ticketId)
            run.TicketId = ticketId;

        var at = DateTime.UtcNow;
        foreach (var e in state.NewEvents)
        {
            // Keep insertion order stable even when several events share a timestamp.
            at = at.AddTicks(1);
            _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = at, NodeId = e.NodeId, Kind = e.Kind, Message = e.Message });
        }
        state.NewEvents.Clear();

        // The database filter can return a tracked task that was just decided in memory, so filter again.
        var pending = (await _db.ApprovalTasks.Where(t => t.RunId == run.Id && t.Status == ApprovalStatus.Pending).ToListAsync(ct))
            .Where(t => t.Status == ApprovalStatus.Pending).ToList();
        if (RunStatus.IsWaitingOnPeople(state.Status) && state.PendingApproval is { } approval)
        {
            var isTask = approval.Kind == TaskKinds.Task;
            if (!pending.Any(t => t.NodeId == approval.NodeId))
            {
                if (run.IsTest)
                {
                    // Queue #28: the tester is asked instead; the timeline records who really would have been.
                    var would = approval.Assignees.Count == 0 ? "nobody (check the step's approvers)" : string.Join(", ", approval.Assignees);
                    _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = at = at.AddTicks(1), NodeId = approval.NodeId, Kind = "info",
                        Message = $"Test: “{approval.Title}” would ask {would}" +
                                  (approval.EscalateTo.Count > 0 ? $", escalating to {string.Join(", ", approval.EscalateTo)}" : "") + ". It is asked of you instead." });
                    approval.Assignees = new List<string> { run.SubmitterEmail };
                    approval.EscalateTo = new List<string>();
                    approval.DueNotify = new List<string>();
                }
                var created = new ApprovalTask
                {
                    RunId = run.Id,
                    NodeId = approval.NodeId,
                    Kind = isTask ? TaskKinds.Task : TaskKinds.Approval,
                    Title = approval.Title.Length > 300 ? approval.Title[..300] : approval.Title,
                    Instructions = approval.Instructions,
                    Assignees = ApprovalTask.Pack(approval.Assignees),
                    Rule = ApprovalRules.Normalize(approval.Rule),
                    Position = approval.Position,
                    RemindDays = approval.RemindDays,
                    EscalateDays = approval.EscalateDays,
                    EscalateTo = approval.EscalateTo.Count == 0 ? "" : ApprovalTask.Pack(approval.EscalateTo),
                    DueOn = approval.DueOn,
                    DueNotify = approval.DueNotify.Count == 0 ? "" : ApprovalTask.Pack(approval.DueNotify),
                    CreatedAt = DateTime.UtcNow,
                };
                // Approvers who are away today have named someone to decide for them.
                var standIns = run.IsTest ? new() : await StandInsForAsync(approval.Assignees, run.SubmitterEmail, ct);
                if (standIns.Count > 0)
                {
                    created.StandIns = ";" + string.Join(";", standIns.Select(p => $"{p.StandIn}={p.For}")) + ";";
                    created.RebuildExtra();
                    foreach (var (standIn, original) in standIns)
                        _db.RunEvents.Add(new RunEventRow { RunId = run.Id, At = at = at.AddTicks(1), NodeId = approval.NodeId, Kind = "info", Message = $"{original} is away, so {standIn} can decide in their place." });
                }
                _db.ApprovalTasks.Add(created);
                var standInEmails = standIns.Select(p => p.StandIn).ToList();
                var from = string.IsNullOrEmpty(run.SubmitterName) ? "A request" : run.SubmitterName + "’s request";
                await NotifyAsync(run, approval.Assignees.Concat(standInEmails), isTask ? $"Task for you: {label}" : $"Approval needed: {label}",
                    $"{from} is waiting for {(isTask ? "you to complete" : "your decision")}: {StepText(approval.Title, approval.Position)}." +
                    (approval.Instructions.Length > 0 ? "\n\n" + approval.Instructions : ""), link, ct,
                    card: Card(run, isTask ? "Task for you" : "Approval needed", EmailTones.Blue,
                        isTask ? $"{label} has a task for you" : $"{label} needs your decision",
                        isTask ? $"**{from}** is waiting for you to complete a step."
                               : $"**{from}** is waiting for your decision. Nothing happens until you approve, send it back, or reject it.",
                        isTask ? "Open task" : "Review and decide",
                        "You got this because this step asks you (or someone you are standing in for).",
                        new[] { new EmailRow("Your step", StepText(approval.Title, approval.Position)) },
                        new[] { new EmailNote("Instructions for this step", approval.Instructions) }));
            }
        }
        else if (!RunStatus.IsWaitingOnPeople(state.Status))
        {
            // The run moved on (cancelled, failed elsewhere…): nothing should stay in anyone's inbox.
            foreach (var t in pending) t.Status = ApprovalStatus.Cancelled;
        }

        // Queue #66: memos made before the step their approved line names was approved are filled in now.
        at = await FillLateApprovalsAsync(run, state, at, ct);

        // Memos from "Make memo" steps (queue #58): a newer memo from the same step replaces the earlier one.
        foreach (var memo in state.NewMemos)
        {
            await FillApproverAsync(memo, ct);
            await FillPeopleLinesAsync(memo, ct);
            foreach (var old in await _db.RunMemos.Where(m => m.RunId == run.Id && m.NodeId == memo.NodeId && m.Status != RunMemoStatus.Replaced).ToListAsync(ct))
                old.Status = RunMemoStatus.Replaced;
            var row = new RunMemo
            {
                RunId = run.Id, NodeId = memo.NodeId, Title = memo.Title.Length > 300 ? memo.Title[..300] : memo.Title,
                ContentJson = Json.Serialize(memo), Status = memo.Draft ? RunMemoStatus.Draft : RunMemoStatus.Final, CreatedAt = DateTime.UtcNow,
            };
            _db.RunMemos.Add(row);
            // Queue #66: a memo waiting for its approved line is saved as a PDF once it is filled in.
            if (!memo.Draft && (!Memos.WaitsForApproval(memo) || state.Status == RunStatus.Completed)) EnqueueMemoPdf(run, row, at = at.AddTicks(1));
        }
        state.NewMemos.Clear();

        // Messages from "Send notification" steps.
        foreach (var group in state.NewNotifications.GroupBy(n => (n.Title, n.Body)))
        {
            // The email links to the request, so the people told can open it (queue #50).
            if (!run.IsTest) run.ShareWith(group.Select(n => n.Email));
            await NotifyAsync(run, group.Select(n => n.Email), group.Key.Title, group.Key.Body, link, ct);
        }
        state.NewNotifications.Clear();

        // Tell the people who are waiting on the outcome.
        if (state.Status != statusBefore)
        {
            var submitter = new[] { run.SubmitterEmail };
            var decision = state.Context.GetValueOrDefault("approval") as Dictionary<string, object?>;
            var comment = Values.ToText(decision?.GetValueOrDefault("comment"));
            switch (state.Status)
            {
                case RunStatus.Completed:
                    await NotifyAsync(run, submitter, $"Completed: {label}", "Your request has been completed.", link, ct,
                        card: Card(run, "Completed", EmailTones.Green, "Your request is complete", "Good news: every step is done.", "View request", WhySubmitter,
                            run.TicketId is long ticketNo ? new[] { new EmailRow("Help desk ticket", "#" + ticketNo) } : null));
                    await NotifyWhenDoneAsync(run, link, ct);
                    // Queue #51: a PDF for the document repository, saved in the background.
                    var pdfEvents = new List<RunEventRow>();
                    PdfExportService.Enqueue(_db, run, Json.ParseDefinition(run.DefinitionJson).Form, pdfEvents);
                    foreach (var e in pdfEvents) { e.At = DateTime.UtcNow.AddTicks(2000); _db.RunEvents.Add(e); }
                    break;
                case RunStatus.Rejected:
                    await NotifyAsync(run, submitter, $"Not approved: {label}",
                        $"Your request was not approved{(decision is null ? "" : " by " + Values.ToText(decision.GetValueOrDefault("by")))}." +
                        (comment.Length > 0 ? $"\n\nComment: {comment}" : ""), link, ct,
                        card: Card(run, "Not approved", EmailTones.Red, "Your request was not approved",
                            decision is null ? "Your request was not approved. You can start a new one any time."
                                             : $"**{Values.ToText(decision.GetValueOrDefault("by"))}** decided not to approve this request. You can start a new one any time.",
                            "View request", WhySubmitter, notes: new[] { new EmailNote("Reason", comment, EmailTones.Red) }));
                    break;
                case RunStatus.Cancelled when _submitterAlreadyTold:
                    break;
                case RunStatus.Cancelled:
                    await NotifyAsync(run, submitter, $"Cancelled: {label}", "Your request was cancelled.", link, ct,
                        card: Card(run, "Cancelled", EmailTones.Grey, "Your request was cancelled", "This request was cancelled, so no one needs to act on it.", "View request", WhySubmitter));
                    break;
                case RunStatus.Failed:
                    await NotifyAsync(run, await _notifications.AdminEmailsAsync(ct), $"Needs attention: {label}",
                        $"This request stopped because of a problem and needs someone to look at it.\n\n{state.Error}", link, ct,
                        card: Card(run, "Needs attention", EmailTones.Red, $"{label} stopped because of a problem",
                            "This request stopped and needs someone to look at it. The request page shows what happened and lets an admin retry it.",
                            "Open request", "You got this because you are a Greenlight admin.",
                            notes: new[] { new EmailNote("Problem", state.Error ?? "", EmailTones.Red) }));
                    break;
            }
        }

        await _db.SaveChangesAsync(ct);
    }
}
