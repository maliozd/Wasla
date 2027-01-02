# EF Core migrations

## Purpose and scope

This document describes CentralDb vs TenantDb migration contexts, design-time factories, CLI apply commands, and provisioning boundaries.

It does not inventory every historical migration file.

## Two contexts, two folders

| Context | Runtime use | Migration folder |
|---------|-------------|------------------|
| `CentralDbContext` | Central registry (tenants, admins, signup, Print Bridge devices, …) | `src/Wasla.Infrastructure/Persistence/Central/Migrations/` |
| `TenantDbContext` | Per-tenant operational DB (orders, users, connections, print jobs, …) | `src/Wasla.Infrastructure/Persistence/Tenant/Migrations/` |

These are **different** EF models and histories. Do not generate a TenantDb migration against CentralDb (or the reverse).

The CLI applies TenantDb migrations to the per-tenant databases with `migrate-tenant` and `migrate-all-tenants`.

## Design-time factories

| Factory | File |
|---------|------|
| `CentralDesignTimeDbContextFactory` | `src/Wasla.Infrastructure/Persistence/Central/CentralDesignTimeDbContextFactory.cs` |
| `TenantDesignTimeDbContextFactory` | `src/Wasla.Infrastructure/Persistence/Tenant/TenantDesignTimeDbContextFactory.cs` |

Notes:

- Both prefer connection info from `src/Wasla.Api/appsettings.json` (plus environment variables) when scaffolding.
- Tenant design-time factory uses `ConnectionStrings:TenantDbDesignTime` (`ConnectionStrings__TenantDbDesignTime`) if set; otherwise derives a scratch catalog `Wasla_Tenant_DesignTime` from the CentralDb server. That scratch DB is **not** used by Web/Worker/API at runtime.

## EF startup project

Use **`Wasla.Cli`** as the EF startup project. Do not add EF tooling dependencies to `Wasla.Web`.

Central and Tenant migrations are separate histories. Always pass `--context` and `--output-dir`. Do not let EF choose a migration folder.

`--output-dir` is relative to the Infrastructure project.

Central:

```powershell
dotnet ef migrations add <Name> `
  --project src\Wasla.Infrastructure\Wasla.Infrastructure.csproj `
  --startup-project src\Wasla.Cli\Wasla.Cli.csproj `
  --context CentralDbContext `
  --output-dir Persistence/Central/Migrations
```

Tenant:

```powershell
dotnet ef migrations add <Name> `
  --project src\Wasla.Infrastructure\Wasla.Infrastructure.csproj `
  --startup-project src\Wasla.Cli\Wasla.Cli.csproj `
  --context TenantDbContext `
  --output-dir Persistence/Tenant/Migrations
```

A missing `--output-dir` can write the migration into the wrong history. Do not generate a migration as part of a documentation or unrelated code change.

Requires `ENCRYPTION_MASTER_KEY` for most CLI invocation paths used after help (see [cli.md](cli.md)).

## Apply commands (CLI)

| Command | Effect |
|---------|--------|
| `migrate-central` | Apply pending CentralDb migrations |
| `migrate-tenant` | Apply pending TenantDb migrations for **one** tenant (`--slug` or `--tenant-id`) |
| `migrate-all-tenants` | Apply pending TenantDb migrations for active tenants |
| `migration-status` | Show applied/pending status for CentralDb and tenant DBs; `--require-current` exits non-zero when CentralDb or any active tenant DB has pending or unknown migrations, or cannot be read |

### Dry-run

`migrate-all-tenants --dry-run` lists pending migrations **without applying**.

`migrate-all-tenants` also supports `--only <slug>` (repeatable) to limit tenants.

`provision-signup-request --dry-run` validates provisioning without creating DB/tenant/user (separate from EF dry-run).

## Provisioning vs middleware

- New tenant databases receive TenantDb migrations **inside the provisioning / `add-tenant` flows**, not via Web or API request middleware.
- Tenant resolution must **not** create databases or run migrations.
- After pulling schema changes for existing tenants, operators run `migrate-central` and/or `migrate-all-tenants` (or `migrate-tenant`) explicitly.

## Operational warnings

- Applying the wrong context’s migrations to a database corrupts that database’s `__EFMigrationsHistory` relative to the model.
- SQL errors such as “Invalid column name” after a pull usually mean tenant (or central) migrations were not applied.
- In deployed environments every tenant migration must succeed before the new Web or Worker starts. Use the release gate in [deployment.md](deployment.md#release-order-migrate-every-database-first), not the informational `migration-status` exit code alone. `migrate-all-tenants --dry-run` is also informational and must not be used as a release gate.
- Do not reset or squash migrations unless explicitly requested as a dedicated task.

## Rollback guards

Some CentralDb migrations refuse their own `Down` while rolling back would delete evidence. The refusal is a SQL error with its own number, raised before anything changes:

| Migration | Error | Refuses while |
|-----------|-------|---------------|
| `AddBillingSubscriptions` | 50147 | Any plan price, subscription or payment exists ([../architecture/billing.md](../architecture/billing.md#migration-and-rollback)) |
| `AddBillingPlanPriceCorrections` | 50064 | Any plan price correction is recorded |
| `AddRegistrationDrafts` | 50192 | Any registration holds an owner phone verification time (`PendingRegistrations.OwnerPhoneVerifiedAtUtc`); drafts, verification rows and send records are dropped ([../architecture/signup-registration.md](../architecture/signup-registration.md#persistence)) |
| `AddPilotInvitations` | 50901 | Any pilot invitation exists (`PilotInvitations`), or any registration is `PilotInvited` (status 7, unknown to the previous build) ([../architecture/signup-registration.md](../architecture/signup-registration.md#pilot-invitations)) |
| `AddPilotApplicationRetention` | 50222 | Any destruction record exists (`DataDestructionRecords`, kept three years), or any pilot application holds a status other than `New` or a last activity other than its received time, which applying the migration again would reset ([pilot-applications.md](pilot-applications.md#storage)) |
| `AddTenantPackages` | 50430 | Any package change is recorded (`TenantPackageChanges`), or any business is not Pro. The previous release knows no packages and would give every business everything ([../architecture/billing.md](../architecture/billing.md#migration-and-rollback)) |
| `AddOwnChannelDomainRequest` | 50424 | Any request for a restaurant's own domain exists (`OwnChannelRequests`, kind 2). The domain's name would be lost, and the team's page of the previous release takes every request for one to publish ([../orders/own-channel.md](../orders/own-channel.md#a-domain-of-the-restaurants-own-was-424)) |
| `AddTermsAcceptances` | 50314 | Any acceptance of the terms of use exists (`TermsAcceptances`, evidence of contracts) ([legal-texts.md](legal-texts.md#the-acceptance)) |

An operator who really means to roll back exports and clears that data first; once real data matters, roll forward instead. Each guard is tested on SQL Server ([testing.md](testing.md#sql-server-concurrency-tests)).

## Data-only migrations

| Migration | Context | Effect | Rollback |
|-----------|---------|--------|----------|
| `RemoveGetirYemekPlatformData` | TenantDb | Deletes every row of platform value 2 (GetirYemek, test data only): orders with their lines, options and print jobs, webhook events of those orders, connections with their sync logs, integration errors and branch or menu state. Changes no schema. It must run in every tenant database before any code or migration writes value 2 for another platform, with the previous Web, Worker and Api stopped ([deployment.md](deployment.md#release-order-migrate-every-database-first), [../integrations/food-platforms.md](../integrations/food-platforms.md#platforms)) | Restores nothing and deletes nothing |

## Related docs

- [cli.md](cli.md)
- [local-development.md](local-development.md)
- [../architecture/tenancy.md](../architecture/tenancy.md)
