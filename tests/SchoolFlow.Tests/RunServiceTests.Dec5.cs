using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core.Workflows;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Tests;

/// <summary>Queue #88–#94 (Dec 5, 2026, from the whole-app feature review).</summary>
public sealed partial class RunServiceTests
{
    [Fact]
    public async Task CancelAfterApproval_NeedsAReason_TellsThePeopleInvolved_AndKeepsTheRecord()
    {
        var waiting = await SubmitTripAsync("Science");
        var approved = await SubmitTripAsync("Science");
        await DecideAsync(approved, "principal@example.org");
        await using var db = Db();
        var status = (await db.Runs.AsNoTracking().SingleAsync(r => r.Id == approved)).Status;
        Assert.True(RunService.CanCancelAfterApproval(status), status);

        Assert.False((await Service(db).CancelAfterApprovalAsync(waiting, "t@school.org", "T Teacher", "Called off", default)).Ok);  // still waiting: Withdraw instead
        Assert.False((await Service(db).CancelAfterApprovalAsync(approved, "t@school.org", "T Teacher", "  ", default)).Ok);       // no reason
        Assert.True((await Service(db).CancelAfterApprovalAsync(approved, "t@school.org", "T Teacher", "The museum closed", default)).Ok);
        Assert.False((await Service(db).CancelAfterApprovalAsync(approved, "t@school.org", "T Teacher", "Again", default)).Ok);    // already cancelled

        await using var check = Db();
        Assert.Equal(RunStatus.Cancelled, (await check.Runs.SingleAsync(r => r.Id == approved)).Status);
        Assert.Contains(await check.Notifications.Where(n => n.UserEmail == "principal@example.org").ToListAsync(),
            n => n.Title.StartsWith("Cancelled") && n.Body.Contains("The museum closed"));
        Assert.DoesNotContain(await check.Notifications.Where(n => n.UserEmail == "t@school.org").ToListAsync(), n => n.Title.StartsWith("Cancelled"));
        Assert.Contains(await check.RunEvents.Where(e => e.RunId == approved).ToListAsync(), e => e.Message.Contains("Cancelled after approval by T Teacher") && e.Message.Contains("The museum closed"));
        Assert.Contains(await check.AuditEntries.ToListAsync(), a => a.Action == "request.cancelled-after-approval");
        Assert.Equal(0, await check.ApprovalTasks.CountAsync(t => t.RunId == approved && t.Status == ApprovalStatus.Pending));
    }

    [Fact]
    public async Task Groups_LinkAndMerge_UnlinkLeavesNoGroupOfOne_AndTestRequestsCannotJoin()
    {
        var a = await SubmitTripAsync("Science");
        var b = await SubmitTripAsync("Science");
        var c = await SubmitTripAsync("Science");
        await using (var db = Db())
        {
            Assert.True((await Service(db).LinkGroupAsync(b, a, "T Teacher", default)).Ok);
            Assert.False((await Service(db).LinkGroupAsync(b, a, "T Teacher", default)).Ok);     // already together
            Assert.True((await Service(db).LinkGroupAsync(c, b, "T Teacher", default)).Ok);
            Assert.False((await Service(db).LinkGroupAsync(c, 99999, "T Teacher", default)).Ok);  // no such request
            Assert.False((await Service(db).LinkGroupAsync(c, c, "T Teacher", default)).Ok);
        }
        await using (var check = Db())
        {
            var groups = await check.Runs.Where(r => r.Id == a || r.Id == b || r.Id == c).Select(r => r.GroupId).ToListAsync();
            Assert.All(groups, g => Assert.Equal(a, g));
            Assert.Contains(await check.RunEvents.Where(e => e.RunId == a).ToListAsync(), e => e.Message.Contains($"linked request #{b}"));
        }
        await using (var db = Db())
        {
            Assert.True((await Service(db).UnlinkGroupAsync(c, "T Teacher", default)).Ok);
            Assert.True((await Service(db).UnlinkGroupAsync(b, "T Teacher", default)).Ok);       // a would be alone: group ends
            Assert.False((await Service(db).UnlinkGroupAsync(b, "T Teacher", default)).Ok);
            var test = await db.Runs.SingleAsync(r => r.Id == c);
            test.IsTest = true;
            await db.SaveChangesAsync();
            Assert.False((await Service(db).LinkGroupAsync(a, c, "T Teacher", default)).Ok);
        }
        await using (var check = Db())
            Assert.Equal(0, await check.Runs.CountAsync(r => r.GroupId != null));
    }

    [Fact]
    public async Task ReplacePerson_HandsOverWaitingSteps_TeamsDepartmentsAndChains_AndListsWorkflows()
    {
        var runId = await SubmitTripAsync("Science");
        await using (var db = Db())
        {
            db.Teams.Add(new Team { Name = "Office", Members = ApprovalTask.Pack(new[] { "principal@example.org", "clerk@school.org" }), UpdatedAt = DateTime.UtcNow });
            db.ApprovalChains.Add(new ApprovalChainTemplate { Name = "Trips", StepsJson = "[{\"approvers\":[\"principal@example.org\"]}]", UpdatedAt = DateTime.UtcNow });
            db.Delegations.Add(new Delegation { FromEmail = "principal@example.org", ToEmail = "clerk@school.org", StartsOn = DateTime.Today, EndsOn = DateTime.Today.AddDays(3) });
            var workflow = await db.Workflows.FirstAsync();
            workflow.DraftJson = "{\"note\":\"ask principal@example.org\"," + workflow.DraftJson.TrimStart()[1..];
            await db.SaveChangesAsync();
        }
        await using (var db = Db())
        {
            var replace = new PersonReplace(db, Service(db));
            var found = await replace.FindAsync("Principal@Example.org", default);
            Assert.True(found.Waiting.Count == 1, string.Join(" / ", found.Waiting.Select(w => w.Name)));
            Assert.Contains(found.Teams, t => t.Name == "Office");
            Assert.Contains(found.Departments, d => d.Name == "Science");
            Assert.Single(found.Chains);
            Assert.Single(found.StandIns);
            Assert.NotEmpty(found.Workflows);

            var done = await replace.ReplaceAsync("principal@example.org", "newhead@school.org", "admin@school.org", "Admin", Array.Empty<string>(), default);
            Assert.Equal(1, done.Handed);
            Assert.Empty(done.Problems);
        }
        await using var check = Db();
        var task = await check.ApprovalTasks.SingleAsync(t => t.RunId == runId && t.Status == ApprovalStatus.Pending);
        Assert.True(task.IsAssignedTo("newhead@school.org"));
        Assert.False(task.IsAssignedTo("principal@example.org"));
        Assert.Equal(new[] { "newhead@school.org", "clerk@school.org" }, (await check.Teams.SingleAsync(t => t.Name == "Office")).MemberList.ToArray());
        Assert.Contains("newhead@school.org", (await check.Departments.SingleAsync(d => d.Name == "Science")).FinalApproverList);
        Assert.Contains("newhead@school.org", (await check.ApprovalChains.SingleAsync()).StepsJson);
        Assert.Equal(0, await check.Delegations.CountAsync());
        Assert.Contains(await check.AuditEntries.ToListAsync(), a => a.Action == "person.replaced" && a.Target == "principal@example.org");
        Assert.Contains(await check.Notifications.Where(n => n.UserEmail == "newhead@school.org").ToListAsync(), n => n.Title.StartsWith("Approval needed"));
        // Workflows are only listed, never edited here.
        Assert.Contains("principal@example.org", (await check.Workflows.FirstAsync()).DraftJson);
    }

    [Fact]
    public async Task Search_FindsByNumberOrWords_WithinTheGivenList()
    {
        var a = await SubmitTripAsync("Science");
        var b = await SubmitTripAsync("Science", email: "optout@school.org");
        await using var db = Db();
        (await db.Runs.SingleAsync(r => r.Id == a)).Title = "Museum 50% day";
        await db.SaveChangesAsync();
        var all = db.Runs.AsNoTracking();
        Assert.Equal(new[] { b }, await SchoolFlow.Web.Pages.Requests.IndexModel.ApplySearch(all, "#" + b).Select(r => r.Id).ToArrayAsync());
        Assert.Equal(new[] { a }, await SchoolFlow.Web.Pages.Requests.IndexModel.ApplySearch(all, "museum 50%").Select(r => r.Id).ToArrayAsync());
        Assert.Empty(await SchoolFlow.Web.Pages.Requests.IndexModel.ApplySearch(all, "museum 5_").ToListAsync());   // wildcards typed are literal
        Assert.Equal(new[] { b }, await SchoolFlow.Web.Pages.Requests.IndexModel.ApplySearch(all, "optout").Select(r => r.Id).ToArrayAsync());
        // Only within the list it is given (the person's own requests here).
        var mine = all.Where(r => r.SubmitterEmail == "t@school.org");
        Assert.Empty(await SchoolFlow.Web.Pages.Requests.IndexModel.ApplySearch(mine, "optout").ToListAsync());
    }

    [Theory]
    [InlineData("2026-12-05", "sy", "2026-07-01", "2026–27")]
    [InlineData("2027-06-30", "sy", "2026-07-01", "2026–27")]
    [InlineData("2027-07-01", "sy", "2027-07-01", "2027–28")]
    [InlineData("2026-12-05", "lsy", "2025-07-01", "2025–26")]
    public void SchoolYear_RunsJulyToJune(string today, string period, string start, string label)
    {
        var range = SchoolYear.Range(period, DateTime.Parse(today));
        Assert.NotNull(range);
        Assert.Equal(DateTime.Parse(start).ToUniversalTime(), range!.Value.FromUtc);
        Assert.Equal(DateTime.Parse(start).AddYears(1).ToUniversalTime(), range.Value.ToUtc);
        Assert.Equal(label, range.Value.Label);
        Assert.Null(SchoolYear.Range("90", DateTime.Parse(today)));
    }
}
