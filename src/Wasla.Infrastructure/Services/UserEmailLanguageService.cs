using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>Reads and writes <c>AppUsers.EmailLanguage</c> in the tenant's own database (WAS-300).</summary>
public sealed class UserEmailLanguageService : IUserEmailLanguageService
{
    private readonly ITenantDbContextFactory _tenantDbs;
    private readonly TimeProvider _time;

    public UserEmailLanguageService(ITenantDbContextFactory tenantDbs, TimeProvider time)
    {
        _tenantDbs = tenantDbs;
        _time = time;
    }

    public async Task<UserEmailLanguageSetting?> GetAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        await using var db = await _tenantDbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var user = await db.AppUsers
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.EmailLanguage })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (user is null)
            return null;

        var saved = user.EmailLanguage is { } language && Enum.IsDefined(language) ? language : (EmailLanguage?)null;
        return new UserEmailLanguageSetting(saved, EmailLanguages.Resolve(saved));
    }

    public async Task<bool> SetAsync(Guid tenantId, Guid userId, EmailLanguage language, CancellationToken ct)
    {
        if (!Enum.IsDefined(language))
            throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown email language.");

        await using var db = await _tenantDbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        var updated = await db.AppUsers
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.EmailLanguage, language)
                .SetProperty(u => u.UpdatedAt, now), ct)
            .ConfigureAwait(false);
        return updated == 1;
    }
}
