using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Identity.Web;
using SchoolFlow.Core.Freshservice;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Database ---------------------------------------------------------------------------
builder.Services.AddSchoolFlowDatabase(config, builder.Environment.ContentRootPath);

// ---- Sign-in cookie and form-token keys --------------------------------------------------
// Kept on disk so that an IIS app-pool recycle or a server restart does not sign everyone out or
// invalidate the forms they have open. (By default IIS app pools have nowhere to keep them.)
var keysPath = config["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(keysPath)) keysPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys");
Directory.CreateDirectory(keysPath);
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("SchoolFlow")
    .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
// On Windows, encrypt the key files so they are only usable on this server.
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);

// ---- Sign-in ----------------------------------------------------------------------------
var authMode = config["Auth:Mode"] ?? "EntraId";
var devAuth = authMode.Equals("Dev", StringComparison.OrdinalIgnoreCase);
if (devAuth)
{
    // Dev sign-in lets anyone pick any identity. It must never be reachable on a real server.
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Auth:Mode=Dev is only allowed when ASPNETCORE_ENVIRONMENT=Development. Configure AzureAd and set Auth:Mode=EntraId.");
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(o =>
        {
            o.LoginPath = "/Account/DevLogin";
            o.AccessDeniedPath = "/Account/Denied";
        });
}
else
{
    if (string.IsNullOrWhiteSpace(config["AzureAd:ClientId"]) || string.IsNullOrWhiteSpace(config["AzureAd:TenantId"]))
        throw new InvalidOperationException("Microsoft Entra ID sign-in is not configured. Set AzureAd:TenantId, AzureAd:ClientId and AzureAd:ClientSecret (see README).");
    builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(config.GetSection("AzureAd"));
    builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme,
        o => o.AccessDeniedPath = "/Account/Denied");
}

// API calls must get a status code, not a redirect to a sign-in or "no access" page.
builder.Services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
{
    var toLogin = o.Events.OnRedirectToLogin;
    var toDenied = o.Events.OnRedirectToAccessDenied;
    o.Events.OnRedirectToLogin = context =>
    {
        if (!context.Request.Path.StartsWithSegments("/api")) return toLogin(context);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    o.Events.OnRedirectToAccessDenied = context =>
    {
        if (!context.Request.Path.StartsWithSegments("/api")) return toDenied(context);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("Builder", p => p.RequireRole(Roles.Builder, Roles.Admin));
    options.AddPolicy("Admin", p => p.RequireRole(Roles.Admin));
});
builder.Services.AddScoped<Microsoft.AspNetCore.Authentication.IClaimsTransformation, RoleClaimsTransformation>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<GroupDirectory>();
builder.Services.AddScoped<AccessService>();
// The student roster is read live from the district's SQL Server (Students:ConnectionString and
// Students:View); a development site without one uses a few made-up students.
var rosterConnection = config["Students:ConnectionString"];
// Students:SchoolNames turns school codes into names people recognise (queue #77); display only.
var schoolNames = NamedSchoolRoster.FromConfig(config);
if (!string.IsNullOrWhiteSpace(rosterConnection))
    builder.Services.AddSingleton<IStudentRoster>(new NamedSchoolRoster(new CachedStudentRoster(new SqlServerStudentRoster(rosterConnection, config["Students:View"],
        SqlServerStudentRoster.Parts.ToDictionary(p => p, p => config[$"Students:Columns:{p}"]))), schoolNames));
else if (builder.Environment.IsDevelopment())
    builder.Services.AddSingleton<IStudentRoster>(new NamedSchoolRoster(new SampleStudentRoster(), schoolNames));
else
    builder.Services.AddSingleton<IStudentRoster, NoStudentRoster>();
// The staff list (same SQL Server; Staff:ConnectionString defaults to the roster's) says where each
// person works, which decides the students they may see, and supplies staff email suggestions.
var staffConnection = config["Staff:ConnectionString"];
if (string.IsNullOrWhiteSpace(staffConnection)) staffConnection = rosterConnection;
if (!string.IsNullOrWhiteSpace(staffConnection))
    builder.Services.AddSingleton<IStaffDirectory>(new SqlServerStaffDirectory(staffConnection, config["Staff:View"],
        SqlServerStaffDirectory.Parts.ToDictionary(p => p.Part, p => config[$"Staff:Columns:{p.Part}"])));
else if (builder.Environment.IsDevelopment())
    builder.Services.AddSingleton<IStaffDirectory, SampleStaffDirectory>();
else
    builder.Services.AddSingleton<IStaffDirectory, NoStaffDirectory>();
builder.Services.AddScoped<StudentScopeService>();
builder.Services.AddSingleton<DomainPolicy>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<SchoolCalendar>();
builder.Services.AddSingleton<StaffLookup>();
builder.Services.AddSingleton<DatabaseOutageAlert>();
builder.Services.AddSingleton<DatabaseHealth>();
builder.Services.AddHostedService<DatabaseStartupWorker>();
builder.Services.AddSingleton<JobHeartbeats>();
builder.Services.AddSingleton<ViewAsService>();
builder.Services.AddScoped<GoLiveService>();
builder.Services.AddHostedService<FollowUpWorker>();

// ---- GSA per diem rates (travel forms) --------------------------------------------------------
// With a key (Gsa:ApiKey) rates come from GSA; a development site without one uses example rates;
// a real site without one uses the standard rate kept under Admin → Rates, and says so.
var gsaKey = config["Gsa:ApiKey"];
if (!string.IsNullOrWhiteSpace(gsaKey))
{
    var gsaBase = config["Gsa:BaseUrl"];
    builder.Services.AddSingleton<IPerDiemSource>(_ => new GsaPerDiemClient(new HttpClient
    {
        BaseAddress = new Uri((string.IsNullOrWhiteSpace(gsaBase) ? "https://api.gsa.gov/travel/perdiem" : gsaBase.TrimEnd('/')) + "/"),
        Timeout = TimeSpan.FromSeconds(10),
        DefaultRequestHeaders = { { "X-API-KEY", gsaKey.Trim() }, { "Accept", "application/json" } },
    }));
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IPerDiemSource, SimulatedPerDiemSource>();
}
builder.Services.AddScoped<ForeignPerDiemStore>();
// Queue #45: the State Department's foreign rates, fetched monthly from allowances.state.gov (ForeignPerDiem:AutoUpdate,
// on by default except on a development copy); Admin → Rates upload stays as the backup.
builder.Services.AddSingleton(_ => new StateDeptPerDiemClient(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, config, builder.Environment.IsDevelopment()));
builder.Services.AddScoped<ForeignPerDiemUpdater>();
builder.Services.AddHostedService<ForeignPerDiemWorker>();
builder.Services.AddScoped<PerDiemService>();

// ---- Address suggestions (text fields with "Suggest addresses") ---------------------------------
// OpenStreetMap through Photon by default (free, no key; owner's choice, Nov 24, 2026). Addresses:Provider
// "off" switches it off, "sample" uses made-up local addresses (the default in Development, which has no
// internet in tests). Addresses:BaseUrl points at another Photon server if the school runs its own.
var addressProvider = (config["Addresses:Provider"] ?? (builder.Environment.IsDevelopment() ? "sample" : "photon")).Trim().ToLowerInvariant();
if (addressProvider == "photon")
{
    var photonBase = config["Addresses:BaseUrl"];
    builder.Services.AddSingleton<IAddressSource>(_ => new PhotonAddressSource(new HttpClient
    {
        BaseAddress = new Uri((string.IsNullOrWhiteSpace(photonBase) ? "https://photon.komoot.io" : photonBase.TrimEnd('/')) + "/"),
        Timeout = TimeSpan.FromSeconds(5),
        // The public service asks callers to name their app; no person or school details are sent.
        DefaultRequestHeaders = { { "User-Agent", "Greenlight-school-forms/1.0" }, { "Accept", "application/json" } },
    }));
}
else if (addressProvider == "sample") builder.Services.AddSingleton<IAddressSource, SampleAddressSource>();
else builder.Services.AddSingleton<IAddressSource, NoAddressSource>();
builder.Services.AddSingleton<AddressLookup>();

// ---- Freshservice -----------------------------------------------------------------------
var fsDomain = config["Freshservice:Domain"];
var fsKey = config["Freshservice:ApiKey"];
if (!string.IsNullOrWhiteSpace(fsDomain) && !string.IsNullOrWhiteSpace(fsKey))
{
    var baseAddress = FreshserviceClient.BaseAddressFor(fsDomain);
    builder.Services.AddSingleton<IFreshserviceClient>(_ =>
        new FreshserviceClient(new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(20) }, fsKey));
}
else
{
    builder.Services.AddSingleton<IFreshserviceClient, SimulatedFreshserviceClient>();
}
builder.Services.AddSingleton<TicketStatusNames>();
builder.Services.AddSingleton<FreshserviceSearchGate>();

// ---- Notifications and email ------------------------------------------------------------
var emailSettings = new EmailSettings(config);
builder.Services.AddSingleton(emailSettings);
builder.Services.AddSingleton<IEmailSender>(_ => new GraphEmailSender(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, emailSettings));
builder.Services.AddScoped<NotificationService>();
builder.Services.AddHostedService<EmailOutboxWorker>();
// Queue #51: PDFs of finished requests saved to a network folder, made with the server's Edge.
builder.Services.AddSingleton<PdfExportPasses>();
builder.Services.AddSingleton<PdfMaker>();
builder.Services.AddScoped<PdfExportService>();
builder.Services.AddHostedService<PdfExportWorker>();

// The Freshservice webhook is the one address anyone on the internet can call without signing in;
// cap how fast a single caller can hit it (this also slows guessing of the shared secret).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Said in plain words in the box the person is typing in (queue #27).
    options.OnRejected = async (context, ct) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsync("{\"error\":\"Too many searches in a short time. Wait a few seconds, then keep typing.\"}", ct);
    };
    // Queue #27: search-as-you-type boxes (people, staff, addresses, students, help desk lookups). Each person
    // gets a burst of 60 searches, refilled at one a second: far more than typing produces (the boxes wait
    // for a pause), but a script or a stuck page cannot flood Freshservice, the address service or the
    // student roster. Separate from the overall ceiling below.
    options.AddPolicy(LookupLimit.Policy, context => RateLimitPartition.GetTokenBucketLimiter(
        context.User.Identity?.IsAuthenticated == true ? "lookup:" + context.User.Email() : "lookup-ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = LookupLimit.Burst, TokensPerPeriod = LookupLimit.PerSecond, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = 0, AutoReplenishment = true,
        }));
    options.AddPolicy("webhook", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Every other /api call: a generous ceiling per signed-in person (or per address when signed out),
    // well above what a person filling in forms produces, to stop runaway scripts and scraping.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        !context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/api/webhooks")
            ? RateLimitPartition.GetNoLimiter("other")
            : RateLimitPartition.GetFixedWindowLimiter(
                context.User.Identity?.IsAuthenticated == true ? "user:" + context.User.Email() : "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 1200, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// ---- Uploaded files ---------------------------------------------------------------------
var attachmentSettings = new AttachmentSettings(config, builder.Environment.ContentRootPath);
Directory.CreateDirectory(attachmentSettings.Folder); // fail at start-up, not on someone's first upload, if the folder cannot be made
builder.Services.AddSingleton(attachmentSettings);
builder.Services.AddScoped<AttachmentService>();
builder.Services.AddHostedService<AttachmentCleanupWorker>();
builder.Services.AddScoped(sp => new RetentionService(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<AttachmentService>(), sp.GetRequiredService<IConfiguration>())
    { Definitions = sp.GetRequiredService<DefinitionStore>() });
builder.Services.AddHostedService<RetentionWorker>();

builder.Services.AddSingleton<DefinitionStore>();
builder.Services.AddScoped<RunService>();
builder.Services.AddScoped<PersonReplace>();
builder.Services.AddRazorPages(options =>
{
    // Workflow owners need not hold the Builder role: each page and API call checks ownership itself.
    options.Conventions.AuthorizeFolder("/Builder");
    options.Conventions.AuthorizeFolder("/Admin", "Admin");
    options.Conventions.AllowAnonymousToPage("/Account/DevLogin");
    options.Conventions.AllowAnonymousToPage("/Account/Denied");
    options.Conventions.AllowAnonymousToPage("/Account/SignOut");
    options.Conventions.AllowAnonymousToPage("/Error");
});
builder.Services.AddControllers();
builder.Services.AddAntiforgery(o => o.HeaderName = "RequestVerificationToken");
builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();

// Queue #22: a database that is down at start no longer stops the site (IIS 500.30). It starts, shows the
// outage page, and DatabaseStartupWorker finishes setting up once the database answers. Any other set-up
// error (for example a database from an early build) still stops start-up with its message, as before.
var dbHealth = app.Services.GetRequiredService<DatabaseHealth>();
try
{
    DatabaseSetup.Initialize(app.Services);
    dbHealth.MarkReady();
}
catch (Exception ex) when (DatabaseHealth.LooksLikeDatabase(ex))
{
    dbHealth.ReportFailure(ex);
}

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    // Added just before the response goes out, so pages that clear the response (the database-down page,
    // the error page) still carry them.
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self'; frame-ancestors 'none'; form-action 'self' https://login.microsoftonline.com";
        return Task.CompletedTask;
    });
    await next();
});
app.UseStaticFiles();
// Queue #22: before sign-in (which reads roles from the database). While the database is down every page
// is the plain outage page; a database error thrown by a page is checked, and if the database really is
// unreachable the outage page replaces the error.
app.Use(async (context, next) =>
{
    var health = context.RequestServices.GetRequiredService<DatabaseHealth>();
    if (await health.IsDownNowAsync(context.RequestAborted))
    {
        await DatabaseOutagePage.WriteAsync(context);
        return;
    }
    try
    {
        await next();
    }
    catch (Exception ex) when (DatabaseHealth.LooksLikeDatabase(ex) && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        if (!await health.ConfirmFailureAsync(context.RequestAborted)) throw;
        await DatabaseOutagePage.WriteAsync(context);
    }
});
app.UseRouting();
app.UseAuthentication();
// Queue #51: the server's own browser opens one request's printout with a short-lived pass (never anything else).
app.Use((context, next) => context.RequestServices.GetRequiredService<PdfExportPasses>().InvokeAsync(context, next));
// Signed-out API calls get a plain 401 whatever the sign-in scheme, never a redirect to a login page.
// (The Freshservice webhook is the one anonymous API; it checks its own shared secret.)
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/api/webhooks")
        && context.User.Identity?.IsAuthenticated != true)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});
// Queue #29: an admin viewing the site as someone else gets that person's identity here, read only.
app.Use((context, next) => context.RequestServices.GetRequiredService<ViewAsService>().InvokeAsync(context, next));
// After sign-in is read, so the API limit is per person rather than per (often shared) school address.
app.UseRateLimiter();
app.UseAuthorization();
app.MapRazorPages();
app.MapControllers();

app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();

app.Run();

public partial class Program
{
}

/// <summary>The per-person limit on search-as-you-type lookups (queue #27).</summary>
public static class LookupLimit
{
    public const string Policy = "lookup";
    public const int Burst = 60;
    public const int PerSecond = 1;
}
