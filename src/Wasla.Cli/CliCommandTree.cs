using System.CommandLine;
using System.CommandLine.Invocation;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Contact;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Services;

namespace Wasla.Cli;

/// <summary>
/// The registered command tree. <c>Program.cs</c> handles help, unknown commands and the master key before it invokes
/// this tree; the handlers use the host only when they run.
/// </summary>
internal static class CliCommandTree
{
    public static RootCommand Build(IHost host)
    {
        // --- provision-signup-request ---
        var provisionSignupRequest = new Command(
            "provision-signup-request",
            "Provision a paid PendingRegistration into a live tenant (DB + central registry + owner user), or prepare a pilot invitation's tenant without an owner user.");

        var optRegistrationId = new Option<Guid>("--registration-id", "PendingRegistration id (GUID)") { IsRequired = true };
        var optPsrDryRun = new Option<bool>("--dry-run", "Validate only; do not create database, tenant, or user");
        var optPsrForce = new Option<bool>("--force", "Retry a registration marked Provisioned without a tenant row. Never adopts a database Wasla did not create for this registration");
        var optPsrSqlServer = new Option<string?>("--sql-server", "SQL Server instance for the tenant database; required unless TenantDb:ServerInstance is configured (no default)");
        var optPsrSqlAuth = new Option<string>("--sql-auth", () => "trusted", "Trusted Windows auth, or 'sql:username:password'");

        provisionSignupRequest.AddOption(optRegistrationId);
        provisionSignupRequest.AddOption(optPsrDryRun);
        provisionSignupRequest.AddOption(optPsrForce);
        provisionSignupRequest.AddOption(optPsrSqlServer);
        provisionSignupRequest.AddOption(optPsrSqlAuth);

        provisionSignupRequest.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ProvisionSignupRequestAsync(
                host,
                p.GetValueForOption(optRegistrationId),
                p.GetValueForOption(optPsrDryRun),
                p.GetValueForOption(optPsrForce),
                p.GetValueForOption(optPsrSqlServer),
                p.GetValueForOption(optPsrSqlAuth) ?? "trusted",
                context.GetCancellationToken());
        });

        // --- create-pilot-invitation / renew-pilot-invitation ---
        var createPilotInvitation = new Command(
            "create-pilot-invitation",
            "Create a single-use, time-limited free pilot invitation for one restaurant with a fixed panel address; prints the link once.");
        var optPiSlug = new Option<string>("--slug", "Fixed panel address label, e.g. hardal-burger") { IsRequired = true };
        var optPiBusinessName = new Option<string>("--business-name", "Restaurant name to prefill") { IsRequired = true };
        var optPiOwnerName = new Option<string>("--owner-name", "Owner full name to prefill") { IsRequired = true };
        var optPiCity = new Option<string>("--city", "City (Türkiye reference catalog name) to prefill") { IsRequired = true };
        var optPiDistrict = new Option<string>("--district", "District (catalog name in that city) to prefill") { IsRequired = true };
        var optPiNeighborhood = new Option<string?>("--neighborhood", "Neighbourhood to prefill");
        var optPiStreet = new Option<string?>("--street-address", "Street address to prefill");
        var optPiPostalCode = new Option<string?>("--postal-code", "Postal code to prefill");
        var optPiAddressNote = new Option<string?>("--address-note", "Address note to prefill");
        var optPiPlan = new Option<string>("--plan", "Plan code recorded for the free pilot: Starter, Pro or ProPlus (no default)") { IsRequired = true };
        var optPiValidDays = new Option<int>("--valid-days", () => 7, "Days the invitation stays valid (1-30)");
        foreach (var option in new Option[] { optPiSlug, optPiBusinessName, optPiOwnerName, optPiCity, optPiDistrict, optPiNeighborhood, optPiStreet, optPiPostalCode, optPiAddressNote, optPiPlan, optPiValidDays })
            createPilotInvitation.AddOption(option);
        createPilotInvitation.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            var validDays = p.GetValueForOption(optPiValidDays);
            if (validDays is < 1 or > 30)
            {
                Console.Error.WriteLine("--valid-days must be from 1 to 30.");
                context.ExitCode = 2;
                return;
            }

            context.ExitCode = await CliPilotInvitationCommands.CreateAsync(
                host,
                new PilotInvitationRequest(
                    p.GetValueForOption(optPiSlug)!,
                    p.GetValueForOption(optPiBusinessName)!,
                    p.GetValueForOption(optPiOwnerName)!,
                    p.GetValueForOption(optPiCity)!,
                    p.GetValueForOption(optPiDistrict)!,
                    p.GetValueForOption(optPiNeighborhood),
                    p.GetValueForOption(optPiStreet),
                    p.GetValueForOption(optPiPostalCode),
                    p.GetValueForOption(optPiAddressNote),
                    p.GetValueForOption(optPiPlan)!,
                    TimeSpan.FromDays(validDays)),
                context.GetCancellationToken());
        });

        var renewPilotInvitation = new Command(
            "renew-pilot-invitation",
            "Replace the link of a pilot invitation that was not completed and set a new validity; the previous link stops working.");
        var optRpiRegistrationId = new Option<Guid>("--registration-id", "The pilot registration id (GUID)") { IsRequired = true };
        var optRpiValidDays = new Option<int>("--valid-days", () => 7, "Days the new link stays valid (1-30)");
        renewPilotInvitation.AddOption(optRpiRegistrationId);
        renewPilotInvitation.AddOption(optRpiValidDays);
        renewPilotInvitation.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            var validDays = p.GetValueForOption(optRpiValidDays);
            if (validDays is < 1 or > 30)
            {
                Console.Error.WriteLine("--valid-days must be from 1 to 30.");
                context.ExitCode = 2;
                return;
            }

            context.ExitCode = await CliPilotInvitationCommands.RenewAsync(
                host, p.GetValueForOption(optRpiRegistrationId), validDays, context.GetCancellationToken());
        });

        // --- add-tenant ---
        var addTenant = new Command("add-tenant", "Onboard a new tenant (DB + central registry + first admin).");

        var optName = new Option<string>("--name", "Display name") { IsRequired = true };
        var optSlug = new Option<string>("--slug", "URL-friendly slug, e.g. ahmet-pizza") { IsRequired = true };
        var optDomain = new Option<string>("--domain", "Primary domain, e.g. ahmet.Wasla.com") { IsRequired = true };
        var optAdminEmail = new Option<string>("--admin-email", "First admin user email") { IsRequired = true };
        var optAdminPassword = new Option<string>("--admin-password", "First admin password (visible in shell history)") { IsRequired = true };
        var optAdminName = new Option<string>("--admin-name", () => "Admin", "Admin full name");
        var optSqlServer = new Option<string?>("--sql-server", "SQL Server instance for the tenant database; required unless TenantDb:ServerInstance is configured (no default)");
        var optSqlAuth = new Option<string>("--sql-auth", () => "trusted", "Trusted Windows auth, or 'sql:username:password'");
        var optBusinessPhone = new Option<string?>("--business-phone", "Business phone");
        var optCity = new Option<string?>("--city", "Business city");
        var optCountry = new Option<string?>("--country", "Business country");

        addTenant.AddOption(optName);
        addTenant.AddOption(optSlug);
        addTenant.AddOption(optDomain);
        addTenant.AddOption(optAdminEmail);
        addTenant.AddOption(optAdminPassword);
        addTenant.AddOption(optAdminName);
        addTenant.AddOption(optSqlServer);
        addTenant.AddOption(optSqlAuth);
        addTenant.AddOption(optBusinessPhone);
        addTenant.AddOption(optCity);
        addTenant.AddOption(optCountry);

        addTenant.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            var name = p.GetValueForOption(optName)!;
            var slug = p.GetValueForOption(optSlug)!;
            var domain = p.GetValueForOption(optDomain)!;
            var adminEmail = p.GetValueForOption(optAdminEmail)!;
            var adminPassword = p.GetValueForOption(optAdminPassword)!;
            var adminName = p.GetValueForOption(optAdminName) ?? "Admin";
            var sqlServer = p.GetValueForOption(optSqlServer);
            var sqlAuth = p.GetValueForOption(optSqlAuth) ?? "trusted";
            var ct = context.GetCancellationToken();
            var contact = new TenantContactUpdate(
                p.GetValueForOption(optBusinessPhone),
                p.GetValueForOption(optCity),
                p.GetValueForOption(optCountry));
            context.ExitCode = await CliCommands.AddTenantAsync(
                host, name, slug, domain, adminEmail, adminPassword, adminName, sqlServer, sqlAuth, contact, ct);
        });

        // --- update-tenant-profile ---
        var updateTenantProfile = new Command(
            "update-tenant-profile",
            "Set the business phone, city or country (idempotent).");
        var optProfileTenant = new Option<string>("--tenant", "Tenant slug or id in CentralDb") { IsRequired = true };
        var optProfilePhone = new Option<string?>("--business-phone", "Restaurant business phone");
        var optProfileCity = new Option<string?>("--city", "Restaurant city");
        var optProfileCountry = new Option<string?>("--country", "Restaurant country");
        updateTenantProfile.AddOption(optProfileTenant);
        updateTenantProfile.AddOption(optProfilePhone);
        updateTenantProfile.AddOption(optProfileCity);
        updateTenantProfile.AddOption(optProfileCountry);
        updateTenantProfile.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.UpdateTenantProfileAsync(
                host,
                p.GetValueForOption(optProfileTenant),
                new TenantContactUpdate(
                    p.GetValueForOption(optProfilePhone),
                    p.GetValueForOption(optProfileCity),
                    p.GetValueForOption(optProfileCountry)),
                context.GetCancellationToken());
        });

        // --- migrate-central ---
        var migrateCentral = new Command("migrate-central", "Apply pending EF Core migrations for CentralDb (tenant registry).");

        migrateCentral.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliCommands.MigrateCentralAsync(host, context.GetCancellationToken());
        });

        // --- seed-turkey-reference-data ---
        var seedTurkeyReferenceData = new Command(
            "seed-turkey-reference-data",
            "Seed all 81 Turkish cities and districts into CentralDb (idempotent).");

        seedTurkeyReferenceData.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliCommands.SeedTurkeyReferenceDataAsync(host, context.GetCancellationToken());
        });

        // --- seed-address-reference-data ---
        var seedAddressReferenceData = new Command(
            "seed-address-reference-data",
            "Import address reference data into CentralDb (idempotent): the country, cities and districts, and with --source the pinned neighbourhood and street catalog.");

        var optAddressSource = new Option<string?>("--source", "The data/jsonl folder of the pinned turkey-geo-api commit; its files are checked against the embedded manifest");
        var optAddressDryRun = new Option<bool>("--dry-run", "Validate the catalog and plan the changes without writing anything (needs --source)");
        var optAddressReport = new Option<string?>("--report", "Write the full catalog report as JSON to this file (needs --source)");
        seedAddressReferenceData.AddOption(optAddressSource);
        seedAddressReferenceData.AddOption(optAddressDryRun);
        seedAddressReferenceData.AddOption(optAddressReport);
        seedAddressReferenceData.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.SeedAddressReferenceDataAsync(
                host,
                p.GetValueForOption(optAddressSource),
                p.GetValueForOption(optAddressDryRun),
                p.GetValueForOption(optAddressReport),
                context.GetCancellationToken());
        });

        // --- migrate-tenant ---
        var migrateTenant = new Command("migrate-tenant", "Apply pending TenantDb migrations for a single tenant.");

        var optMcSlug = new Option<string?>("--slug", "Tenant slug in CentralDb");
        var optMcTenantId = new Option<string?>("--tenant-id", "Tenant id (GUID) in CentralDb");
        migrateTenant.AddOption(optMcSlug);
        migrateTenant.AddOption(optMcTenantId);
        var optMcIncludeInactive = new Option<bool>("--include-inactive", "Migrate the tenant's database although the tenant is inactive (its order customer data can only be removed then)");
        migrateTenant.AddOption(optMcIncludeInactive);

        migrateTenant.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.MigrateTenantAsync(
                host,
                p.GetValueForOption(optMcSlug),
                p.GetValueForOption(optMcTenantId),
                p.GetValueForOption(optMcIncludeInactive),
                context.GetCancellationToken());
        });

        // --- migration-status ---
        var migrationStatus = new Command("migration-status", "Show CentralDb and per-tenant TenantDb migration status.");
        var optRequireCurrent = new Option<bool>("--require-current", "Exit non-zero if CentralDb or any active TenantDb is pending, ahead of this build, or unreadable");
        migrationStatus.AddOption(optRequireCurrent);

        migrationStatus.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliCommands.MigrationStatusAsync(
                host,
                context.ParseResult.GetValueForOption(optRequireCurrent),
                context.GetCancellationToken());
        });

        // --- migrate-all-tenants ---
        var migrateAll = new Command("migrate-all-tenants", "Apply pending TenantDb migrations to every (or selected) active tenant database.");

        var optDryRun = new Option<bool>("--dry-run", "List pending migrations only, do not apply");
        var optOnly = new Option<string[]>("--only", "Migrate only these tenant slugs (repeatable)")
        {
            Arity = ArgumentArity.ZeroOrMore
        };

        migrateAll.AddOption(optDryRun);
        migrateAll.AddOption(optOnly);

        migrateAll.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            var dry = p.GetValueForOption(optDryRun);
            var only = p.GetValueForOption(optOnly);
            var ct = context.GetCancellationToken();
            context.ExitCode = await CliCommands.MigrateAllTenantsAsync(host, dry, only, ct);
        });

        // --- list-tenants ---
        var listTenants = new Command("list-tenants", "List active tenants from CentralDb.");

        listTenants.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliCommands.ListTenantsAsync(host, context.GetCancellationToken());
        });

        // --- add-central-admin ---
        var addCentralAdmin = new Command("add-central-admin", "Create a CentralDb central admin user (no tenant secrets).");
        var optCaEmail = new Option<string>("--email", "Admin email") { IsRequired = true };
        var optCaPassword = new Option<string>("--password", "Plaintext password (visible in history)") { IsRequired = true };
        var optCaDisplayName = new Option<string>("--display-name", () => "Central Admin", "Display name");
        addCentralAdmin.AddOption(optCaEmail);
        addCentralAdmin.AddOption(optCaPassword);
        addCentralAdmin.AddOption(optCaDisplayName);
        addCentralAdmin.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.AddCentralAdminAsync(
                host,
                p.GetValueForOption(optCaEmail)!,
                p.GetValueForOption(optCaPassword)!,
                p.GetValueForOption(optCaDisplayName) ?? "Central Admin",
                context.GetCancellationToken());
        });

        // --- reset-central-admin-password ---
        var resetCentralAdminPassword = new Command("reset-central-admin-password", "Reset password for a CentralDb central admin user.");
        var optRcaEmail = new Option<string>("--email", "Admin email") { IsRequired = true };
        var optRcaPassword = new Option<string>("--password", "New plaintext password (visible in history)") { IsRequired = true };
        resetCentralAdminPassword.AddOption(optRcaEmail);
        resetCentralAdminPassword.AddOption(optRcaPassword);
        resetCentralAdminPassword.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ResetCentralAdminPasswordAsync(
                host,
                p.GetValueForOption(optRcaEmail)!,
                p.GetValueForOption(optRcaPassword)!,
                context.GetCancellationToken());
        });

        // --- reset-password ---
        var resetPassword = new Command("reset-password", "Reset an existing central or tenant user password.")
        {
            TreatUnmatchedTokensAsErrors = true
        };
        var optResetScope = new Option<string>("--scope", "central or tenant") { IsRequired = true };
        var optResetEmail = new Option<string>("--email", "Existing user email") { IsRequired = true };
        var optResetTenant = new Option<string?>("--tenant", "Tenant slug or tenant id. Required for --scope tenant.");
        var optResetDryRun = new Option<bool>("--dry-run", "Resolve the account only; do not prompt or write");
        resetPassword.AddOption(optResetScope);
        resetPassword.AddOption(optResetEmail);
        resetPassword.AddOption(optResetTenant);
        resetPassword.AddOption(optResetDryRun);
        resetPassword.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ResetPasswordAsync(
                host,
                p.GetValueForOption(optResetScope),
                p.GetValueForOption(optResetEmail),
                p.GetValueForOption(optResetTenant),
                p.GetValueForOption(optResetDryRun),
                context.GetCancellationToken());
        });

        // --- list-central-admins ---
        var listCentralAdmins = new Command("list-central-admins", "List central admin users from CentralDb (safe fields only).");
        listCentralAdmins.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliCommands.ListCentralAdminsAsync(host, context.GetCancellationToken());
        });

        // --- encrypt ---
        var encrypt = new Command("encrypt", "Encrypt a plaintext string with the current master key.")
        {
            TreatUnmatchedTokensAsErrors = true
        };

        var argPlain = new Argument<string>("plaintext", "String to encrypt");
        encrypt.AddArgument(argPlain);

        encrypt.SetHandler(async (InvocationContext context) =>
        {
            var plain = context.ParseResult.GetValueForArgument(argPlain);
            context.ExitCode = await CliCommands.EncryptAsync(host, plain, context.GetCancellationToken());
        });

        // --- create-user ---
        var createUser = new Command("create-user", "Add a user to an existing tenant's database.");

        var optTenantSlug = new Option<string>("--tenant-slug", "Tenant slug in CentralDb") { IsRequired = true };
        var optEmail = new Option<string>("--email", "User email") { IsRequired = true };
        var optPassword = new Option<string>("--password", "Plaintext password, at least 8 characters (visible in shell history)") { IsRequired = true };
        var optRole = new Option<string>("--role", "Owner, Manager, Kitchen, Cashier, or Viewer") { IsRequired = true };
        var optFullName = new Option<string?>("--name", "User full name");

        createUser.AddOption(optTenantSlug);
        createUser.AddOption(optEmail);
        createUser.AddOption(optPassword);
        createUser.AddOption(optRole);
        createUser.AddOption(optFullName);

        createUser.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.CreateUserAsync(
                host,
                p.GetValueForOption(optTenantSlug)!,
                p.GetValueForOption(optEmail)!,
                p.GetValueForOption(optPassword)!,
                p.GetValueForOption(optRole)!,
                p.GetValueForOption(optFullName),
                context.GetCancellationToken());
        });

        // --- delete-tenant ---
        var deleteTenant = new Command("delete-tenant", "Permanently delete a tenant record and drop its TenantDb (DESTRUCTIVE).");
        var optDelSlug = new Option<string?>("--slug", "Tenant slug in CentralDb");
        var optDelTenantId = new Option<string?>("--tenant-id", "Tenant id (GUID) in CentralDb");
        var optConfirm = new Option<bool>("--confirm", "Required. Confirms you understand this is destructive.");
        var optForceProd = new Option<bool>("--force-production", "Allow running in Production (still requires --confirm).");
        deleteTenant.AddOption(optDelSlug);
        deleteTenant.AddOption(optDelTenantId);
        deleteTenant.AddOption(optConfirm);
        deleteTenant.AddOption(optForceProd);
        deleteTenant.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.DeleteTenantAsync(
                host,
                p.GetValueForOption(optDelSlug),
                p.GetValueForOption(optDelTenantId),
                p.GetValueForOption(optConfirm),
                p.GetValueForOption(optForceProd),
                context.GetCancellationToken());
        });

        // --- reset-tenant-db ---
        var resetTenantDb = new Command("reset-tenant-db", "Drop + recreate + migrate a single TenantDb, keeping CentralDb tenant record (DESTRUCTIVE).");
        var optResetSlug = new Option<string?>("--slug", "Tenant slug in CentralDb");
        var optResetTenantId = new Option<string?>("--tenant-id", "Tenant id (GUID) in CentralDb");
        resetTenantDb.AddOption(optResetSlug);
        resetTenantDb.AddOption(optResetTenantId);
        resetTenantDb.AddOption(optConfirm);
        resetTenantDb.AddOption(optForceProd);
        resetTenantDb.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ResetTenantDbAsync(
                host,
                p.GetValueForOption(optResetSlug),
                p.GetValueForOption(optResetTenantId),
                p.GetValueForOption(optConfirm),
                p.GetValueForOption(optForceProd),
                context.GetCancellationToken());
        });

        // --- reset-all-tenant-dbs ---
        var resetAllTenantDbs = new Command("reset-all-tenant-dbs", "Drop + recreate + migrate ALL active TenantDbs (DESTRUCTIVE).");
        resetAllTenantDbs.AddOption(optConfirm);
        resetAllTenantDbs.AddOption(optForceProd);
        resetAllTenantDbs.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ResetAllTenantDbsAsync(
                host,
                p.GetValueForOption(optConfirm),
                p.GetValueForOption(optForceProd),
                context.GetCancellationToken());
        });

        // --- seed-tenant-admin ---
        var seedTenantAdmin = new Command("seed-tenant-admin", "Create an Owner admin user in an existing tenant DB if missing.");
        var optSeedSlug = new Option<string>("--slug", "Tenant slug in CentralDb") { IsRequired = true };
        var optSeedEmail = new Option<string>("--admin-email", "Admin email") { IsRequired = true };
        var optSeedPassword = new Option<string>("--admin-password", "Admin password (visible in history)") { IsRequired = true };
        var optSeedName = new Option<string?>("--admin-name", "Admin full name");
        seedTenantAdmin.AddOption(optSeedSlug);
        seedTenantAdmin.AddOption(optSeedEmail);
        seedTenantAdmin.AddOption(optSeedPassword);
        seedTenantAdmin.AddOption(optSeedName);
        seedTenantAdmin.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.SeedTenantAdminAsync(
                host,
                p.GetValueForOption(optSeedSlug)!,
                p.GetValueForOption(optSeedEmail)!,
                p.GetValueForOption(optSeedPassword)!,
                p.GetValueForOption(optSeedName),
                context.GetCancellationToken());
        });

        // --- adopt-yemeksepeti-connection (WAS-328) ---
        var adoptYemeksepeti = new Command(
            "adopt-yemeksepeti-connection",
            "Move a tenant's Yemeksepeti connection made before WAS-328 to a setup in CentralDb and clear its stored credentials; prints the plan unless --apply.");
        var optYsSlug = new Option<string>("--slug", "Tenant slug in CentralDb") { IsRequired = true };
        var optYsRestaurant = new Option<string?>("--restaurant", "The restaurant's Yemeksepeti link or code (needed unless the setup exists already)");
        var optYsApply = new Option<bool>("--apply", "Write the change; without it only the plan is printed");
        adoptYemeksepeti.AddOption(optYsSlug);
        adoptYemeksepeti.AddOption(optYsRestaurant);
        adoptYemeksepeti.AddOption(optYsApply);
        adoptYemeksepeti.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliYemeksepetiCommands.AdoptAsync(
                host,
                p.GetValueForOption(optYsSlug)!,
                p.GetValueForOption(optYsRestaurant),
                p.GetValueForOption(optYsApply),
                context.GetCancellationToken());
        });

        // --- generate-print-bridge-token ---
        var generatePrintBridgeToken = new Command("generate-print-bridge-token", "Register a Print Bridge device and print a one-time agent token.");
        var optPbTenantId = new Option<Guid?>("--tenant-id", "Tenant id in CentralDb");
        var optPbSlug = new Option<string?>("--slug", "Tenant slug in CentralDb");
        var optPbDeviceName = new Option<string?>("--name", "Print Bridge device display name");
        generatePrintBridgeToken.AddOption(optPbTenantId);
        generatePrintBridgeToken.AddOption(optPbSlug);
        generatePrintBridgeToken.AddOption(optPbDeviceName);
        generatePrintBridgeToken.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.GeneratePrintBridgeTokenAsync(
                host,
                p.GetValueForOption(optPbTenantId),
                p.GetValueForOption(optPbSlug),
                p.GetValueForOption(optPbDeviceName),
                context.GetCancellationToken());
        });

        // --- seed-print-job (dev helper) ---
        var seedPrintJob = new Command("seed-print-job", "Create a pending receipt PrintJob for Print Bridge testing.");
        var optSpjSlug = new Option<string?>("--slug", "Tenant slug in CentralDb");
        var optSpjTenantId = new Option<string?>("--tenant-id", "Tenant id in CentralDb");
        seedPrintJob.AddOption(optSpjSlug);
        seedPrintJob.AddOption(optSpjTenantId);
        seedPrintJob.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.SeedPrintJobAsync(
                host,
                p.GetValueForOption(optSpjSlug),
                p.GetValueForOption(optSpjTenantId),
                context.GetCancellationToken());
        });

        // --- list-print-jobs ---
        var listPrintJobs = new Command("list-print-jobs", "List recent PrintJobs for a tenant (dev/testing).");
        listPrintJobs.AddOption(optSpjSlug);
        listPrintJobs.AddOption(optSpjTenantId);
        listPrintJobs.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliCommands.ListPrintJobsAsync(
                host,
                p.GetValueForOption(optSpjSlug),
                p.GetValueForOption(optSpjTenantId),
                context.GetCancellationToken());
        });

        // --- meal-webhook-registration (WAS-175) ---
        var mealWebhookRegistration = new Command(
            "meal-webhook-registration",
            "Compare the Trendyol GO Meal webhook registration with the restaurants' sellers and, with one of the actions, change it.");
        var optMwrName = new Option<string?>("--name", "The registration's name at Trendyol GO (letters and digits)");
        var optMwrTokenFile = new Option<string?>("--token-file", "File that holds the registration's token");
        var optMwrStage = new Option<bool>("--stage", "The test shop's registration at the stage API instead of the live one");
        var optMwrApply = new Option<bool>("--apply", "Add the missing sellers and remove those no restaurant uses");
        var optMwrEnable = new Option<bool>("--enable", "Switch the registration on");
        var optMwrDisable = new Option<bool>("--disable", "Switch the registration off");
        var optMwrNewSecret = new Option<string?>("--new-secret", "Write a new header secret to this new file and print its SHA-256; asks Trendyol GO nothing");
        var optMwrSendSecret = new Option<string?>("--send-secret", "Register the address, the events and the header secret of this file");
        var optMwrRefreshToken = new Option<bool>("--refresh-token", "Replace the token in --token-file with a new one");
        var optMwrPrintRequest = new Option<string?>("--print-request", "Print the text Trendyol GO makes the registration from, for the seller of this tenant slug; asks Trendyol GO nothing");
        var optMwrTestOrder = new Option<bool>("--test-order", "With --stage: ask for a webhook test order in the test shop");
        foreach (var option in new Option[]
                 {
                     optMwrName, optMwrTokenFile, optMwrStage, optMwrApply, optMwrEnable, optMwrDisable, optMwrNewSecret, optMwrSendSecret,
                     optMwrRefreshToken, optMwrPrintRequest, optMwrTestOrder
                 })
        {
            mealWebhookRegistration.AddOption(option);
        }

        mealWebhookRegistration.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliMealWebhookCommands.RegistrationAsync(
                host,
                new MealWebhookRegistrationRequest
                {
                    Name = p.GetValueForOption(optMwrName),
                    TokenFile = p.GetValueForOption(optMwrTokenFile),
                    Stage = p.GetValueForOption(optMwrStage),
                    Apply = p.GetValueForOption(optMwrApply),
                    Enable = p.GetValueForOption(optMwrEnable),
                    Disable = p.GetValueForOption(optMwrDisable),
                    NewSecretFile = p.GetValueForOption(optMwrNewSecret),
                    SendSecretFile = p.GetValueForOption(optMwrSendSecret),
                    RefreshToken = p.GetValueForOption(optMwrRefreshToken),
                    PrintRequestForSlug = p.GetValueForOption(optMwrPrintRequest),
                    TestOrder = p.GetValueForOption(optMwrTestOrder)
                },
                context.GetCancellationToken());
        });

        // --- meal-webhook-inbox (WAS-175) ---
        var mealWebhookInbox = new Command(
            "meal-webhook-inbox",
            "List the stored Trendyol GO Meal webhook events of every restaurant (identifiers only), or replay one.");
        var optMwbLimit = new Option<int>("--limit", () => 20, "How many of the newest events to list");
        var optMwbSlug = new Option<string?>("--slug", "Only this tenant's events");
        var optMwbReplay = new Option<string?>("--replay", "Event id of a Failed or Processed event to process again");
        mealWebhookInbox.AddOption(optMwbLimit);
        mealWebhookInbox.AddOption(optMwbSlug);
        mealWebhookInbox.AddOption(optMwbReplay);
        mealWebhookInbox.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliMealWebhookCommands.InboxAsync(
                host,
                p.GetValueForOption(optMwbLimit),
                p.GetValueForOption(optMwbSlug),
                p.GetValueForOption(optMwbReplay),
                context.GetCancellationToken());
        });

        // --- pilot-applications-retention (WAS-222) ---
        var pilotRetention = new Command(
            "pilot-applications-retention",
            "Delete pilot applications 90 days after their last activity, each with a destruction record; --dry-run lists them only.");
        var optPrDryRun = new Option<bool>("--dry-run", "List the expired applications (ids, status, dates) and change nothing");
        var optPrBatchSize = new Option<int>("--batch-size", () => PilotRetentionRun.DefaultBatchSize, $"Rows read per round, 1 to {PilotRetentionRun.MaxBatchSize}");
        pilotRetention.AddOption(optPrDryRun);
        pilotRetention.AddOption(optPrBatchSize);
        pilotRetention.SetHandler(async (InvocationContext context) =>
        {
            var p = context.ParseResult;
            context.ExitCode = await CliPilotRetentionCommands.RunAsync(
                host,
                p.GetValueForOption(optPrDryRun),
                p.GetValueForOption(optPrBatchSize),
                context.GetCancellationToken());
        });

        // --- count-order-customer-data (WAS-369) ---
        var countCustomerData = new Command(
            "count-order-customer-data",
            $"Count the ended orders whose customer data is due for removal ({OrderCustomerDataRetention.PeriodDays} days after their end), per tenant. Changes nothing.");
        countCustomerData.SetHandler(async (InvocationContext context) =>
        {
            context.ExitCode = await CliOrderCustomerDataCommands.CountAsync(host, context.GetCancellationToken());
        });

        return new RootCommand("Wasla CLI — operational tool for tenant onboarding, migrations, and secrets.")
        {
            addTenant,
            provisionSignupRequest,
            createPilotInvitation,
            renewPilotInvitation,
            addCentralAdmin,
            resetCentralAdminPassword,
            resetPassword,
            listCentralAdmins,
            migrateCentral,
            seedTurkeyReferenceData,
            seedAddressReferenceData,
            migrateTenant,
            migrateAll,
            migrationStatus,
            deleteTenant,
            resetTenantDb,
            resetAllTenantDbs,
            seedTenantAdmin,
            updateTenantProfile,
            adoptYemeksepeti,
            listTenants,
            encrypt,
            createUser,
            generatePrintBridgeToken,
            seedPrintJob,
            listPrintJobs,
            mealWebhookRegistration,
            mealWebhookInbox,
            pilotRetention,
            countCustomerData
        };
    }
}
