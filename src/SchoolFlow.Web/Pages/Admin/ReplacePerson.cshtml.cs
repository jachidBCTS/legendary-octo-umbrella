using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SchoolFlow.Web.Services;

namespace SchoolFlow.Web.Pages.Admin;

/// <summary>
/// Queue #88 (feature review, Dec 5, 2026): someone left or changed role. "Look" shows everywhere they are named;
/// "Hand over" moves it all to someone else in one go (workflows are listed to change in the builder).
/// </summary>
public class ReplacePersonModel : PageModel
{
    private readonly PersonReplace _replace;
    private readonly DomainPolicy _domains;

    public ReplacePersonModel(PersonReplace replace, DomainPolicy domains)
    {
        _replace = replace;
        _domains = domains;
    }

    [BindProperty(SupportsGet = true)] public string? From { get; set; }
    [BindProperty(SupportsGet = true)] public string? To { get; set; }
    public PersonReplace.Usage? Found { get; private set; }
    public PersonReplace.Outcome? Done { get; private set; }
    public string? Error { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(From)) return;
        if (Check(handOver: false)) Found = await _replace.FindAsync(From!, ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!Check(handOver: true)) return Page();
        Done = await _replace.ReplaceAsync(From!, To!, User.Email(), User.DisplayName(), _domains.Domains, ct);
        Found = await _replace.FindAsync(From!, ct);
        return Page();
    }

    private bool Check(bool handOver)
    {
        From = (From ?? "").Trim().ToLowerInvariant();
        To = (To ?? "").Trim().ToLowerInvariant();
        static bool IsEmail(string s) => s.Length <= 254 && System.Text.RegularExpressions.Regex.IsMatch(s, @"^[^@\s;,]+@[^@\s;,]+\.[^@\s;,]+$");
        if (!IsEmail(From)) Error = "Enter the email address of the person who left or changed role.";
        else if (handOver && !IsEmail(To)) Error = "Enter the email address of the person taking over.";
        else if (handOver && !_domains.IsAllowed(To)) Error = $"The person taking over must have a district address ({_domains.Describe()}).";
        else if (handOver && To == From) Error = "Choose a different person to take over.";
        return Error is null;
    }
}
