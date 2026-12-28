namespace GFC.Accounting.Services.Security;

/// <summary>
/// Scoped UI preferences for the current Blazor circuit (compact/accountant table density, search text, etc.).
/// </summary>
public class AccountingUiState
{
    public bool CompactDensity { get; private set; }
    public string SearchQuery { get; set; } = string.Empty;
    public string ActivePayPeriodLabel { get; set; } = GetCurrentBiweeklyLabel();
    public bool IsNewDrawerOpen { get; private set; }

    public event Action? OnChanged;

    public void ToggleDensity()
    {
        CompactDensity = !CompactDensity;
        OnChanged?.Invoke();
    }

    public void OpenNewDrawer()
    {
        IsNewDrawerOpen = true;
        OnChanged?.Invoke();
    }

    public void CloseNewDrawer()
    {
        IsNewDrawerOpen = false;
        OnChanged?.Invoke();
    }

    private static string GetCurrentBiweeklyLabel()
    {
        var today = DateTime.Today;
        var diff = ((int)today.DayOfWeek - (int)DayOfWeek.Sunday + 7) % 7;
        var start = today.AddDays(-diff);
        var end = start.AddDays(13);
        return $"{start:MMM d} – {end:MMM d, yyyy}";
    }
}
