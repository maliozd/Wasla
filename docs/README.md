# Wasla developer documentation

Canonical developer and agent documentation is **English**. Turkish, English, Arabic, and Russian remain UI languages. This folder is not a second product manual.

Source code wins when a document is wrong. Do not “fix” code to match a stale doc. Retired product and tenant names are not tolerated debt: they are removed under the [clean-break policy](product/terminology.md#clean-break-policy), with no aliases or compatibility layer. Do not add new uses of them.

Older files in this folder (`wasla-design-language-v1.md`, `orders-printjob-status-signalr.md`, scratch `.txt` files) are **not** canonical. They stay until a later cleanup. Prefer the root `README.md` and the map below.

[product/onboarding.md](product/onboarding.md) covers how a new business starts. Signup and provisioning entry points are summarized in [operations/cli.md](operations/cli.md) and [architecture/tenancy.md](architecture/tenancy.md).

## Map

| Path | Owns |
|------|------|
| [architecture/overview.md](architecture/overview.md) | Process map and links |
| [architecture/tenancy.md](architecture/tenancy.md) | One location per tenant, CentralDb, databases, one connection per platform |
| [architecture/authentication.md](architecture/authentication.md) | Cookie schemes and Web/API session limits |
| [architecture/realtime.md](architecture/realtime.md) | Live tenant notifications (SignalR hub, internal channel, browser fallback) |
| [architecture/realtime-scale-out.md](architecture/realtime-scale-out.md) | Decision: one Web instance for live notifications; multi-instance topology and its triggers |
| [architecture/signup-registration.md](architecture/signup-registration.md) | Registration drafts, the draft cookie and lifetimes, mandatory owner phone (SMS) verification, SMS sender modes, the signup draft JSON API, the submit boundary to `PendingRegistration` (WAS-192), free pilot invitations |
| [architecture/billing.md](architecture/billing.md) | Provider-neutral billing boundary, CentralDb plan prices, subscription and payment records, states, invariants, iyzico mapping intent, plans and packaging (no printer or device count limit, Enterprise), open price decision |
| [orders/lifecycle.md](orders/lifecycle.md) | Statuses, operator actions, sync merge, and the removal of the order customer's data 30 days after the end (WAS-369) |
| [orders/couriers.md](orders/couriers.md) | The courier package of a business (closed or open), the restaurant's own couriers, one-time connection codes, the courier's phone access, removing a courier (WAS-381), giving orders to couriers and running a delivery without the courier app (WAS-384) |
| [../mobile/courier/README.md](../mobile/courier/README.md) | The couriers' phone app: how it is built and checked (WAS-431) |
| [orders/courier-app-api.md](orders/courier-app-api.md) | The contract of the couriers' phone app: every call, its fields, codes, repeats, limits and the ten seconds to take a report back (WAS-428) |
| [orders/courier-app.md](orders/courier-app.md) | What the couriers' phone app keeps, when it sends a waiting step and when it deletes a customer (WAS-432), and the trip on the phone: phases, messages, what only the phone knows (WAS-433) |
| [orders/own-channel.md](orders/own-channel.md) | The restaurant's own order channel: how a restaurant opens it, the setup page with the order page beside it and the team's approval of the first publishing (WAS-410), the request for a domain of its own (WAS-424), the order page's settings (WAS-412), its sales catalog (WAS-415) and product photos (WAS-427), the two release settings |
| [orders/synchronization.md](orders/synchronization.md) | Worker, pagination, upsert |
| [orders/live-screen.md](orders/live-screen.md) | Operational UI versus Orders |
| [orders/refund-requests.md](orders/refund-requests.md) | Trendyol GO refund requests (WAS-379): the Worker's reads and the one switch, the two tables, answering per product (order of the calls, the lock, unclear results), the time to answer, the notices and the box in the order, what is not known about the platform |
| [orders/reporting.md](orders/reporting.md) | Report metrics, the shared period and platform filter, time zone and range policy, Dashboard and report routes |
| [integrations/food-platforms.md](integrations/food-platforms.md) | Trendyol GO, Yemeksepeti, Mock/Real, removed platforms |
| [integrations/yemeksepeti-direct.md](integrations/yemeksepeti-direct.md) | Yemeksepeti Direct flow through the Delivery Hero POS middleware (WAS-306): plugin endpoints in Wasla.Api, JWT check, Remote ID routing from CentralDb setups, connecting a restaurant by its link or code with the restaurant's page and the operator's Central Admin pages (WAS-328), orders for an unknown Remote ID, order mapping, accept and reject, settings, what is not verified |
| [integrations/yemeksepeti-store-menu.md](integrations/yemeksepeti-store-menu.md) | Contract research for Yemeksepeti store, menu and opening hours (WAS-284): the middleware's availability read and write, the per-item availability write without a menu read, no opening-hours read, no heartbeat, the availability notifications, the questions for Yemeksepeti, its answers of 2026-12-24 and the child issues |
| [integrations/store-change-requests.md](integrations/store-change-requests.md) | A connection's store locked after its first connection (WAS-347): when the lock starts, what stays editable, the restaurant's store change request, the Wasla team's Central Admin pages, what applying does for Trendyol GO and Yemeksepeti, the e-mail to the team, the `StoreChangeRequests` table and what is not verified |
| [integrations/provider-webhooks.md](integrations/provider-webhooks.md) | Decision: provider webhook evidence, polling as reconciliation, provider questions (WAS-17); the design and state of the Trendyol GO Meal webhook for every restaurant (WAS-175): routing, storing, answering, safety net, registration, settings |
| [integrations/trendyol-go-meal-webhook-stage-pilot.md](integrations/trendyol-go-meal-webhook-stage-pilot.md) | The test shop's connection to the Trendyol GO stage API on the existing deployment: routing, its stage registration, trying a webhook on stage, what was observed there |
| [integrations/platform-store-management.md](integrations/platform-store-management.md) | Decision (WAS-261; implemented so far: the C2 provider contracts of WAS-266, the C3 tables of WAS-267, the policy and tenant check of WAS-268 (open to Orders tenants with Pro or Enterprise, WAS-430), the command service, connection lock and takeover of WAS-269, the Trendyol GO branch and menu clients of WAS-270 and WAS-271, the platform command worker and observation recorder of WAS-272, the Web branch card of WAS-273, the menu screen of WAS-274, the screens' awaiting-verification state of WAS-280, the server side of one Trendyol GO product's price of WAS-295, and the Yemeksepeti branch lane of WAS-334): Trendyol GO branch and menu management M1, roles and tenant check, desired versus observed state, command lifecycle, one write per command with read-back, the Unknown window, the connection lock, drift, separation from order intake |
| [integrations/print-bridge.md](integrations/print-bridge.md) | Desktop printing client |
| [integrations/print-bridge-service.md](integrations/print-bridge-service.md) | Print Bridge Windows Service (WAS-61): process split, service identity, data folder permissions, IPC contract, lifecycle, print journal and crash recovery, installer handoff (WAS-62) |
| [integrations/print-bridge-installer.md](integrations/print-bridge-installer.md) | Print Bridge installer (WAS-62): setup EXE and MSI (WiX v7), what they install, startup ownership, repair/upgrade/downgrade/uninstall order, data preservation, WebView2 Runtime and the notice's Repair, building and signing, the Web download |
| [integrations/print-bridge-updates.md](integrations/print-bridge-updates.md) | Print Bridge updates (WAS-63): user-confirmed updates, trust model (hash, Authenticode, same publisher), release description, printing pause, health check, rollback and the downgrade rule, durable state and reconciliation, IPC protocol, external signing inputs |
| [frontend/architecture.md](frontend/architecture.md) | Razor, Bootstrap, vanilla JS |
| [frontend/design-system.md](frontend/design-system.md) | Tokens; `wasla-foundation.css` is the foundation |
| [operations/local-development.md](operations/local-development.md) | Local runbook |
| [operations/cli.md](operations/cli.md) | CLI commands and destructive guards |
| [operations/address-reference-data.md](operations/address-reference-data.md) | Cities, districts and the pinned neighbourhood and street catalog: source, licence question, import rules, coverage, target import plan |
| [operations/migrations.md](operations/migrations.md) | Central vs tenant EF |
| [operations/deployment.md](operations/deployment.md) | Hosts, keys, config |
| [operations/email.md](operations/email.md) | Email providers, the language of each email (WAS-300), the email pictures (address, caching, never changed), the Support, Info and International sender profiles and which email uses which, SMTP configuration and its startup checks, Google Workspace SMTP, the manual real-delivery check |
| [operations/linux-vds-runbook.md](operations/linux-vds-runbook.md) | Single Ubuntu server: systemd units, Nginx, paths, SQL identities, first deployment, update, rollback, backups (`deploy/linux/`); the product floor release, rollback targets, restore hold and assignment reconciliation (WAS-236) |
| [operations/observability.md](operations/observability.md) | Logs, trace id, health |
| [operations/tenant-operations-center.md](operations/tenant-operations-center.md) | Central Admin tenant overview, list and per-tenant health |
| [operations/legal-texts.md](operations/legal-texts.md) | The contact page, the terms of use, the privacy notices, the cookie policy and the acceptance record (WAS-314), the about page, the delivery and refund terms and the distance sales contract (WAS-149): where they are shown, their settings, which step makes each sentence true, versions |
| [operations/pilot-applications.md](operations/pilot-applications.md) | Pilot restaurant applications from the coming-soon page (WAS-217): `/pilot`, storage, team notification and its resend, the privacy notice configuration and production prerequisites; WAS-222 retention (90 days after the last activity), the `pilot-applications-retention` command, destruction records and data subject requests |
| [operations/testing.md](operations/testing.md) | What to run, and what not to claim |
| [product/product-boundaries.md](product/product-boundaries.md) | Wasla Orders, Wasla POS, and shared-infrastructure boundaries |
| [product/pos-mvp.md](product/pos-mvp.md) | Wasla POS MVP (planned, not implemented): local-first installed product, workflows, payments through the fiscal cash register (ÖKC), POS roles, scope, payment boundary, UX and non-functional requirements |
| [product/pos-first-slice.md](product/pos-first-slice.md) | Wasla POS first vertical slice (selling offline, then syncing), acceptance criteria and backlog |
| [architecture/pos-application-boundary.md](architecture/pos-application-boundary.md) | Decision: Wasla POS as a local-first installed product (POS Edge with a local API and SQLite, the WinUI 3 POS Terminal, the Android waiter app, cloud sync) in this repository; data authority, sync, restore and cloud recovery, printing, the fiscal cash register (ÖKC) boundary, devices and certificate lifecycle, licensing |
| [product/terminology.md](product/terminology.md) | Product names, Tenant vs order customer, clean-break policy and the historical migration exception |
| [product/roles-and-permissions.md](product/roles-and-permissions.md) | Server-side role matrix |
| [product/onboarding.md](product/onboarding.md) | How a new tenant starts, the Panel's two start steps, what is left of the guided setup |

## Task → documents

| Task | Read first |
|------|------------|
| Any change | [architecture/overview.md](architecture/overview.md) |
| Product scope or POS | [product/product-boundaries.md](product/product-boundaries.md), [product/pos-mvp.md](product/pos-mvp.md), [architecture/pos-application-boundary.md](architecture/pos-application-boundary.md), [product/pos-first-slice.md](product/pos-first-slice.md) |
| Tests / verification | [operations/testing.md](operations/testing.md) |
| Hosts, databases, secrets | [architecture/tenancy.md](architecture/tenancy.md) |
| Login, roles, password reset | [architecture/tenancy.md](architecture/tenancy.md), [architecture/authentication.md](architecture/authentication.md), [product/roles-and-permissions.md](product/roles-and-permissions.md) |
| Live Screen | [orders/live-screen.md](orders/live-screen.md), [orders/lifecycle.md](orders/lifecycle.md), [frontend/architecture.md](frontend/architecture.md), [frontend/design-system.md](frontend/design-system.md) |
| A new business's first screens | [product/onboarding.md](product/onboarding.md), [orders/live-screen.md](orders/live-screen.md) |
| Couriers, the courier package or a courier's phone | [orders/couriers.md](orders/couriers.md), [orders/courier-app-api.md](orders/courier-app-api.md), [orders/courier-app.md](orders/courier-app.md), [orders/lifecycle.md](orders/lifecycle.md#courier-deliveries-was-373), [product/roles-and-permissions.md](product/roles-and-permissions.md) |
| The restaurant's own order channel | [orders/own-channel.md](orders/own-channel.md), [orders/lifecycle.md](orders/lifecycle.md#orders-without-a-provider-was-411), [product/roles-and-permissions.md](product/roles-and-permissions.md) |
| Refund requests | [orders/refund-requests.md](orders/refund-requests.md), [integrations/food-platforms.md](integrations/food-platforms.md) |
| Orders management UI | [orders/lifecycle.md](orders/lifecycle.md), [frontend/architecture.md](frontend/architecture.md) |
| Dashboard, reports or report export | [orders/reporting.md](orders/reporting.md), [orders/lifecycle.md](orders/lifecycle.md), [product/roles-and-permissions.md](product/roles-and-permissions.md) |
| Platform connections or a store change | [architecture/tenancy.md](architecture/tenancy.md#platform-connections-tenant-db), [integrations/store-change-requests.md](integrations/store-change-requests.md), [orders/lifecycle.md](orders/lifecycle.md#the-store-an-order-was-imported-under-was-241) |
| Provider or sync | [architecture/tenancy.md](architecture/tenancy.md), [orders/synchronization.md](orders/synchronization.md), [integrations/food-platforms.md](integrations/food-platforms.md), [integrations/provider-webhooks.md](integrations/provider-webhooks.md) |
| Platform branch or menu management | [integrations/platform-store-management.md](integrations/platform-store-management.md), [integrations/food-platforms.md](integrations/food-platforms.md), [orders/synchronization.md](orders/synchronization.md), [product/roles-and-permissions.md](product/roles-and-permissions.md) |
| Print Bridge | [architecture/tenancy.md](architecture/tenancy.md), [integrations/print-bridge.md](integrations/print-bridge.md), [integrations/print-bridge-service.md](integrations/print-bridge-service.md), [integrations/print-bridge-installer.md](integrations/print-bridge-installer.md), [integrations/print-bridge-updates.md](integrations/print-bridge-updates.md) |
| Live updates, SignalR | [architecture/realtime.md](architecture/realtime.md), [architecture/realtime-scale-out.md](architecture/realtime-scale-out.md), [architecture/authentication.md](architecture/authentication.md#long-lived-live-connections), [operations/observability.md](operations/observability.md#live-notification-metrics) |
| Signup or provisioning | [architecture/tenancy.md](architecture/tenancy.md), [architecture/signup-registration.md](architecture/signup-registration.md), [operations/cli.md](operations/cli.md) |
| Billing, subscriptions, payment provider | [architecture/billing.md](architecture/billing.md), [architecture/tenancy.md](architecture/tenancy.md), [operations/migrations.md](operations/migrations.md) |
| CLI | [operations/cli.md](operations/cli.md), [architecture/tenancy.md](architecture/tenancy.md) |
| Migrations | [architecture/tenancy.md](architecture/tenancy.md), [operations/migrations.md](operations/migrations.md) |
| Deploy or config | [operations/deployment.md](operations/deployment.md), [operations/linux-vds-runbook.md](operations/linux-vds-runbook.md), [operations/observability.md](operations/observability.md) |
| Email or SMTP | [operations/email.md](operations/email.md), [operations/deployment.md](operations/deployment.md) |
| Central Admin tenant operations | [operations/tenant-operations-center.md](operations/tenant-operations-center.md), [architecture/authentication.md](architecture/authentication.md) |
| Visual UI | [frontend/architecture.md](frontend/architecture.md), [frontend/design-system.md](frontend/design-system.md) |
| Copy or RTL | [frontend/architecture.md](frontend/architecture.md) |
| Renaming Tenant/Customer | [product/terminology.md](product/terminology.md) |
