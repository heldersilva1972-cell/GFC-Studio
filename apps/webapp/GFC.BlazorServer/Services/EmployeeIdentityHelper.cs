using GFC.BlazorServer.Data;
using Microsoft.EntityFrameworkCore;

namespace GFC.BlazorServer.Services;

/// <summary>
/// Single source of truth for matching shift records (BarSaleEntries.EmployeeUsername)
/// to an employee. Mirrors the name-to-username mapping used by
/// FinancialAnalyticsService.GetEmployeeHoursAsync so every hours view agrees.
/// </summary>
public static class EmployeeIdentityHelper
{
    /// <summary>
    /// Returns every value that may identify this employee in EmployeeUsername:
    /// the username itself, the email, and member full names (with/without suffix).
    /// </summary>
    public static async Task<List<string>> GetAliasesAsync(GfcDbContext db, string username)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(username)) return aliases.ToList();

        var trimmed = username.Trim();
        aliases.Add(trimmed);

        var user = await db.AppUsers.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Username == trimmed);
        if (user == null) return aliases.ToList();

        if (!string.IsNullOrWhiteSpace(user.Email)) aliases.Add(user.Email.Trim());

        if (user.MemberId.HasValue)
        {
            var m = await db.Members.AsNoTracking()
                .FirstOrDefaultAsync(x => x.MemberID == user.MemberId.Value);
            if (m != null)
            {
                var fullName = $"{m.FirstName} {m.LastName}".Trim();
                var fullNameWithSuffix = $"{m.FirstName} {m.LastName} {m.Suffix}".Trim();
                if (!string.IsNullOrWhiteSpace(fullName)) aliases.Add(fullName);
                if (!string.IsNullOrWhiteSpace(fullNameWithSuffix)) aliases.Add(fullNameWithSuffix);
            }
        }

        return aliases.ToList();
    }

    /// <summary>
    /// Converts a typed/received name to the login username when exactly one user matches
    /// (by username, email, or member full name). Otherwise returns the input unchanged.
    /// </summary>
    public static async Task<string> ResolveUsernameAsync(GfcDbContext db, string? name)
    {
        var input = name?.Trim() ?? "";
        if (string.IsNullOrEmpty(input)) return input;

        // Exact username match wins immediately.
        var direct = await db.AppUsers.AsNoTracking()
            .Where(u => u.Username == input)
            .Select(u => u.Username)
            .FirstOrDefaultAsync();
        if (!string.IsNullOrEmpty(direct)) return direct;

        var users = await db.AppUsers.AsNoTracking().ToListAsync();
        var memberIds = users.Where(u => u.MemberId.HasValue).Select(u => u.MemberId!.Value).Distinct().ToList();
        var members = await db.Members.AsNoTracking()
            .Where(m => memberIds.Contains(m.MemberID))
            .ToListAsync();

        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users)
        {
            if (!string.IsNullOrWhiteSpace(u.Email) && string.Equals(u.Email.Trim(), input, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(u.Username);
                continue;
            }

            if (!u.MemberId.HasValue) continue;
            var m = members.FirstOrDefault(x => x.MemberID == u.MemberId.Value);
            if (m == null) continue;

            var fullName = $"{m.FirstName} {m.LastName}".Trim();
            var fullNameWithSuffix = $"{m.FirstName} {m.LastName} {m.Suffix}".Trim();
            if (string.Equals(fullName, input, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullNameWithSuffix, input, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(u.Username);
            }
        }

        // Only convert on an unambiguous match; otherwise keep what was entered.
        return matches.Count == 1 ? matches.First() : input;
    }

    /// <summary>
    /// Returns the bartender (resolved to username) from the latest POS Z-report that recorded
    /// hours for the given business date and shift, or null if none exists.
    /// Uses the same shift windows as PosApiController Z-report sync:
    /// Day = 05:00-19:00 on the date; Night = 19:00 on the date to 05:00 the next day.
    /// The Z-report closeout is the authoritative source for who worked and how many hours.
    /// </summary>
    public static async Task<string?> GetZReportOwnerAsync(GfcDbContext db, DateTime businessDate, string? shift)
    {
        var date = businessDate.Date;
        DateTime from, to;
        if (string.Equals(shift, "Day", StringComparison.OrdinalIgnoreCase))
        {
            from = date.AddHours(5);
            to = date.AddHours(19);
        }
        else if (string.Equals(shift, "Night", StringComparison.OrdinalIgnoreCase))
        {
            from = date.AddHours(19);
            to = date.AddDays(1).AddHours(5);
        }
        else
        {
            return null;
        }

        var bartender = await db.PosZReports.AsNoTracking()
            .Where(z => z.Timestamp >= from && z.Timestamp < to &&
                        z.HoursWorked.HasValue && z.HoursWorked.Value > 0 &&
                        z.BartenderName != null && z.BartenderName != "")
            .OrderByDescending(z => z.Timestamp)
            .Select(z => z.BartenderName)
            .FirstOrDefaultAsync();

        return string.IsNullOrWhiteSpace(bartender) ? null : await ResolveUsernameAsync(db, bartender);
    }
}
