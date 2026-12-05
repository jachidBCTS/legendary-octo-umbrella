using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using SchoolFlow.Core.Workflows;
using SchoolFlow.Web.Data;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages.Admin;

/// <summary>Fixed amounts (mileage rate, meal rates…) that forms use as <c>rates.key</c>, kept by admins.</summary>
public class RatesModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly SchoolCalendar _reference;
    private readonly AuditService _audit;

    private readonly ForeignPerDiemStore _foreign;
    private readonly IServiceProvider _services;

    public RatesModel(AppDbContext db, SchoolCalendar reference, AuditService audit, ForeignPerDiemStore foreign, IServiceProvider services)
    {
        _services = services;
        _db = db;
        _reference = reference;
        _audit = audit;
        _foreign = foreign;
    }

    public List<Rate> Rates { get; private set; } = new();

    /// <summary>The State Department's foreign per diem rates now loaded (queue #41).</summary>
    public int ForeignPlaces { get; private set; }
    public int ForeignCountries { get; private set; }
    public AppSetting? ForeignUpload { get; private set; }
    public DateTime? ForeignEffective { get; private set; }
    /// <summary>Queue #45: rates fetched from the State Department's website each month (false: upload only).</summary>
    public bool ForeignAutoUpdate { get; private set; }

    /// <summary>True when the loaded rates are from before this month: the State Department publishes new ones on the 1st.</summary>
    public bool ForeignOutOfDate => ForeignUpload is not null && Ui.Local(ForeignUpload.UpdatedAt) < new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)
        && (ForeignEffective is not DateTime e || e < new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1));

    public async Task OnGetAsync()
    {
        Rates = await _db.Rates.AsNoTracking().OrderBy(r => r.Label).ToListAsync();
        var table = await _foreign.LoadAsync();
        ForeignPlaces = table.Places.Count;
        ForeignCountries = table.CountryNames.Count;
        ForeignEffective = table.Places.Select(p => p.Place.Effective).Max();
        ForeignUpload = await _db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == ForeignPerDiemStore.UploadedSetting);
        ForeignAutoUpdate = _services.GetRequiredService<StateDeptPerDiemClient>().AutoUpdate;
    }

    /// <summary>"Update now" (queue #45): fetches the State Department's page right away. Nothing changes if it cannot be read.</summary>
    public async Task<IActionResult> OnPostFetchAsync(CancellationToken ct)
    {
        var updater = _services.GetRequiredService<ForeignPerDiemUpdater>();
        try
        {
            var outcome = await updater.UpdateAsync(DateTime.UtcNow, User.Email(), User.DisplayName(), ct);
            return Flash(outcome.Changed ? outcome.Message + " New travel requests use these rates; requests already submitted keep theirs." : outcome.Message, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            var why = ex is TaskCanceledException ? "it did not answer in time." : ex.Message;
            return Flash("Could not get the rates from the State Department's website: " + why + " The rates in use were not changed. You can upload them instead (steps below).", false);
        }
    }

    /// <summary>Replaces the foreign per diem rates with the State Department's file (queue #41). Nothing changes if the file cannot be read.</summary>
    public async Task<IActionResult> OnPostForeignAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return Flash("Choose the State Department's per diem file to upload.", false);
        if (file.Length > 25_000_000) return Flash("That file is larger than 25 MB, which is too large for the per diem table.", false);
        ForeignPerDiemFile.Result read;
        await using (var stream = new MemoryStream())
        {
            await file.CopyToAsync(stream, ct);
            stream.Position = 0;
            read = ForeignPerDiemFile.Read(stream, file.FileName);
        }
        var (countries, places, effective, error) = ForeignPerDiemFile.Check(read);
        if (error is not null) return Flash($"“{file.FileName}”: {error} Nothing was changed.", false);
        var name = Path.GetFileName(file.FileName);
        var summary = $"{name}: {places:N0} places in {countries:N0} countries" + (effective is DateTime e ? $", latest rates effective {e:MMM d, yyyy}" : "") + ".";
        await _foreign.ReplaceAsync(read.Rows, summary, User.Email(), ct);
        _audit.Record(User, "rate.foreign_uploaded", "International per diem rates", summary + (read.Skipped > 0 ? $" {read.Skipped} incomplete rows skipped." : ""));
        await _db.SaveChangesAsync(ct);
        return Flash($"Loaded {places:N0} places in {countries:N0} countries. New travel requests use these rates; requests already submitted keep theirs."
            + (read.Skipped > 0 ? $" {read.Skipped} incomplete rows were skipped." : ""), true);
    }

    private IActionResult Flash(string message, bool ok)
    {
        TempData["Flash"] = message;
        if (!ok) TempData["FlashKind"] = "bad";
        return RedirectToPage();
    }

    private static bool TryAmount(string? text, out decimal amount) =>
        decimal.TryParse((text ?? "").Trim().TrimStart('$'), NumberStyles.Number, CultureInfo.GetCultureInfo("en-US"), out amount) && amount >= 0 && amount <= 1_000_000;

    private static string Show(decimal value) => value.ToString("0.00##", CultureInfo.GetCultureInfo("en-US"));

    public async Task<IActionResult> OnPostSaveAsync(int id, string? label, string? value)
    {
        var rate = await _db.Rates.FirstOrDefaultAsync(r => r.Id == id);
        if (rate is null) return NotFound();
        label = (label ?? "").Trim();
        if (label.Length == 0 || label.Length > 200) return Flash("Give the rate a name (up to 200 characters).", false);
        if (!TryAmount(value, out var amount)) return Flash($"“{label}”: enter an amount such as 0.70 or 59.", false);
        if (amount == rate.Value && label == rate.Label)
        {
            // Queue #93: saving an unchanged rate marks it as checked for the year (System check → New school year).
            rate.UpdatedAt = DateTime.UtcNow;
            rate.UpdatedBy = User.Email();
            await _db.SaveChangesAsync();
            return Flash($"No change: “{label}” is marked as checked today.", true);
        }
        _audit.Record(User, "rate.changed", label, amount == rate.Value ? $"Renamed from “{rate.Label}”." : $"Changed from {Show(rate.Value)} to {Show(amount)}.");
        rate.Label = label;
        rate.Value = amount;
        rate.UpdatedAt = DateTime.UtcNow;
        rate.UpdatedBy = User.Email();
        await _db.SaveChangesAsync();
        _reference.InvalidateRates();
        return Flash($"Saved. New requests use {Show(amount)} for “{label}”; requests already submitted keep the rate they were submitted with.", true);
    }

    public async Task<IActionResult> OnPostAddAsync(string? key, string? label, string? value)
    {
        key = (key ?? "").Trim().ToLowerInvariant();
        label = (label ?? "").Trim();
        if (!DefinitionValidator.IsValidKey(key) || key.Length > 60) return Flash("The short name must start with a letter and use only letters, digits and underscores, for example mileage.", false);
        if (label.Length == 0 || label.Length > 200) return Flash("Give the rate a name (up to 200 characters).", false);
        if (!TryAmount(value, out var amount)) return Flash("Enter an amount such as 0.70 or 59.", false);
        if (await _db.Rates.AnyAsync(r => r.Key == key)) return Flash($"There is already a rate called “{key}”.", false);
        _db.Rates.Add(new Rate { Key = key, Label = label, Value = amount, UpdatedAt = DateTime.UtcNow, UpdatedBy = User.Email() });
        _audit.Record(User, "rate.added", label, $"rates.{key} = {Show(amount)}.");
        await _db.SaveChangesAsync();
        _reference.InvalidateRates();
        return Flash($"Added. Use it in a form's formulas as rates.{key}.", true);
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id)
    {
        var rate = await _db.Rates.FirstOrDefaultAsync(r => r.Id == id);
        if (rate is null) return NotFound();
        if (rate.Key is PerDiemService.StandardMealsKey or PerDiemService.StandardLodgingKey)
            return Flash($"“{rate.Label}” is used whenever gsa.gov cannot be reached, so it cannot be removed. Keep it up to date instead.", false);
        // A form that still uses it would quietly work out to nothing.
        var users = (await _db.Workflows.AsNoTracking().Select(w => new { w.Name, w.DraftJson, w.PublishedJson }).ToListAsync())
            .Where(w => (w.DraftJson + w.PublishedJson).Contains("rates." + rate.Key, StringComparison.OrdinalIgnoreCase)).Select(w => w.Name).ToList();
        if (users.Count > 0) return Flash($"“{rate.Label}” is used by {string.Join(", ", users)}. Change those forms first.", false);
        _db.Rates.Remove(rate);
        _audit.Record(User, "rate.removed", rate.Label, $"rates.{rate.Key} was {Show(rate.Value)}.");
        await _db.SaveChangesAsync();
        _reference.InvalidateRates();
        return Flash($"Removed “{rate.Label}”.", true);
    }
}
