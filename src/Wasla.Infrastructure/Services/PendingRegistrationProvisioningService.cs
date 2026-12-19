using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Onboarding;
using Wasla.Domain.Entities.Central;
using TenantEntity = Wasla.Domain.Entities.Central.Tenant;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Shared provisioning service. Called by both Wasla.Cli (provision-signup-request) and the
/// Central Admin web UI. Contains only reusable orchestration — no CLI argument parsing or console output.
/// </summary>
public sealed class PendingRegistrationProvisioningService : IPendingRegistrationProvisioningService
{
    private readonly CentralDbContext _central;
    private readonly ISecretManager _secret;
    private readonly TenantOnboardingOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private readonly ITenantDatabaseProvisioningOperations _tenantDatabaseOperations;
    private readonly ILogger<PendingRegistrationProvisioningService> _logger;

    public PendingRegistrationProvisioningService(
        CentralDbContext central,
        ISecretManager secret,
        IOptions<TenantOnboardingOptions> options,
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        ITenantDatabaseProvisioningOperations tenantDatabaseOperations,
        ILogger<PendingRegistrationProvisioningService> logger)
    {
        _central = central;
        _secret = secret;
        _options = options.Value;
        _configuration = configuration;
        _serviceProvider = serviceProvider;
        _tenantDatabaseOperations = tenantDatabaseOperations;
        _logger = logger;
    }

    public async Task<ProvisioningResult> ProvisionAsync(
        Guid registrationId,
        bool force = false,
        string? sqlServerOverride = null,
        string? sqlAuthOverride = null,
        string? panelLoginUrl = null,
        CancellationToken ct = default)
    {
        // Taken before the registration is read: a later attempt then sees the finished result and reports
        // AlreadyProvisioned, and a simultaneous one is refused before any database work (WAS-93).
        await using var attemptLock = await ProvisioningRegistrationLock
            .TryAcquireAsync(_central, registrationId, ct)
            .ConfigureAwait(false);
        if (attemptLock is null)
            return ProvisioningResult.NotEligible(
                "Another provisioning attempt for this registration is in progress. Check the registration again when it finishes.");

        var registration = await _central.PendingRegistrations
            .FirstOrDefaultAsync(r => r.Id == registrationId, ct)
            .ConfigureAwait(false);

        if (registration is null)
            return ProvisioningResult.NotFound();

        // Idempotent: already provisioned with valid tenant
        if (registration.Status == PendingRegistrationStatus.Provisioned)
        {
            if (registration.TenantId is { } existingId)
            {
                var existing = await _central.Tenants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == existingId, ct)
                    .ConfigureAwait(false);
                if (existing is not null)
                    return ProvisioningResult.AlreadyProvisioned(existing.Id, existing.Name, existing.PrimaryDomain);
            }

            if (!force)
                return ProvisioningResult.NotEligible(
                    "Registration is marked Provisioned but the tenant record is missing. Use --force to retry.");
        }
        else if (registration.Status == PendingRegistrationStatus.PaymentSucceeded
                 && registration.TenantId is { } linkedTenantId)
        {
            // Status is PaymentSucceeded but tenant row already exists — fix the status
            var linked = await _central.Tenants
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == linkedTenantId, ct)
                .ConfigureAwait(false);
            if (linked is not null)
            {
                registration.Status = PendingRegistrationStatus.Provisioned;
                registration.ProvisionedAtUtc ??= DateTime.UtcNow;
                await _central.SaveChangesAsync(ct).ConfigureAwait(false);
                return ProvisioningResult.AlreadyProvisioned(linked.Id, linked.Name, linked.PrimaryDomain);
            }
        }
        else if (registration.Status is not (PendingRegistrationStatus.PaymentSucceeded or PendingRegistrationStatus.PilotInvited))
        {
            return ProvisioningResult.NotEligible(
                $"Registration must be in PaymentSucceeded or PilotInvited status before provisioning. Current status: {registration.Status}.");
        }

        // A free pilot (PilotInvited) is prepared without an owner account and without any payment: the invited owner
        // activates the first account by completing the signup form (PilotInvitationCompletion).
        var pilot = registration.Status == PendingRegistrationStatus.PilotInvited;

        var fieldError = ValidateRequiredFields(registration, pilot);
        if (fieldError is not null)
            return ProvisioningResult.ValidationError(fieldError);

        var dbName = registration.DatabaseName.Trim();

        // Never CentralDb or a SQL Server system database, whatever the registration row says (WAS-93).
        var nameError = TenantDatabaseNames.GetRejectionReason(dbName, CentralCatalog());
        if (nameError is not null)
            return ProvisioningResult.ValidationError(nameError);

        // An explicitly configured SQL Server only; no built-in LocalDB or '.' default (WAS-93).
        var serverResolution = TenantSqlServerConfiguration.Resolve(
            sqlServerOverride,
            _configuration[TenantSqlServerConfiguration.ServerInstanceKey]);
        if (!serverResolution.IsResolved)
            return ProvisioningResult.ValidationError(serverResolution.Error!);
        var server = serverResolution.Server!;

        var uniquenessError = await ValidateUniquenessAsync(registration, ct).ConfigureAwait(false);
        if (uniquenessError is not null)
            return ProvisioningResult.ValidationError(uniquenessError);

        var sqlAuth = ResolveAuth(sqlAuthOverride);

        _logger.LogInformation(
            "Provisioning registration {RegistrationId} for slug {Slug}",
            registration.Id, registration.Slug);

        try
        {
            var tenantDatabase = await _tenantDatabaseOperations
                .ProvisionAsync(registration, server, sqlAuth, dbName, createOwner: !pilot, ct)
                .ConfigureAwait(false);

            var (encrypted, keyVersion) = await _secret.EncryptAsync(tenantDatabase.ConnectionString, ct).ConfigureAwait(false);

            var tenantId = registration.TenantId ?? Guid.NewGuid();
            var trialDays = _options.TrialDays;
            var now = DateTime.UtcNow;

            var tenant = new TenantEntity
            {
                Id = tenantId,
                Name = registration.BusinessName.Trim(),
                Slug = registration.Slug.Trim(),
                PrimaryDomain = registration.PrimaryDomain.Trim(),
                DatabaseName = dbName,
                EncryptedConnectionString = encrypted,
                EncryptionKeyVersion = keyVersion,
                SchemaVersion = TenantDbSchemaVersions.Current,
                LastMigrationAt = tenantDatabase.MigratedAtUtc,
                LastMigrationResult = "Success",
                IsActive = true,
                // A pilot pays nothing and is not shown as paid or trialing: it keeps the values add-tenant leaves.
                BillingPaymentStatus = pilot ? default : TenantBillingPaymentStatus.Paid,
                ProvisioningStatus = ProvisioningStatus.Completed,
                SubscriptionStatus = pilot ? default : SubscriptionStatus.Trialing,
                CreatedAt = now,
                UpdatedAt = now
            };

            // The tenant row, its membership and the registration's Provisioned status are stored together or not at
            // all. A failure leaves the registration PaymentSucceeded with no tenant row, so a retry of this same
            // registration resumes the database it marked; unique indexes stop a concurrent second attempt (WAS-93).
            await using var transaction = await _central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            _central.Tenants.Add(tenant);
            await _central.SaveChangesAsync(ct).ConfigureAwait(false);

            await TenantMembershipRecords.EnsureAsync(
                _central,
                tenantId,
                new TenantMembershipSeed(
                    PlanCode: registration.PlanCode.Trim(),
                    BillingPeriod: registration.BillingPeriod.Trim(),
                    // A pilot is active without a trial end, like an operator-provisioned tenant.
                    Status: pilot ? MembershipStatus.Active : MembershipStatus.Trial,
                    TrialEndsAt: pilot ? null : now.AddDays(trialDays),
                    OwnerEmail: pilot ? null : registration.OwnerEmail.Trim(),
                    BusinessPhone: pilot ? null : registration.BusinessPhone.Trim(),
                    City: registration.City.Trim(),
                    Country: registration.Country.Trim(),
                    BusinessType: Truncate(registration.BusinessType, 100)),
                now,
                ct).ConfigureAwait(false);

            registration.Status = PendingRegistrationStatus.Provisioned;
            registration.TenantId = tenantId;
            registration.ProvisionedAtUtc = now;
            await _central.SaveChangesAsync(ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);

            // A pilot has no owner account yet; its owner signs in straight from the completed form.
            if (!pilot)
                await TrySendPanelReadyEmailAsync(registration, panelLoginUrl, ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Registration {RegistrationId} provisioned. TenantId={TenantId} Domain={Domain}",
                registration.Id, tenantId, tenant.PrimaryDomain);

            return ProvisioningResult.Success(tenantId, tenant.Name, tenant.PrimaryDomain);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or DbUpdateException)
        {
            var safeMessage = SanitizeError(ex);
            _logger.LogError(
                "Provisioning failed for registration {RegistrationId}: {ExceptionType}: {Message}",
                registrationId, ex.GetType().Name, safeMessage);
            return ProvisioningResult.Failure(safeMessage);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unexpected provisioning error for registration {RegistrationId}: {ExceptionType}",
                registrationId, ex.GetType().Name);
            return ProvisioningResult.Failure("An unexpected error occurred during provisioning.");
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }

    /// <summary>The catalog CentralDb connects to; empty when unknown, which <see cref="TenantDatabaseNames"/> refuses.</summary>
    private string? CentralCatalog() => _central.Database.GetDbConnection().Database;

    private string ResolveAuth(string? sqlAuthOverride)
    {
        if (!string.IsNullOrWhiteSpace(sqlAuthOverride))
            return sqlAuthOverride.Trim();

        return _options.SqlAuth;
    }

    private static string? ValidateRequiredFields(PendingRegistration r, bool pilot)
    {
        if (pilot)
        {
            // The owner's email, password and phones arrive with the completed form, after provisioning.
            if (string.IsNullOrWhiteSpace(r.BusinessName)) return "BusinessName is required.";
            if (string.IsNullOrWhiteSpace(r.Slug)) return "Slug is required.";
            if (string.IsNullOrWhiteSpace(r.PrimaryDomain)) return "PrimaryDomain is required.";
            if (string.IsNullOrWhiteSpace(r.DatabaseName)) return "DatabaseName is required.";
            if (string.IsNullOrWhiteSpace(r.PlanCode)) return "PlanCode is required.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(r.BusinessName)) return "BusinessName is required.";
        if (string.IsNullOrWhiteSpace(r.Slug)) return "Slug is required.";
        if (string.IsNullOrWhiteSpace(r.PrimaryDomain)) return "PrimaryDomain is required.";
        if (string.IsNullOrWhiteSpace(r.DatabaseName)) return "DatabaseName is required.";
        if (string.IsNullOrWhiteSpace(r.OwnerEmail)) return "OwnerEmail is required.";
        if (string.IsNullOrWhiteSpace(r.OwnerFullName)) return "OwnerFullName is required.";
        if (string.IsNullOrWhiteSpace(r.PasswordHash)) return "PasswordHash is required.";
        if (string.IsNullOrWhiteSpace(r.PlanCode)) return "PlanCode is required.";
        if (string.IsNullOrWhiteSpace(r.BillingPeriod)) return "BillingPeriod is required.";
        return null;
    }

    private async Task<string?> ValidateUniquenessAsync(
        PendingRegistration registration,
        CancellationToken ct)
    {
        var slug = registration.Slug.Trim();
        var domain = registration.PrimaryDomain.Trim();
        var dbName = registration.DatabaseName.Trim();

        var bySlug = await _central.Tenants.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Slug == slug, ct).ConfigureAwait(false);
        if (bySlug is not null && bySlug.Id != registration.TenantId)
            return $"A tenant with slug '{slug}' already exists (TenantId={bySlug.Id}).";

        var byDomain = await _central.Tenants.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PrimaryDomain == domain, ct).ConfigureAwait(false);
        if (byDomain is not null && byDomain.Id != registration.TenantId)
            return $"A tenant with primary domain '{domain}' already exists (TenantId={byDomain.Id}).";

        var byDb = await _central.Tenants.AsNoTracking()
            .FirstOrDefaultAsync(t => t.DatabaseName == dbName, ct).ConfigureAwait(false);
        if (byDb is not null && byDb.Id != registration.TenantId)
            return $"A tenant with database name '{dbName}' already exists (TenantId={byDb.Id}).";

        var pendingConflict = await _central.PendingRegistrations.AsNoTracking()
            .Where(p => p.Id != registration.Id)
            .Where(PendingRegistrationReservations.HoldsReservation(DateTime.UtcNow))
            .AnyAsync(p => p.Slug == slug || p.PrimaryDomain == domain, ct).ConfigureAwait(false);
        if (pendingConflict)
            return "Another active pending registration reserves the same slug or domain.";

        // A database name belongs to one registration, whatever that registration's status: a database a cancelled or
        // expired registration's attempt created must not become another registration's database.
        var databaseNameConflict = await _central.PendingRegistrations.AsNoTracking()
            .AnyAsync(p => p.Id != registration.Id && p.DatabaseName == dbName, ct).ConfigureAwait(false);
        if (databaseNameConflict)
            return $"Another pending registration uses database name '{dbName}'.";

        return null;
    }

    private async Task TrySendPanelReadyEmailAsync(
        Domain.Entities.Central.PendingRegistration registration,
        string? panelLoginUrl,
        CancellationToken ct)
    {
        try
        {
            var factory = _serviceProvider.GetService(typeof(ProvisioningEmailFactory)) as ProvisioningEmailFactory;
            var sender = _serviceProvider.GetService(typeof(IEmailSender)) as IEmailSender;
            if (factory is null || sender is null) return;

            var message = factory.BuildPanelReadyEmail(registration, panelLoginUrl);
            await sender.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "PanelReady email failed for registration {RegistrationId} (provisioning itself succeeded). FailureCategory={FailureCategory} ExceptionType={ExceptionType}",
                registration.Id,
                SmtpFailureClassifier.Classify(ex),
                ex.GetType().Name);
        }
    }

    private static string SanitizeError(Exception ex)
    {
        var msg = (ex.Message ?? "Unknown error").Replace("\r", " ").Replace("\n", " ").Trim();
        msg = Regex.Replace(
            msg,
            @"(?i)\b(password|pwd|secret|token)\s*=\s*[^;,\s]+",
            "$1=[redacted]");
        return msg.Length <= 500 ? msg : msg[..500];
    }
}
