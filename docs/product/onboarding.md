# Onboarding: how a new business starts

**Owns:** how a new tenant starts, the Panel's two start steps, empty pages, what became of the guided setup, and the Development tenant reset's effect on them.

**Does not own:** signup, payment and provisioning (see [../operations/cli.md](../operations/cli.md) and [../architecture/tenancy.md](../architecture/tenancy.md)); the first printer setup ([../integrations/print-bridge.md](../integrations/print-bridge.md#setup-page-web-panel)).

---

A new user signs in to the normal pages (WAS-47, owner decision of 2026-12-29). There is no guided setup, no order training, no practice order and no Setup period. Automatic approval and automatic receipts are off until somebody turns them on, and run from that moment. What is missing is said where it is missed: see [Empty pages](#empty-pages). Explanations are on Help and guides, which every role can open ([roles-and-permissions.md](roles-and-permissions.md#help-and-guides)).

## How a tenant is Live

`TenantOperationalMode.Live` is stored as 0. A tenant without a settings row reads as Live, and so does a row that a settings page creates later for such a tenant. The signup provisioning operations and CLI `add-tenant` insert the new tenant's settings row (Live, both automations off) after creating the Owner. A repeated provisioning run keeps an existing row. CLI `reset-tenant-db` / `reset-all-tenant-dbs` recreate databases without that row.

**Tenants an earlier release left in Setup.** The tenant migration `MoveSetupTenantsLive` moves each of them to Live once, with automatic approval and automatic receipts switched off. In Setup both were held back whatever the switches said, so nothing starts to run by itself and the switches tell the truth afterwards. Orders that arrived in Setup owe no automation and are never replayed. A Live tenant keeps its settings, and a tenant without a settings row gets none. Reverting the migration changes nothing.

The app shows such a business nothing about it: the Wasla team tells the restaurant itself. Count them before the release, in each tenant database:

```sql
SELECT [AutoApproveNewOrders], [AutoPrintReceiptOnAutoApprove] FROM [TenantOperationalSettings] WHERE [OperationalMode] = 1;
```

Apply the migration with the services stopped, as every release does. Nothing reads the mode any more, so a business the old version still stored in Setup is not held back either.

## The two start steps on the Panel

A new business has two steps: connect an order platform, then the receipt printer. The Panel (`/dashboard`) shows both in one strip under its heading (`Dashboard/_Start.cshtml`, `DashboardController.NextStartStepAsync`): the step that is next has the button, the platform that is connected is ticked by name, the printer comes after it. A chosen platform that is not connected yet has no tick: while Yemeksepeti maps the restaurant the step says that the setup is under way and nothing is needed, and with a connection problem it says that. A printer that was set up while the platform is left for later has its tick too; when its computer was switched off since, the step says that the printer is not connected, like the label above it, and is not a step to do again. Only a user who may do the next step sees the strip (`CanManageTenantSettings`, and `CanManageDeviceSecurity` for the printer: the Owner). The strip stands where a working business reads what waits. When an order waits for approval, or a receipt did not print, that work stands above it; the approval then has the page's one orange button and the step an outlined one.

| Step | Done when (`TenantSetupReadiness`) |
| --- | --- |
| Platform | An active connection with a store and what its platform needs: Trendyol GO its credentials, Yemeksepeti nothing more, because a connection made by link or code holds none (WAS-328) |
| Printer | A device that is not removed has reached Wasla once. A printer computer that is off later does not undo it |

**It ends for good, for the whole business:** when both steps are done (stored by the first Dashboard an Owner opens then) or when an Owner closes it. Both are stored in `TenantOperationalSettings.SetupGuidanceCompletedAtUtc`. What is disconnected, removed or switched off afterwards does not bring it back; the Live Screen warns about printing and connections. A step whose facts cannot be read is neither done nor missing, so a failed read shows no steps and stores nothing.

## Empty pages

A page with nothing to show says why, and gives the one next step the signed-in role may take (WAS-291).

- **No platform is connected** is a state of its own, apart from "connected, no orders yet". The Orders list, the Dashboard's recent orders, Reports, Store status, Menu and products and the Live Screen say it with the same texts (`NoPlatformNotice`, `_NoPlatform`, `NoPlatform.*`). Whoever may open Platform connections (`CanManageTenantSettings`) gets the link; every other role reads that the owner connects a platform. The Panel leaves the button out while the start strip offers it.
- **Only what was read is said.** `NoPlatformReader` reads the connections, and only for a page without content. When that fails, the page says only that there is nothing to show. The Live Screen takes the state from its snapshot's `sync` section.
- **The Orders list** separates four reasons: no platform; no order today (with the link to the Live Screen); filters that match nothing (with a reset); and dates that cannot be used, for which nothing was looked up.
- **An earlier period in Reports** keeps "no orders in this period" as its title: today's missing connection does not explain the past.

## What is left of the guided setup

The Web part is gone: its pages, commands, texts and addresses, which answer like any unknown address. An Owner who was in the middle of the order training sees every real order from the first answer of the new version, also on a Live Screen page that was still open.

These stay for now and do nothing for a user:

- The tables `UserGuidedSetupStates`, `GuidedDemoSessions` and `UserProductTourCompletions`, and the column `TenantOperationalSettings.OperationalMode`. Dropping them is a separate migration and the owner's decision.
- The practice order scheduler in `Wasla.Worker` (`GuidedDemoDeliverySimulator`, `GuidedDemoSchedule`, `GuidedDemoScheduler`). Nothing starts a practice order any more; one that an earlier release left open is moved on, or ends two hours after its start, and is never shown.

## Development tenant reset

The temporary Development-only tool (`POST /development-tools/tenant-reset`; Development environment, `DevelopmentTools:EnableTenantReset`, tenant Owner, typed slug) returns the whole test tenant to its post-provisioning state: the settings row is replaced by the new-tenant row, so both automations are off and the start steps are shown again. It affects only the tenant it was run for.

## Source map

| Concern | Location |
| --- | --- |
| The new tenant's settings row and the read of its automations | `src/Wasla.Infrastructure/Services/TenantOperationalModeService.cs` |
| Automation status | `src/Wasla.Application/Abstractions/Setup/TenantAutomationStatus.cs` |
| Empty pages without a platform | `src/Wasla.Web/Ui/NoPlatformReader.cs`, `src/Wasla.Web/Areas/Tenant/Views/Shared/_NoPlatform.cshtml` |
| Start steps | `src/Wasla.Application/Setup/TenantSetupReadiness.cs`, `src/Wasla.Web/Areas/Tenant/Controllers/DashboardController.cs`, `Views/Dashboard/_Start.cshtml` |
| Migration | `src/Wasla.Infrastructure/Persistence/Tenant/Migrations/*_MoveSetupTenantsLive.cs` |
