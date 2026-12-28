using GFC.Accounting.Data;
using GFC.Accounting.Models;
using Microsoft.EntityFrameworkCore;

namespace GFC.Accounting.Services.Security;

public interface IAccountingAuditService
{
    Task LogAsync(string action, string entityType, string entityId, string? details = null);
    Task LogRevealAsync(string entityType, string entityId, string fieldName);
    Task<List<AccountingAuditLog>> GetRecentAsync(int take = 50);
}

/// <summary>
/// Writes immutable audit entries to <c>accounting.AccountingAuditLog</c>, including
/// every click-to-reveal of masked SSN/TIN/bank fields.
/// </summary>
public class AccountingAuditService : IAccountingAuditService
{
    private readonly IDbContextFactory<AccountingDbContext> _dbFactory;
    private readonly IAccountingPermissionGuard _permissionGuard;

    public AccountingAuditService(
        IDbContextFactory<AccountingDbContext> dbFactory,
        IAccountingPermissionGuard permissionGuard)
    {
        _dbFactory = dbFactory;
        _permissionGuard = permissionGuard;
    }

    public async Task LogAsync(string action, string entityType, string entityId, string? details = null)
    {
        var user = await _permissionGuard.GetCurrentUserAsync();
        await using var db = await _dbFactory.CreateDbContextAsync();

        db.AuditLogs.Add(new AccountingAuditLog
        {
            UserId = user.UserId,
            Username = user.Username,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Details = details,
            IpAddress = user.IpAddress,
            TimestampUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync();
    }

    public async Task LogRevealAsync(string entityType, string entityId, string fieldName)
    {
        await _permissionGuard.EnsureAccessAsync($"Reveal:{entityType}.{fieldName}");
        await LogAsync("REVEAL_SENSITIVE", entityType, entityId, $"Revealed masked field: {fieldName}");
    }

    public async Task<List<AccountingAuditLog>> GetRecentAsync(int take = 50)
    {
        await _permissionGuard.EnsureAccessAsync("ViewAuditLog");
        await using var db = await _dbFactory.CreateDbContextAsync();

        return await db.AuditLogs
            .AsNoTracking()
            .OrderByDescending(x => x.TimestampUtc)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync();
    }
}
