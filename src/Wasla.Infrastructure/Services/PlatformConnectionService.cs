using Microsoft.EntityFrameworkCore;
using FluentValidation;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.PlatformConnections;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed class PlatformConnectionService : IPlatformConnectionService
{
    /// <summary>
    /// The address Wasla names as the executor (<c>x-executor-user</c>) on every Trendyol GO call. It is Wasla's, not the
    /// restaurant's: the restaurant is not asked for it. Saving a Trendyol GO connection, on create and on every edit,
    /// stores this address; other platforms store none.
    /// </summary>
    public const string TrendyolGoExecutorEmail = "integration@wasla.tr";

    private static string? ExecutorEmailFor(FoodPlatform platform) =>
        platform == FoodPlatform.TrendyolYemek ? TrendyolGoExecutorEmail : null;

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly ISecretManager _secret;
    private readonly IValidator<CreatePlatformConnectionCommand> _validator;
    private readonly ITenantProductReader? _products;
    private readonly IYemeksepetiSetupRetirement? _yemeksepetiSetups;
    private readonly IStoreChangeRequestClosure? _storeChanges;

    public PlatformConnectionService(
        ITenantDbContextFactory dbFactory,
        ISecretManager secret,
        IValidator<CreatePlatformConnectionCommand> validator,
        ITenantProductReader? products = null,
        IYemeksepetiSetupRetirement? yemeksepetiSetups = null,
        IStoreChangeRequestClosure? storeChanges = null)
    {
        _dbFactory = dbFactory;
        _secret = secret;
        _validator = validator;
        _products = products;
        _yemeksepetiSetups = yemeksepetiSetups;
        _storeChanges = storeChanges;
    }

    /// <summary>
    /// WAS-328: Yemeksepeti is connected by the restaurant's link or code (<c>IYemeksepetiConnectionService</c>), with a
    /// Wasla-generated Remote ID and Wasla's plugin credentials on the server. This generic path never creates or edits a
    /// Yemeksepeti connection, so no restaurant's connection row ever holds a Yemeksepeti credential. The value is the
    /// resource key of the message.
    /// </summary>
    public const string YemeksepetiConnectsByLinkKey = CreatePlatformConnectionCommandValidator.YemeksepetiConnectsByLinkKey;

    private static CreatePlatformConnectionResult YemeksepetiConnectsByLink() =>
        new() { Succeeded = false, ErrorCode = "Validation", ErrorMessage = YemeksepetiConnectsByLinkKey };

    /// <summary>
    /// WAS-235: a tenant that is not assigned to Wasla Orders cannot create, edit, reactivate or remove a platform
    /// connection; it is answered as not found, like an inactive tenant. Without a reader (tests that build the service
    /// directly) every tenant is served, as before.
    /// </summary>
    private async Task<bool> RefusesTenantAsync(Guid tenantId, CancellationToken ct) =>
        _products is not null && !await _products.IsOrdersTenantAsync(tenantId, ct);

    private static CreatePlatformConnectionResult NotFound() =>
        new() { Succeeded = false, ErrorCode = "NotFound", ErrorMessage = "Not found." };

    public async Task<IReadOnlyList<PlatformConnectionResult>> GetListAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        return await db.PlatformConnections.AsNoTracking()
            .OrderBy(p => p.Platform)
            .ThenBy(p => p.StoreId)
            .Select(p => new PlatformConnectionResult(
                p.Id,
                p.Platform,
                p.StoreId,
                p.IsActive,
                p.LastSyncAttempt,
                p.LastSuccessfulSync,
                p.ConsecutiveFailures,
                p.CircuitOpenUntil,
                p.SyncIntervalSeconds))
            .ToListAsync(ct);
    }

    public async Task<PlatformConnectionDetailResult?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var row = await db.PlatformConnections.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new
            {
                Detail = new PlatformConnectionDetailResult(
                    p.Id,
                    p.Platform,
                    p.StoreId,
                    p.IsActive,
                    p.SyncIntervalSeconds,
                    p.SupplierId,
                    p.EncryptedApiKey != "",
                    p.EncryptedApiSecret != "",
                    false),
                p.LastSuccessfulSync
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        // A Yemeksepeti connection's lock is its setup's (WAS-347), which this path does not read: its page asks the
        // Yemeksepeti service. Every other platform locks at its first successful order check.
        return row.Detail with
        {
            StoreLocked = row.Detail.Platform != FoodPlatform.Yemeksepeti
                          && PlatformStoreLockRules.IsPolledConnectionLocked(row.LastSuccessfulSync)
        };
    }

    public async Task<CreatePlatformConnectionResult> CreateAsync(Guid tenantId, CreatePlatformConnectionCommand command, CancellationToken ct)
    {
        if (command.Platform == FoodPlatform.Yemeksepeti)
            return YemeksepetiConnectsByLink();

        var validation = await _validator.ValidateAsync(command, ct);
        if (!validation.IsValid)
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Validation",
                ErrorMessage = validation.Errors.FirstOrDefault()?.ErrorMessage ?? "Validation failed."
            };
        }

        if (await RefusesTenantAsync(tenantId, ct))
            return NotFound();

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        var storeId = (command.StoreId ?? string.Empty).Trim();

        var exists = await db.PlatformConnections
            .AnyAsync(p => p.Platform == command.Platform, ct);
        if (exists)
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Duplicate",
                ErrorMessage = null
            };
        }

        var (encKey, keyVer1) = await _secret.EncryptAsync(CredentialAsStored(command.ApiKey), ct);
        var (encSecret, keyVer2) = await _secret.EncryptAsync(CredentialAsStored(command.ApiSecret), ct);
        var keyVer = Math.Max(keyVer1, keyVer2);

        var now = DateTime.UtcNow;
        var entity = new Wasla.Domain.Entities.TenantDb.PlatformConnection
        {
            Platform = command.Platform,
            StoreId = storeId,
            SupplierId = string.IsNullOrWhiteSpace(command.SupplierId) ? null : command.SupplierId.Trim(),
            ExecutorEmail = ExecutorEmailFor(command.Platform),
            EncryptedApiKey = encKey,
            EncryptedApiSecret = encSecret,
            EncryptionKeyVersion = keyVer,
            // Always active: a connected platform always delivers its orders (WAS-343).
            IsActive = true,
            // Internal default: tenant UI must not control sync interval.
            // TODO: Move SyncIntervalSeconds management to central admin/internal configuration if needed.
            SyncIntervalSeconds = 30,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.PlatformConnections.Add(entity);
        var duplicate = await SaveOrPlatformDuplicateAsync(db, ct);
        if (duplicate is not null)
            return duplicate;

        return new CreatePlatformConnectionResult { Succeeded = true, Id = entity.Id };
    }

    public async Task<CreatePlatformConnectionResult> UpdateAsync(Guid tenantId, Guid id, UpdatePlatformConnectionCommand command, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, ct))
            return NotFound();

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var entity = await db.PlatformConnections.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (entity is null)
        {
            return new CreatePlatformConnectionResult { Succeeded = false, ErrorCode = "NotFound", ErrorMessage = "Not found." };
        }

        // Platform identifies the connection row and is immutable after creation.
        // A different posted platform must fail before any field is written, including
        // when the target platform has no connection yet.
        if (command.Platform != entity.Platform)
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "PlatformImmutable",
                ErrorMessage = null
            };
        }

        // WAS-328: a Yemeksepeti connection's store id is the Remote ID Wasla generated and it holds no credential, so
        // nothing on this path may change it.
        if (entity.Platform == FoodPlatform.Yemeksepeti)
            return YemeksepetiConnectsByLink();

        // Credentials: a blank value keeps the stored one, a non-blank value replaces only that credential. The
        // effective pair (stored plus replacements) is checked before any field is written, so a refused edit leaves
        // the whole row, credentials included, as it was. Replacements are stored trimmed, as on create.
        // StoreId scopes the provider fetch and the ownership check of every fetched order (WAS-18). The create rule
        // applies to edits too, before any field is written; the Web edit form already requires it.
        if (string.IsNullOrWhiteSpace(command.StoreId))
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Validation",
                ErrorMessage = "Validation.StoreIdRequired"
            };
        }

        // SupplierId: the create limit, measured as it is stored (trimmed), applies to edits too, before any field is
        // written. Null keeps the stored value and blank clears it, so neither is ever too long.
        if (CreatePlatformConnectionCommandValidator.IsSupplierIdTooLong(command.SupplierId))
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Validation",
                ErrorMessage = "Validation.SupplierIdMaxLength"
            };
        }

        // WAS-347: once the connection has connected for the first time, its store is locked. An edit that would change
        // the store id or the supplier id is refused before any field is written, credentials included; the restaurant
        // asks the Wasla team for a store change instead. The same store sent back (the page's read-only fields) is no
        // change, and the stored values are kept as they are.
        var storeLocked = PlatformStoreLockRules.IsPolledConnectionLocked(entity.LastSuccessfulSync);
        var postedStoreId = command.StoreId.Trim();
        var postedSupplierId = command.SupplierId is null ? entity.SupplierId : (string.IsNullOrWhiteSpace(command.SupplierId) ? null : command.SupplierId.Trim());
        var sameStore = OrderStoreIdentity.SameStore(postedStoreId, postedSupplierId, entity);
        if (storeLocked && !sameStore)
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "StoreLocked",
                ErrorMessage = PlatformStoreLockRules.StoreLockedKey
            };
        }

        // StoreId: the create limit, measured as it is stored (trimmed), applies to an edit that changes it, before any
        // field is written. A longer value stored before this check may be sent back unchanged, so its credentials can
        // still be replaced; a locked store is never written.
        if (!storeLocked
            && postedStoreId.Length > StoreChangeRequestRules.StoreIdMaxLength
            && !string.Equals(postedStoreId, entity.StoreId.Trim(), StringComparison.Ordinal))
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Validation",
                ErrorMessage = "Validation.StoreIdMaxLength"
            };
        }

        var newApiKey = string.IsNullOrWhiteSpace(command.ApiKey) ? null : CredentialAsStored(command.ApiKey);
        var newApiSecret = string.IsNullOrWhiteSpace(command.ApiSecret) ? null : CredentialAsStored(command.ApiSecret);
        var credentialError =
            CredentialError(newApiKey, entity.EncryptedApiKey, "Validation.ApiKeyRequired", "Validation.ApiKeyMaxLength")
            ?? CredentialError(newApiSecret, entity.EncryptedApiSecret, "Validation.ApiSecretRequired", "Validation.ApiSecretMaxLength");
        if (credentialError is not null)
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Validation",
                ErrorMessage = credentialError
            };
        }

        if (!storeLocked)
        {
            entity.StoreId = postedStoreId;
            entity.SupplierId = postedSupplierId;
        }

        // Tenant UI must not be able to change provider/internal knobs. API/internal callers can still opt-in by sending values.
        if (command.SyncIntervalSeconds.HasValue)
            entity.SyncIntervalSeconds = command.SyncIntervalSeconds.Value;

        entity.ExecutorEmail = ExecutorEmailFor(entity.Platform);

        entity.UpdatedAt = DateTime.UtcNow;

        // Secrets: never return existing secrets; if omitted, keep existing; if provided, replace only that value.
        var keyVerMax = entity.EncryptionKeyVersion;

        if (newApiKey is not null)
        {
            var (encKey, keyVer) = await _secret.EncryptAsync(newApiKey, ct);
            entity.EncryptedApiKey = encKey;
            keyVerMax = Math.Max(keyVerMax, keyVer);
        }

        if (newApiSecret is not null)
        {
            var (encSecret, keyVer) = await _secret.EncryptAsync(newApiSecret, ct);
            entity.EncryptedApiSecret = encSecret;
            keyVerMax = Math.Max(keyVerMax, keyVer);
        }

        entity.EncryptionKeyVersion = keyVerMax;

        var duplicate = await SaveOrPlatformDuplicateAsync(db, ct);
        if (duplicate is not null)
            return duplicate;

        return new CreatePlatformConnectionResult { Succeeded = true, Id = entity.Id };
    }

    /// <summary>
    /// A typed credential as it is stored: without the spaces and line breaks around it that are copied along from the
    /// platform's panel (WAS-374). The clients send the stored value as it is, inside the Basic credentials, so the
    /// platform would refuse them. A value stored before is not changed.
    /// </summary>
    private static string CredentialAsStored(string typed) => typed.Trim();

    /// <summary>The resource key of the problem with one effective credential, or null when it is usable.</summary>
    private static string? CredentialError(string? replacement, string stored, string requiredKey, string maxLengthKey)
    {
        if (replacement is null)
            return stored.Length == 0 ? requiredKey : null;
        return replacement.Length > CreatePlatformConnectionCommandValidator.MaxCredentialLength ? maxLengthKey : null;
    }

    private static async Task<CreatePlatformConnectionResult?> SaveOrPlatformDuplicateAsync(
        TenantDbContext db,
        CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException ex) when (PlatformConnectionUniqueViolation.IsPlatformUnique(ex))
        {
            return new CreatePlatformConnectionResult
            {
                Succeeded = false,
                ErrorCode = "Duplicate",
                ErrorMessage = null
            };
        }
    }

    public async Task<bool> RemoveAsync(Guid tenantId, Guid id, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, ct))
            return false;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var platform = await db.PlatformConnections.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => (FoodPlatform?)p.Platform)
            .SingleOrDefaultAsync(ct);

        // One statement by id: a repeated or concurrent removal deletes nothing and reports false, and a connection
        // created again for the same platform has a new id, so a stale confirmation can never remove it.
        if (await db.PlatformConnections.Where(p => p.Id == id).ExecuteDeleteAsync(ct) == 0)
            return false;

        // WAS-328: the removed Yemeksepeti connection's setup is retired, so its Remote ID routes no order and is never
        // given again. If this fails the connection is still gone, and a setup without a connection routes nothing; the
        // next request retires it.
        if (platform == FoodPlatform.Yemeksepeti && _yemeksepetiSetups is not null)
            await _yemeksepetiSetups.RetireAsync(tenantId, CancellationToken.None);

        // WAS-347: an open store change request is about this connection, which is gone: it is withdrawn. Removing and
        // connecting again stays the restaurant's own step, with any store (owner decision, 2026-12-24).
        if (_storeChanges is not null)
            await _storeChanges.WithdrawForRemovedConnectionAsync(tenantId, id, CancellationToken.None);

        return true;
    }
}

