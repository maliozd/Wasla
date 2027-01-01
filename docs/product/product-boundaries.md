# Product boundaries

## Wasla ecosystem

Wasla consists of two products with separate operational responsibilities:

| Product | Responsibility | Current state in this repository |
| --- | --- | --- |
| **Wasla Orders** | Online delivery order aggregation and restaurant operations | Implemented here |
| **Wasla POS** | Touch-oriented, in-restaurant point of sale | Product direction only; no project or module exists here yet |

## Wasla Orders

Wasla Orders owns online-order operations, including provider connections, synchronization, order lifecycle, Orders management/history, Live Screen, automation, reporting, guided onboarding/demo flows, and receipt printing through Wasla Print Bridge.

The Live Screen is Wasla Orders' operational display. It must remain suitable for incoming platform orders and kitchen/order handling.

The restaurant's own order page ("Kendi Kanalı", WAS-410) belongs to Wasla Orders: an online order that customers place with the restaurant directly goes through the same order lifecycle as a platform order, and it is not a Wasla POS sale. Only that order source and its lifecycle exist so far (WAS-411, [lifecycle](../orders/lifecycle.md#orders-without-a-provider-was-411)); nothing creates such an order yet.

## Wasla POS

Wasla POS is intended for in-restaurant workflows such as tables, dine-in and takeaway orders, touch-based product selection, modifiers, payments, and kitchen workflows.

This description records the product boundary. It does not claim that these features are implemented in the current solution.

The public `/pos` page (WAS-155) is marketing for this direction only: it presents Wasla POS as coming soon, labels its screens as concept interface and offers no purchase or sign-up for it. The homepage's Wasla POS section (refined direction, 2026-10-27) describes the product as being built, without a "coming soon" label, labels its screen as concept interface and links only to `/pos` and Instagram. Neither adds a POS module or behaviour to this solution.

The MVP scope, POS roles and payment boundary are defined in [pos-mvp.md](pos-mvp.md). How POS is built is decided in [../architecture/pos-application-boundary.md](../architecture/pos-application-boundary.md): a local-first product installed at the restaurant (POS Edge with a local database and API, native POS Terminals and waiter devices on the restaurant network, synchronization with the Wasla cloud), built as separate applications in this repository and never a screen of Wasla Orders. Selling does not depend on the internet. The first build steps are in [pos-first-slice.md](pos-first-slice.md). None of it is implemented yet.

## Sharing between products

The products may share capabilities when an actual cross-product requirement exists, including:

- Tenant and account management.
- Authentication and authorization concepts.
- Appropriate product, payment, and kitchen domain concepts.
- Provider or integration infrastructure that both products use.
- Common design and localization foundations.

Shared infrastructure must not force the two products into one operational UI or couple their release paths without a concrete need.

## Decision rules

Before designing a feature, identify whether it belongs to Wasla Orders, Wasla POS, or shared Wasla infrastructure.

- Do not turn the existing Live Screen into Wasla POS.
- Do not place speculative POS concepts in the Orders domain merely because they may be useful later.
- Do not duplicate a mature shared capability when both products actually require it.
- Treat the current repository as the Wasla Orders implementation until POS projects exist. The repository decision is recorded in [pos-application-boundary.md](../architecture/pos-application-boundary.md); POS code goes only into the POS projects it names.

## Related documents

- [Architecture overview](../architecture/overview.md)
- [Live Screen](../orders/live-screen.md)
- [Frontend architecture](../frontend/architecture.md)
- [Terminology](terminology.md)
- [Wasla POS MVP](pos-mvp.md)
- [Decision: Wasla POS application boundary](../architecture/pos-application-boundary.md)
