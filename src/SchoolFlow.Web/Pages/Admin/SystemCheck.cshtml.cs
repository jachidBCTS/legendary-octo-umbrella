using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core.Freshservice;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages.Admin;

/// <summary>
/// Queue #23/#24 (Nov 29, 2026): one page with a light for each outside connection and each background job.
/// Opening the page shows the settings and the jobs (nothing is contacted); "Run the checks" makes one
/// small, read-only call to each connection. Nothing is sent or changed by a check.
/// </summary>
public class SystemCheckModel : PageModel
{
    private static readonly TimeSpan EachCheckTimeout = TimeSpan.FromSeconds(15);
    private readonly IServiceProvider _services;
    private readonly IConfiguration _config;

    public SystemCheckModel(IServiceProvider services, IConfiguration config)
    {
        _services = services;
        _config = config;
    }

    /// <summary>ok = green, warn = amber, bad = red, off = grey (not set up, on purpose or not yet).</summary>
    public sealed record Light(string Name, string State, string Text, string? Fix = null);

    public List<Light> Connections { get; private set; } = new();
    public List<(JobHeartbeats.Job Job, Light Light, JobHeartbeats.Beat? Last)> Jobs { get; private set; } = new();
    public bool Ran { get; private set; }
    public DateTime StartedUtc { get; private set; }

    /// <summary>Queue #93: reminders for the new school year (and #88's staff-list check after "Run the checks").</summary>
    public List<Light> Year { get; private set; } = new();

    public async Task OnGetAsync(CancellationToken ct)
    {
        Connections = Settings();
        LoadJobs();
        Year = await YearAsync(checkStaff: false, ct);
    }

    public async Task OnPostAsync(CancellationToken ct)
    {
        Ran = true;
        var checks = new List<Task<Light>>
        {
            Run("Database", DatabaseAsync, ct),
            Run("Freshservice (help desk)", FreshserviceAsync, ct),
            Run("Email (Microsoft 365)", EmailAsync, ct),
            Run("GSA per diem rates", GsaAsync, ct),
            Run(StateName, StateDeptAsync, ct),
            Run("Address suggestions", AddressesAsync, ct),
            Run("Student roster", StudentsAsync, ct),
            Run("Staff list", StaffAsync, ct),
            Run("Saving PDFs to network folders", PdfSavingAsync, ct),
        };
        Connections = (await Task.WhenAll(checks)).ToList();
        Connections.AddRange(Settings().Where(l => l.Name is "Sign-in (Microsoft Entra)" or "Database alert email" or "Ticket events (webhook)"));
        LoadJobs();
        Year = await YearAsync(checkStaff: true, ct);
    }

    /// <summary>
    /// Queue #93 (feature review, Dec 5, 2026): things that go out of date with the school year (July–June).
    /// Database only. Teams and letterheads are flagged in July–September, when staffing and boards change.
    /// With <paramref name="checkStaff"/> (#88), people named in teams, departments, chains and workflows who are
    /// not on the staff list are listed (one lookup each, at most 200).
    /// </summary>
    private async Task<List<Light>> YearAsync(bool checkStaff, CancellationToken ct)
    {
        var db = _services.GetRequiredService<AppDbContext>();
        var today = DateTime.Now.Date;
        var start = SchoolYear.StartOf(today);
        var lights = new List<Light>();
        var startOfYear = today.Month is >= 7 and <= 9;

        // School calendar: this year's closed days, and next year's from April on.
        var thisYear = await db.ClosedDays.AsNoTracking().CountAsync(d => d.Date >= start && d.Date < start.AddYears(1), ct);
        var nextYear = await db.ClosedDays.AsNoTracking().CountAsync(d => d.Date >= start.AddYears(1) && d.Date < start.AddYears(2), ct);
        const string calendarFix = "Admin → School Calendar: add the holidays and breaks from the district calendar.";
        lights.Add(thisYear == 0
            ? new Light("School calendar", "warn", $"No closed days for {SchoolYear.Label(start)}: reminders, escalation and due dates count holidays and breaks as school days.", calendarFix)
            : today.Month is >= 4 and < 7 && nextYear == 0
                ? new Light("School calendar", "warn", $"{thisYear} closed days for {SchoolYear.Label(start)}, but none yet for {SchoolYear.Label(start.AddYears(1))}.", calendarFix)
                : new Light("School calendar", "ok", $"{thisYear} closed days for {SchoolYear.Label(start)}" + (nextYear > 0 ? $", {nextYear} for {SchoolYear.Label(start.AddYears(1))}." : ".")));

        // Rates: federal per diem rates change each October 1.
        var federalYear = new DateTime(today.Month >= 10 ? today.Year : today.Year - 1, 10, 1);
        var rates = await db.Rates.AsNoTracking().OrderBy(r => r.Label).ToListAsync(ct);
        var stale = rates.Where(r => Ui.Local(r.UpdatedAt) < federalYear).Select(r => r.Label.Length > 0 ? r.Label : r.Key).ToList();
        lights.Add(rates.Count == 0 ? new Light("Rates", "off", "No rates are set.")
            : stale.Count == 0 ? new Light("Rates", "ok", $"Every rate was checked or changed since {federalYear:MMM d, yyyy}.")
            : new Light("Rates", "warn", $"Not changed since before {federalYear:MMM d, yyyy}, when federal per diem rates change: {Few(stale)}.",
                "Admin → Rates: check each one against this year's figures and save it (saving an unchanged rate marks it checked)."));

        // Teams and letterheads: staffing and boards change over the summer.
        var teams = await db.Teams.AsNoTracking().OrderBy(t => t.Name).Select(t => new { t.Name, t.UpdatedAt }).ToListAsync(ct);
        var oldTeams = teams.Where(t => Ui.Local(t.UpdatedAt) < start).Select(t => t.Name).ToList();
        lights.Add(teams.Count == 0 ? new Light("Teams", "off", "No teams yet.")
            : oldTeams.Count == 0 ? new Light("Teams", "ok", $"Every team was changed in {SchoolYear.Label(start)}.")
            : new Light("Teams", startOfYear ? "warn" : "ok", $"Not changed since before July 1: {Few(oldTeams)}.",
                startOfYear ? "Admin → Teams: check the members after this year's staffing changes (or use Admin → Replace a Person)." : null));
        var heads = await db.Letterheads.AsNoTracking().OrderBy(l => l.Name).Select(l => new { l.Name, l.UpdatedAt }).ToListAsync(ct);
        var oldHeads = heads.Where(l => Ui.Local(l.UpdatedAt) < start).Select(l => l.Name).ToList();
        lights.Add(heads.Count == 0 ? new Light("Letterheads", "off", "No letterheads uploaded.")
            : oldHeads.Count == 0 ? new Light("Letterheads", "ok", $"Every letterhead was updated in {SchoolYear.Label(start)}.")
            : new Light("Letterheads", startOfYear ? "warn" : "ok", $"Not updated since before July 1: {Few(oldHeads)}.",
                startOfYear ? "Admin → Letterheads: check board members' and administrators' names, and upload a new file where they changed." : null));

        // #88: people named in the setup who are no longer on the staff list.
        var staff = _services.GetRequiredService<IStaffDirectory>();
        if (!staff.IsConfigured) lights.Add(new Light("People named in the setup", "off", "The staff list is not set up, so names cannot be checked."));
        else if (!checkStaff) lights.Add(new Light("People named in the setup", "off", "Run the checks to compare the people named in teams, departments, approval chains and workflows with the staff list."));
        else
        {
            var named = await _services.GetRequiredService<PersonReplace>().NamedPeopleAsync(ct);
            var missing = new List<string>();
            foreach (var (email, where) in named.OrderBy(kv => kv.Key).Take(200))
                if ((await staff.FindByEmailAsync(email, ct)).Count == 0) missing.Add($"{email} ({string.Join(", ", where.Take(3))}{(where.Count > 3 ? ", …" : "")})");
            lights.Add(missing.Count == 0
                ? new Light("People named in the setup", "ok", $"All {Math.Min(named.Count, 200)} people named in teams, departments, approval chains and workflows are on the staff list.")
                : new Light("People named in the setup", "warn", $"Not on the staff list: {Few(missing, 8)}.",
                    "If they left or changed role, use Admin → Replace a Person. Shared addresses (such as a business office mailbox) are fine to leave."));
        }
        return lights;
    }

    private static string Few(List<string> items, int max = 6) =>
        string.Join(", ", items.Take(max)) + (items.Count > max ? $" and {items.Count - max} more" : "");

    private void LoadJobs()
    {
        var beats = _services.GetRequiredService<JobHeartbeats>();
        var health = _services.GetRequiredService<DatabaseHealth>();
        StartedUtc = beats.StartedUtc;
        Jobs = JobHeartbeats.Jobs.Select(job =>
        {
            var (state, text) = beats.Status(job, DateTime.UtcNow, health.IsDown);
            var css = state switch
            {
                JobHeartbeats.State.Ok => "ok", JobHeartbeats.State.Waiting => "off", JobHeartbeats.State.Off => "off",
                JobHeartbeats.State.Late => "warn", _ => "bad",
            };
            return (job, new Light(job.Name, css, text,
                state == JobHeartbeats.State.Late ? "Usually the IIS app pool stopping when nobody is using the site. Set Start Mode to AlwaysRunning and Idle Time-out to 0 (deploy guide, step 4 and “Background work”)." : null), beats.Last(job.Key));
        }).ToList();
    }

    /// <summary>Runs one check with a time limit; a check that throws is a red light with the message.</summary>
    private static async Task<Light> Run(string name, Func<CancellationToken, Task<Light>> check, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(EachCheckTimeout);
        try
        {
            return await check(timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var message = ex is OperationCanceledException ? $"No answer within {EachCheckTimeout.TotalSeconds:0} seconds." : ex.Message;
            return new Light(name, "bad", message.Length > 400 ? message[..400] : message);
        }
    }

    /// <summary>What can be said without contacting anything: is each connection set up at all?</summary>
    private List<Light> Settings()
    {
        var health = _services.GetRequiredService<DatabaseHealth>();
        var fs = _services.GetRequiredService<IFreshserviceClient>();
        var email = _services.GetRequiredService<EmailSettings>();
        var alert = _services.GetRequiredService<DatabaseOutageAlert>();
        var lights = new List<Light>
        {
            health.IsDown
                ? new Light("Database", "bad", "Cannot reach the database: " + (health.LastError ?? "no answer."), "Check SQL Server and the app pool account's sign-in.")
                : new Light("Database", "ok", $"Connected ({_config["Database:Provider"] ?? "Sqlite"})."),
            fs.IsLive ? new Light("Freshservice (help desk)", "ok", "Set up. Run the checks to try it.")
                : new Light("Freshservice (help desk)", "off", "Simulation mode: Freshservice:Domain and Freshservice:ApiKey are not set, so tickets are pretend."),
            email.IsEnabled ? new Light("Email (Microsoft 365)", "ok", $"Set up to send as {email.From}. Run the checks to try signing in.")
                : new Light("Email (Microsoft 365)", "off", email.Mode.Equals("Graph", StringComparison.OrdinalIgnoreCase)
                    ? "Switched on but missing: " + string.Join(", ", email.MissingSettings) : "Off (Email:Mode). People still get notifications in the app."),
            _services.GetService<IPerDiemSource>() is { } gsa ? new Light("GSA per diem rates", "ok", gsa.Source == "gsa" ? "Set up. Run the checks to try it." : "Example rates (test site).")
                : new Light("GSA per diem rates", "off", "Not set up (Gsa:ApiKey): travel forms use the GSA fallback amounts on Admin → Rates."),
            StateDeptSettings(),
            _services.GetRequiredService<AddressLookup>().IsConfigured ? new Light("Address suggestions", "ok", "Set up. Run the checks to try it.")
                : new Light("Address suggestions", "off", "Off (Addresses:Provider): address boxes are plain text boxes."),
            _services.GetRequiredService<IStudentRoster>().IsConfigured ? new Light("Student roster", "ok", "Set up. Run the checks to try it.")
                : new Light("Student roster", "off", "Not set up (Students:ConnectionString): Student fields find nobody."),
            _services.GetRequiredService<IStaffDirectory>().IsConfigured ? new Light("Staff list", "ok", "Set up. Run the checks to try it.")
                : new Light("Staff list", "off", "Not set up (Staff:ConnectionString): Staff fields and staff suggestions are empty."),
        };
        var devAuth = (_config["Auth:Mode"] ?? "EntraId").Equals("Dev", StringComparison.OrdinalIgnoreCase);
        lights.Add(devAuth
            ? new Light("Sign-in (Microsoft Entra)", "warn", "Test sign-in (Auth:Mode = Dev): only allowed on a development copy.")
            : new Light("Sign-in (Microsoft Entra)", "ok", "Microsoft Entra sign-in is set up. You are signed in with it, so it works."));
        lights.Add(alert.CanSend
            ? new Light("Database alert email", "ok", $"If the database goes down, {alert.RecipientCount} address{(alert.RecipientCount == 1 ? "" : "es")} will be emailed (at most once an hour).")
            : new Light("Database alert email", "off", alert.RecipientCount == 0
                ? "No address set (Alerts:DatabaseDownEmail): an outage is only written to the Windows event log."
                : "An address is set, but email is off, so outages are only written to the Windows event log."));
        lights.Add(string.IsNullOrWhiteSpace(_config["Freshservice:WebhookSecret"]) || (_config["Freshservice:WebhookSecret"] ?? "").Length < 16
            ? new Light("Ticket events (webhook)", "off", "Not set up (Freshservice:WebhookSecret): “Wait for ticket” steps rely on the 15-minute ticket check.")
            : new Light("Ticket events (webhook)", "ok", "Set up. Admin → Settings shows the most recent events received."));
        return lights;
    }

    private async Task<Light> DatabaseAsync(CancellationToken ct)
    {
        var health = _services.GetRequiredService<DatabaseHealth>();
        if (!await health.CheckAsync(ct)) return new Light("Database", "bad", "Cannot reach the database: " + health.LastError, "Check SQL Server and the app pool account's sign-in.");
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).Count();
        var requests = await db.Runs.CountAsync(r => !r.IsTest, ct);
        return pending > 0
            ? new Light("Database", "warn", $"Connected, but {pending} update(s) have not been applied.", "Restart the site (it applies them on start) and check the event log if they fail.")
            : new Light("Database", "ok", $"Connected and up to date ({_config["Database:Provider"] ?? "Sqlite"}, {requests:N0} requests).");
    }

    private async Task<Light> FreshserviceAsync(CancellationToken ct)
    {
        var fs = _services.GetRequiredService<IFreshserviceClient>();
        if (!fs.IsLive) return new Light("Freshservice (help desk)", "off", "Simulation mode: not set up, so nothing to try.");
        var text = await fs.TestConnectionAsync(ct);
        // Queue #32: the account's API allowance, as Freshservice reported it on that reply.
        if (fs is FreshserviceClient { LastRateLimit: { } limit })
        {
            text += $" API allowance: {limit.PerMinute} calls a minute, {limit.Remaining} left this minute."
                    + $" Searches people type may use at most {FreshserviceSearchGate.PerMinute} a minute of it.";
            if (limit.Remaining < limit.PerMinute / 5)
                return new Light("Freshservice (help desk)", "warn", text, "Something is using most of the allowance. Run the check again in a minute; if it stays low, tell Claude.");
        }
        return new Light("Freshservice (help desk)", "ok", text);
    }

    private async Task<Light> EmailAsync(CancellationToken ct)
    {
        var settings = _services.GetRequiredService<EmailSettings>();
        if (!settings.IsEnabled) return new Light("Email (Microsoft 365)", "off", "Off (Email:Mode): nothing to try.");
        if (_services.GetRequiredService<IEmailSender>() is GraphEmailSender graph) await graph.CheckSignInAsync(ct);
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var failed = await db.Notifications.CountAsync(n => n.EmailStatus == EmailStatus.Failed, ct);
        var stuckBefore = DateTime.UtcNow.AddHours(-1);
        var stuck = await db.Notifications.CountAsync(n => n.EmailStatus == EmailStatus.Pending && n.CreatedAt < stuckBefore, ct);
        var note = $"Signed in to Microsoft 365. Nothing was sent; use Admin → Settings → “Send me a test email” to try a real one.";
        if (stuck > 0) return new Light("Email (Microsoft 365)", "warn", note + $" {stuck} email(s) have been waiting over an hour.", "Admin → Settings lists the emails that failed and why.");
        if (failed > 0) return new Light("Email (Microsoft 365)", "warn", note + $" {failed} email(s) could not be delivered.", "Admin → Settings lists the emails that failed and why.");
        return new Light("Email (Microsoft 365)", "ok", note);
    }

    private async Task<Light> GsaAsync(CancellationToken ct)
    {
        if (_services.GetService<IPerDiemSource>() is not { } gsa) return new Light("GSA per diem rates", "off", "Not set up (Gsa:ApiKey): travel forms use the fallback amounts on Admin → Rates.");
        var today = DateTime.Today;
        var fiscalYear = today.Month >= 10 ? today.Year + 1 : today.Year;
        var area = await gsa.GetAsync("07601", fiscalYear, ct); // Hackensack: a fixed, public example
        return area is null
            ? new Light("GSA per diem rates", "warn", "GSA answered but had no rates for the test ZIP code (07601).")
            : new Light("GSA per diem rates", "ok", gsa.Source == "gsa" ? $"GSA answered: rates found for 07601, fiscal year {fiscalYear}." : "Example rates (test site): GSA itself is not contacted.");
    }

    private const string StateName = "State Department per diem rates (international)";
    private const string StateFix = "The server must be allowed to reach allowances.state.gov (deploy guide, “Outside connections”). Meanwhile upload the rates on Admin → Rates.";

    private Light StateDeptSettings()
    {
        var client = _services.GetRequiredService<StateDeptPerDiemClient>();
        return client.AutoUpdate
            ? new Light(StateName, "ok", "Fetched automatically each month from allowances.state.gov. Run the checks to try it.")
            : new Light(StateName, "off", "Automatic update off (ForeignPerDiem:AutoUpdate): upload the rates on Admin → Rates each month.");
    }

    /// <summary>Queue #46: reads the State Department's page (nothing is saved) and says how old the rates in use are.</summary>
    private async Task<Light> StateDeptAsync(CancellationToken ct)
    {
        var client = _services.GetRequiredService<StateDeptPerDiemClient>();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var loaded = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == ForeignPerDiemStore.UploadedSetting, ct);
        var monthStart = ForeignPerDiemUpdater.MonthStart(DateTime.UtcNow);
        var inUse = loaded is null
            ? " No international rates are loaded yet."
            : $" Rates in use were last updated {Ui.Local(loaded.UpdatedAt):MMM d, yyyy} ({loaded.Value.TrimEnd('.')}).";
        var stale = loaded is null || Ui.Local(loaded.UpdatedAt) < monthStart;

        string read;
        try
        {
            var fetched = await client.FetchAsync(ct);
            var (countries, places, _, error) = ForeignPerDiemFile.Check(fetched.Read);
            if (error is not null)
                return new Light(StateName, "bad", "The page answered, but its rates could not be read: " + error + inUse,
                    "The page may have changed. Upload the rates on Admin → Rates and tell Claude.");
            read = $"The State Department's page answered: {places:N0} places in {countries:N0} countries"
                + (fetched.Published is DateTime p ? $", published {p:MMM d, yyyy}." : ".");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            var why = ex is TaskCanceledException ? "no answer in time." : ex.Message;
            return new Light(StateName, stale ? "bad" : "warn", "Could not read the State Department's page: " + why + inUse, StateFix);
        }
        if (stale)
            return new Light(StateName, "warn", read + inUse + " They are from before this month.",
                client.AutoUpdate ? "The monthly job will fetch them within 6 hours; or use “Update now” on Admin → Rates." : "Use “Update now” on Admin → Rates, or upload this month's rates there.");
        return new Light(StateName, "ok", read + inUse);
    }

    private async Task<Light> AddressesAsync(CancellationToken ct)
    {
        var source = _services.GetRequiredService<IAddressSource>();
        if (!source.IsConfigured) return new Light("Address suggestions", "off", "Off (Addresses:Provider): nothing to try.");
        var found = await source.SearchAsync("Main Street Hackensack", ct); // a fixed, public example; nothing about anyone is sent
        return found.Count > 0
            ? new Light("Address suggestions", "ok", $"The address service answered ({found.Count} suggestions for a test search).")
            : new Light("Address suggestions", "warn", "The address service answered but suggested nothing for a test search.");
    }

    private async Task<Light> StudentsAsync(CancellationToken ct)
    {
        var roster = _services.GetRequiredService<IStudentRoster>();
        if (!roster.IsConfigured) return new Light("Student roster", "off", "Not set up (Students:ConnectionString): nothing to try.");
        var text = await roster.TestAsync(ct); // a count only: no student's details are read or shown
        return new Light("Student roster", text.StartsWith("Could not", StringComparison.Ordinal) ? "bad" : "ok", text);
    }

    private async Task<Light> StaffAsync(CancellationToken ct)
    {
        var staff = _services.GetRequiredService<IStaffDirectory>();
        if (!staff.IsConfigured) return new Light("Staff list", "off", "Not set up (Staff:ConnectionString): nothing to try.");
        var text = await staff.TestAsync(ct);
        return new Light("Staff list", text.StartsWith("Could not", StringComparison.Ordinal) ? "bad" : "ok", text);
    }

    /// <summary>Queue #51: can the server make a PDF with Edge, reach the site, and write to every form's folder?</summary>
    private async Task<Light> PdfSavingAsync(CancellationToken ct)
    {
        const string name = "Saving PDFs to network folders";
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pdf = scope.ServiceProvider.GetRequiredService<PdfExportService>();
        var folders = (await db.Workflows.AsNoTracking().Where(w => w.PublishedJson != null).Select(w => w.PublishedJson!).ToListAsync(ct))
            .Select(j => SchoolFlow.Core.Json.ParseDefinition(j).Form.SavePdfFolder?.Trim() ?? "").Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0) return new Light(name, "off", "No published form saves PDFs to a folder: nothing to try.");
        var maker = _services.GetRequiredService<PdfMaker>();
        if (maker.BrowserPath is null)
            return new Light(name, "bad", "Microsoft Edge was not found on the server, so PDFs cannot be made.", "Install Microsoft Edge on the server, or set PdfExport:BrowserPath to msedge.exe (deploy guide, “Saving PDFs”).");
        if (pdf.SiteUrl is null)
            return new Light(name, "bad", "The site's own address is not set, so Edge cannot open the printout.", "Set Email:BaseUrl (or PdfExport:SiteUrl) to the site's address, e.g. https://greenlight.district.org.");
        await maker.MakeAsync("data:text/html,<p>Greenlight system check</p>", ct);
        var problems = new List<string>();
        foreach (var folder in folders) if (await pdf.TryWriteAsync(folder, ct) is string problem) problems.Add(problem);
        var failed = await db.PdfExports.CountAsync(x => x.Status == PdfExportStatus.Failed, ct);
        var waiting = await db.PdfExports.CountAsync(x => x.Status == PdfExportStatus.Pending, ct);
        var counts = $" {waiting} waiting, {failed} given up on.";
        return problems.Count > 0
            ? new Light(name, "bad", "Edge works, but: " + string.Join(" ", problems) + counts, "Give the app pool account Modify rights on the share (deploy guide, “Saving PDFs”).")
            : new Light(name, failed > 0 ? "warn" : "ok", $"Edge made a test PDF and the server can write to {string.Join(", ", folders)}.{counts}",
                failed > 0 ? "Open those requests and use “Save the PDF again” once the cause is fixed." : null);
    }
}
