# Design system

**Owns:** canonical visual direction and how current CSS relates to it.

**Does not own:** page behavior ([../orders/live-screen.md](../orders/live-screen.md)), JS architecture ([architecture.md](./architecture.md)). This file does **not** redesign the product.

This document is the design guidance. `wasla-foundation.css` is the intended token source. `wasla-theme.css` holds current shared component and page styles and is not a second palette. `docs/wasla-design-language-v1.md` is historical rationale only. Do not treat it as a required source.

---

## Purpose

Record warm operational minimalism as the intended look, name the **token source of truth**, and document migration debt where `wasla-theme.css` still carries competing values.

---

## Current vs intended

| Layer | Role today |
| --- | --- |
| This document | Canonical design guidance |
| `wwwroot/css/wasla-foundation.css` | **Intended foundation / token direction** for tenant shell (`body.wasla-tenant-shell`) |
| `wwwroot/css/wasla-theme.css` | Current shared component and page styles, including Live Screen. Not a second official palette |
| Bootstrap defaults | Primitives; Wasla should not globally restyle Bootstrap into a new system |

**Load order (tenant shell):** theme → site → **foundation** (foundation comments: load after theme; Live Screen / public / admin keep `:root` baseline from theme).

**Divergence:** `_OrdersDisplayLayout` (Live Screen) loads `wasla-theme.css` + `site.css` but **does not** load `wasla-foundation.css`. Live Screen therefore still runs on theme `:root` accents (e.g. `#ff6b35`) unless foundation is later included.

---

## Visual direction (approved)

Current direction, aligned with foundation tokens:

- Warm operational minimalism — paper/ink, restrained orange, reliable, dense, restaurant-first
- Restrained radii (controls ~8px, cards ~10–12px, large surfaces ≤ ~14px; pills reserved for chips)
- **Border-first** surfaces; minimal functional shadows only
- Dense operational layouts; avoid decorative whitespace and oversized cards on kitchen/ops screens
- Responsive, RTL-safe (logical properties), accessible focus, respect `prefers-reduced-motion`
- Avoid: excess orange blocks, oversized pills, gradients/glass, purple glow tropes, restyling Bootstrap globally

Character labels from design language: warm, reliable, fast, operational, restaurant-focused — not a consumer delivery app or ERP chrome.

---

## Tokens (foundation = token source)

`wasla-foundation.css` on `body.wasla-tenant-shell` (selected), with the dark value set on `[data-bs-theme="dark"] body.wasla-tenant-shell` (see [Dark mode](#dark-mode-in-the-tenant-app)):

| Token | Light | Dark | Role |
| --- | --- | --- | --- |
| `--wasla-accent` | `#E87342` | `#E87342` | Wasla Orange: what is selected, accent edges and keyboard focus |
| `--wasla-accent-hover` | `#B94F2A` | `#F0895C` (orange text step) | Action Orange; in dark mode orange text (table links, the menu's chosen chip, today's hours), at least 5.1:1 |
| `--wasla-action` / `--wasla-action-hover` | none (rules fall back to `--wasla-accent` / `--wasla-primary`) | `#C2532B` / `#AE4824` | Dark mode only: the fill of primary actions (`.btn-primary`, `.wasla-btn--primary`, Reports' primary), so their white label keeps 4.6:1 (5.6:1 hovered) |
| `--wasla-accent-soft` | `#FBE9DF` | `#E87342` at 14 % | Soft orange surface (chips, the "Today" tag, guided setup) |
| `--wasla-selected-bg` | `#FFF4E8` (owner's choice, 2026-12-14) | `#36312B` (the night palette's stone) | What is selected in a screen: the menu's chosen product row, the store status screen's platform and today rows, and the language menu's chosen language. Not the sidebar's selected page link (`--wasla-sidebar-selected-bg`). Its accent edges stay `--wasla-accent` |
| `--wasla-canvas` | `#F7F4EE` | `#1B1916` | Application canvas |
| `--wasla-surface` | `#FFFEFA` | `#23201C` | Main surface |
| `--wasla-surface-muted` | `#F4F0E9` | `#1F1C19` | Nested / quiet surface |
| `--wasla-sidebar-hover-bg` | `--wasla-surface-muted` (`#F4F0E9`, the signup secondary-action hover) | `#2C2824` (the night palette's hover stone) | Sidebar hover: links of every group, the "Setup and settings" toggle, the language and Logout buttons and the language menu items |
| `--wasla-sidebar-selected-bg` | `#EAE5DE` (owner's choice, 2026-12-14) | `--wasla-selected-bg` (`#36312B`) | Sidebar selected page link (with its 650 label and its icon's orange fill; no edge since 2026-12-14) and the collapsed rail, the same on every screen. Set only in the token blocks, never per screen. The language menu's active item takes `--wasla-selected-bg` instead |
| `--wasla-sidebar-icon-fill` | `--wasla-accent` (`#E87342`, owner's choice, 2026-12-14) | `--wasla-accent` (`#E87342`) | The inner parts of the sidebar's selected page link icon, under its outline ([Tenant sidebar](#tenant-sidebar)) |
| `--wasla-border` / `--wasla-border-strong` | `#E3DDD3` / `#D3CABD` | `#3A352F` / `#787066` | Borders; in dark mode the strong one marks controls (inputs, outlined buttons) at 3:1 or more |
| `--wasla-text` / `--wasla-text-secondary` / `--wasla-text-muted` | `#28231F` / `#746D66` / `#746D66` | `#E6DFD4` / `#B1A89C` / `#A69D91` | Ink / secondary / muted |
| Status family vars | success / warning / danger / info soft pairs | light status text on 14 % tints (`#7FCB9A`, `#E8BA4E`, `#F29595`, `#92B9EE`) | Semantic, not decorative |
| `--wasla-status-*` (order status) | `#e0a800` / `#0d6efd` / `#198754` / `#6f42c1` / `#6c757d` (theme `:root`) | `#E2AE2E` / `#5E9CEB` / `#46B37B` / `#A58BEA` / `#8F877D`, text steps `--wasla-status-*-text` | New / Preparing / Ready / On the way / Completed: Live Screen stripes, icons and column bands, and the order status badges. New stays amber, never the Wasla orange |
| `--wasla-radius-sm/md/lg` | `0.4rem` / `0.65rem` / `0.9rem` | Radius scale |
| `--wasla-space-1` … `6` | `0.25rem` … `1.5rem` | Spacing (aligns with 4/8/12/16/24/32 intent) |
| `--wasla-shadow-sm/md` | subtle warm shadows | Elevation when needed |
| Focus | outline / `--wasla-focus` | Keyboard visibility |

Design language also locks status **families** (sage, amber, blue, muted red, neutral) without freezing every derived pair until contrast is verified. Platform colors stay on platform badges only.

### Migration debt (theme competing values)

`wasla-theme.css` `:root` still defines a parallel accent stack, for example:

- `--color-accent: #ff6b35` (not `#E87342`)
- Cooler grays (`#fafafa`, `#e5e7eb`, `#6c6c6c`) vs warm neutrals
- Bootstrap-ish status (`#0d6efd`, `#198754`, `#dc3545`, `#ffc107`)
- Live status vars: `--wasla-status-new`, `--wasla-status-preparing` (blue), `--wasla-status-on-the-way` (purple), etc.
- Single `--wasla-radius: 0.5rem` vs foundation radius scale

Treat these as **debt to migrate toward foundation tokens**, not a second brand. New work should prefer foundation names when touching tenant shell; do not invent a third palette.

---

## Components (families)

Component families: primary/secondary/quiet/destructive actions, icon buttons, inputs, status vs platform badges, metric cards, content surfaces, dense tables, empty/loading, toast, modal, page header, filter toolbar, lifecycle actions, shared print status action.

Interactive states expected where applicable: default, hover, focus, active, disabled, loading, error.

Operational density: Live Screen cards/columns and Orders filters should stay compact and scannable; do not expand into marketing card grids.

### Tables and sorting

Tenant data tables use the shared `.wasla-table` primitive in `wasla-foundation.css` (inside `.wasla-table-wrap`, which scrolls sideways only): muted uppercase headers, border-first rows, `.wasla-table__num` for amounts and times (end-aligned, tabular figures), `.wasla-table__actions`, `.wasla-table__datetime` (a received time may wrap only between date and time; both tables render it with the shared `_ReceivedAtTime` partial: time only for today, date and time otherwise) and `.wasla-table__empty`. Page CSS only adjusts spacing (`wasla-dash-table` and `wasla-orders-table` in `wasla-theme.css`).

Responsive modifiers:

- `.wasla-table--stack`: below 768 px each row becomes a block of labelled cells (each cell carries a `.wasla-table__cell-label`).
- `.wasla-table--stack-lg`: from 768 to 1199 px each row is a compact card with a three-column grid of labelled cells and the actions on their own line, for tables too wide for tablets (Orders).
- `.wasla-table--sortable`: on stacked layouts the header row becomes a small "sort by" bar that keeps only the sortable headers, so no focusable sort control is ever hidden. A plain stacked table keeps its header for screen readers only.

Sorting rules:

- Paginated or growing lists sort on the server, before `Skip`/`Take`, from an allowlist of column names (never a raw column name or SQL fragment), with a deterministic tie-breaker (newest `OrderedAt`, the order time, then `Id`).
- A sort link keeps every filter, the search and the page size, and returns to page 1. Culture is a cookie, so it is unaffected.
- A small list that is fully rendered on the page sorts in the browser, stably, with a deterministic tie-breaker.
- The sorted column's header cell carries `aria-sort`; the control is a link (server-side) or a button (client-side), keyboard-operable with a visible focus ring; the arrow icon is decorative.
- Action columns and columns without a meaningful or truthful order are not sortable.

| Table | Kind | Sorting |
| --- | --- | --- |
| Orders (`Orders/_OrdersTable.cshtml`) | Sortable data table (paginated) | Server-side: platform, customer, status, total, order time (`orderedAt`, the default, newest first; `receivedAt` is still accepted), with `aria-sort`, icons and a stable tie-breaker. The order-time cell names Wasla's import time under it when that stands in for a missing provider time or came 10 minutes or more later ([../orders/lifecycle.md](../orders/lifecycle.md#order-times-was-125)). Order code and actions are intentionally not sortable; search finds a specific order. |
| Users (`TenantUsers/Index.cshtml`) | Sortable data table (complete list on the page) | Client-side, stable (`tenant-users-index.js`): name (display name, else email), role (by permission level, Owner first, not by the translated label), created, last login (by the stored UTC value in `data-sort-last-login`, newest first on the first click; users with no recorded login stay last in both directions). Ties fall back to email, then the rendered order. Status and actions are not sortable. Last login is shown in the page culture followed by "UTC" inside `<time datetime>` (Wasla has no tenant or user time zone setting), or "Not recorded"; the list and details page share `_LastLogin.cshtml`. |
| Dashboard Recent Orders (`Dashboard/Index.cshtml`) | Chronological snapshot | Not sortable: the latest 10 of any day by order time, newest first, is its meaning; "View all" opens the sortable Orders list. Its subtitle and empty state say "latest orders", never "today" (the figures above it are today's), and rows from an earlier day show their date. |
| Print jobs (`PrintBridge/_PrintJobHistory.cshtml`) | Chronological snapshot (capped feed) | Not sortable: the latest 50, newest first, refreshed in place. |
| Order items (`Orders/Details.cshtml`, Live Screen board, list, focus and detail, receipts) | Ordered item list | Not sortable: an order's items, and each item's options, in the order the provider listed them (`Sequence`, written by order sync, WAS-44), then by stored time, then by `Id`. Rows stored before `Sequence` existed all have 0 and use that fallback, which is deterministic and the same on every surface but not guaranteed to be the provider's order. One definition: `OrderItemOrdering` (Infrastructure). |
| Platform connections (`PlatformConnections/Index.cshtml`) | Small operational list | Not sortable: at most one row per platform (three today). |
| Branches (`Branches/Index.cshtml`) | Small operational list | Not sortable: one location per tenant today. |
| Print Bridge devices (rendered by `print-bridge-page.js`) | Small operational list | Not sortable: few devices, re-rendered on poll. |

### Dark mode in the tenant app

The preference (keys, precedence, early application, cross-tab sync, tenant/Admin isolation) is described in [architecture.md](architecture.md#theme). This section covers how dark mode is painted.

**Coverage.** Every page on `_TenantLayout` renders dark: Dashboard, Orders and an order's details, Platform Connections (list, create, edit), Users (list, create, details), Order, Receipt & Printer and Account settings with the notification settings modal, Branches, Print Bridge devices and setup, and Help. So does the Live Screen (`_OrdersDisplayLayout`): Board, List, Focus, the detail modal and the settings menu. Guided setup is covered for a tenant still in Setup: the setup checklist and the guided setup cards on the Dashboard, a section panel, and the Live Screen order-training panel with its practice order. Shared parts are covered with them: the sidebar, the mobile drawer, the sidebar menus, dropdowns, modals, alerts, forms and validation messages, tables and pagination, badges and focus rings, at phone and desktop widths, LTR and RTL.

**How it works.**

- The light token block on `body.wasla-tenant-shell` also re-declares the shared `--color-*` and `--bs-*` aliases from the `--wasla-*` tokens. Those body-level declarations win over the dark values `wasla-theme.css` sets on `[data-bs-theme="dark"]`, which is why the shell used to stay light. `[data-bs-theme="dark"] body.wasla-tenant-shell` now redefines the `--wasla-*` tokens, so every alias and every token-driven rule (including the existing dark component rules in `wasla-theme.css`) resolves dark.
- The dark values are the night palette, **warm graphite** (the owner's choice of 2026-12-15, from the Figma file "Wasla Orders · Gece Modu Alternatifleri", collection "Gece modu · renk", mode "Sıcak grafit"). It is one rule in `wasla-theme.css` on `[data-bs-theme="dark"] body.wasla-orders-live-display, [data-bs-theme="dark"] body.wasla-tenant-shell`, so the panel and the Live Screen share it. The shared dark block on `<html>` stays as it was for Central Admin; because its aliases (`--wasla-primary`, `--bs-body-bg`, …) resolve on `<html>`, the night rule declares every one the two screens read again on the body. The foundation's dark block and the Live Screen's dark block only map their names onto it; the sidebar's own surface (`#161412`, a step deeper than the page) is the one colour set in the foundation.
- What the night palette changes, for contrast and for the screens: page `#1B1916`, cards `#23201C`, hover `#2C2824`, selection and the selected sidebar link the stone `#36312B` (hover and selection are stone as in light mode, not an orange tint); text at least 4.5:1 on all of them, the selected stone included. The Wasla orange `#E87342` marks what is selected and keyboard focus (at least 4.2:1); orange text takes the lighter `#F0895C`; primary actions fill with the action orange `#C2532B` (`--wasla-action`), so their white label is 4.6:1 instead of the brand pairing's 3.0:1. Approve is the night success green `#2E7A50` (white 5.2:1). Input and outlined-button borders are `#787066` (3:1 or more); input focus adds a solid orange ring. Order status has its own colours (above); the Live Screen's Board bands are each status at 22 % of the card (completed 18 %), with primary text on them, and the Board backdrop is the page colour so the cards stand out. Order status badges use the same tints with each status's lighter text step. Grey-blue neutrals (Delivered, secondary badges and alerts, the cancelled KPI icon, the Live Screen's paused sync) are the night palette's stone and secondary text; Reports' greys are warm greys of the same lightness, its chart and platform hues unchanged.
- Local overrides exist only where a fixed colour prevented theming: the Users avatars and role pills; the Bootstrap utilities `.text-danger` (Bootstrap's `#dc3545` is 3.9:1 on a dark surface), `.text-bg-light`, `.btn-light` and `.table-light`; the dark link colour, which no longer recolours Wasla buttons rendered as links; on the Live Screen, Reject, the "sound is active" pill, the column counts and the Trendyol GO plate in List; and the text of the notification highlight preview. The Live Screen does not load the foundation, so its dark body also defines the foundation token names the order-training panel uses (`--wasla-accent`, `--wasla-text-secondary`, …); in light mode the panel keeps its light fallbacks. `--wasla-accent-strong` has a dark value only; light mode uses the component fallback.
- Light on purpose in dark mode: the receipt paper preview, the Trendyol GO logo plate (its wordmark has black lettering) and the highlight colour swatches.
- Known contrast exceptions (they do **not** meet WCAG AA for normal-size text):
  - Light mode only: white text on the Wasla orange of primary buttons is about 3.0:1 (the brand pairing). In dark mode primary buttons use the action orange (4.6:1).
  - Recently completed Live Screen orders are deliberately dimmed and may fall below AA for normal-size text.
  - Disabled options are dimmed, and an unchecked switch's knob is faint.

**Not themed (light only).** Pages that do not use `_TenantLayout`, `_OrdersDisplayLayout` or `_AdminLayout` have no theme script and stay light; see [architecture.md](architecture.md#theme) for the list (sign-in and password pages, the error page, public, signup and status pages). Central Admin keeps its own dark mode, unchanged: the tenant dark tokens are scoped to `body.wasla-tenant-shell` and the Live Screen body.

**Verification.** `TenantDarkModeBrowserTests` checks in a real browser that no visible surface is light and that visible text keeps WCAG AA contrast on the pages and states above, except the known contrast exceptions listed in How it works, which the test exempts (in dark mode the primary buttons are checked too); that light mode keeps its surfaces, and that a theme choice restyles open pages, also with storage unavailable. `TenantDarkThemeContractTests` keeps every literal colour token of the shell paired with a dark value, keeps the night palette one rule for the shell and the Live Screen with no alias of the shared dark block left to resolve on `<html>`, and keeps Central Admin's shared dark palette unchanged. See [../operations/testing.md](../operations/testing.md).

---

## Report page

**Owns:** the look of `/reports` (WAS-183), from the Figma page "Orders — Reports" in *Wasla — Web & App*. What each figure means is in [../orders/reporting.md](../orders/reporting.md#report-page).

- **Styles.** `wwwroot/css/wasla-reports.css`, every rule scoped to `.wasla-reports` (prefix `rpt-`), linked from the view. Surfaces, borders, text and radii are the foundation tokens; chart, outcome and status tokens are defined there for both themes.
- **Primary report actions.** `#C84B0F` with white text (4.7:1). White on the brand orange is about 3.0:1 at this text size. This is local to the report page and is not an app-wide colour change.
- **Platform colours** in the report's shares and daily charts are an exception to "platform colours stay on platform badges": they identify series, always with a badge or a label, and were checked for colour-blind separation.
- **Charts** are server-rendered markup with no chart library. Hover, tap and keyboard focus show the same values; arrow keys follow the screen in both directions; each chart has a table with the same rows. There is no entrance animation.
- **Filters.** Presets are links that apply at once from 768 px. Below 768 px the same controls are a bottom sheet (`offcanvas-md`) and apply with its button.
- **Refreshing.** Only the result region is replaced, so filter controls keep focus and stay usable. A newer request aborts the older one and a late answer is dropped.

Tests: `Reports/ReportsPageWebTests`, `Reports/ReportPageQueryTests`, `Web/ReportsPageBrowserTests`, `Web/reports-page.test.js`, and the report sections in `TenantDarkModeBrowserTests`.

---

## Menu and products screen (colour)

**Owns:** the colour and surface hierarchy of `/platform-management/menu` and a connection's own menu page, from the owner's colour reference of 2026-12-13, with the shared selection colour and the category headings of the owner's preview of 2026-12-14. Behaviour, roles and the command lifecycle are unchanged.

- **Where.** One block at the end of the menu section of `wasla-theme.css`. Its `--wasla-menu-*` variables are foundation tokens or a mix of two, with a dark value where the light one would not suit; no new palette.
- **Surfaces.** The canvas stays `--wasla-canvas`. The toolbar, the list and the details card are `--wasla-surface-elevated` (white; dark keeps `--wasla-surface`) with an edge halfway between `--wasla-border` and `--wasla-border-strong`. A category's heading is a step darker than its rows: `--wasla-border` 45 % into `--wasla-surface-muted` (dark: `--wasla-canvas` 60 % into `--wasla-surface-muted`). The details' "read from the platform" block stays on `--wasla-surface-muted`.
- **What is chosen.** The product shown in the details takes `--wasla-selected-bg` (`#FFF4E8`) with the 3 px `--wasla-accent` edge at the reading start, mirrored right to left. The chosen "Show" chip keeps `--wasla-accent-soft` with a `--wasla-accent` edge. The details card carries a 2 px `--wasla-accent` line on top. The sidebar's selected link keeps the sidebar's own colour ([Tenant sidebar](#tenant-sidebar)).
- **Category headings.** A heading is one button that fills it (the heading's inset is the button's padding), so the area the pointer lights up is the area a click opens or closes. Every chevron is action orange 85 % toward the main text, as in the preview; an open category also carries a 3 px `--wasla-accent` edge at the reading start (mirrored right to left) and its chevron points down. Hover, only where the pointer can hover (`@media (hover: hover)`), and keyboard focus give the heading a warmer step: its stone 45 % into `--wasla-selected-bg` (dark: 90 % with 10 % `--wasla-accent`), its name, count and chevron at least 4.5:1 there. The step fades in 140 ms only when motion is allowed.
- **Hover and focus.** A row's and a chip's hover is `--wasla-surface-muted` (dark: text at 4 %). Keyboard focus on a row, a product's name, a category heading and the chosen row's controls is a 2 px `--wasla-accent-hover` ring, at least 3:1 on the selection colour (the shell's brand-orange ring is about 2.8:1 there); a chip's ring is the same colour.
- **Status and text.** Green on sale, red off sale, amber awaiting verification and uncertain results, blue changed outside Wasla, each with its word and mark. Take off sale stays a bordered white button. On the selection colour, on a category's heading and in the details' read block, secondary text and the green, red and blue words step toward the main text (`color-mix` with `--wasla-text`: 75 %, 80 %, 80 %, 75 %) and the chosen chip's text is `--wasla-accent-hover` 85 % toward it, so every word keeps at least 4.5:1.

Test: `PlatformMenuBrowserTests.WhatIsChosen_TakesTheSelectionColour_AndCategoriesSitDarkerThanTheirRows` (Turkish and Arabic light at 1,440 px, Turkish dark at 390 px; the category headings under a real pointer and keyboard focus).

---

## Logo

The approved Wasla logo is the orange (`#E87342`) lowercase "wasla" wordmark. It has no separate symbol.

| File | Role |
| --- | --- |
| `docs/brand/wasla-logo-source.svg` | The approved master: a 612 × 792 page with a white background. Not served. Its glyphs were corrected on 2026-12-06 (smoothed outlines, lower counters in the a, rebalanced letter spacing) and match the Figma `Logo/Wasla` component. |
| `src/Wasla.Web/wwwroot/images/brand/wasla-logo.svg` | The canonical production asset, derived from the master by two changes only: the `viewBox` is cropped to the wordmark (`213.9 255.4 180.14 68.1`, aspect ratio about 2.65) and the two white background rectangles are removed so it sits on any surface. The glyph paths, transforms and colour are byte-identical. |

Rules:

- Web renders the logo only through the `_WaslaLogo` partial (`WaslaLogoModel`: a placement class, and `Decorative` for an empty alt). Do not inline the SVG, embed it as Base64, redraw it in CSS or replace it with a font.
- Set only the height (`.wasla-logo--sidebar`, `--admin-sidebar`, `--admin`, `--auth`, `--header`, `--status`, `--marketing`, `--hub`); the width follows the aspect ratio. The collapsed tenant rail shrinks the full logo to the rail width rather than widening the rail.
- Alt text is `Brand.LogoAlt` ("Wasla"). Use `Decorative = true` where the logo is inside content already hidden from or named for assistive technology. Plain-text mentions of Wasla stay text.
- One colour works on the light and dark surfaces in use (Central Admin dark mode, the Print Bridge app); there are no logo variants.
- The Live Screen empty state shows the logo as a decorative CSS background of the same file.
- Wasla Print Bridge ships the same file, linked from Wasla.Web at build time rather than copied; see [../integrations/print-bridge.md](../integrations/print-bridge.md).
- The browser tab icon is the Wasla app icon: the wordmark's first letter in white on the orange tile, the same recipe as Print Bridge's `WaslaAppIcon`. Every Razor document links it in its `<head>` through `Views/Shared/_FaviconLinks.cshtml`. The partial links `images/brand/wasla-app-icon.svg` and `favicon.ico`, which holds 16, 32 and 48 px images rendered with `WaslaAppIcon.Render`. Both links carry a version query, so a browser does not keep an icon it cached earlier.
- Email templates show "Wasla" as text: SVG images are not reliably displayed by mail clients.

---

### Tenant sidebar

- Groups: Operations, Receipt printing and "Setup and settings", each a small heading (12 px, secondary text mixed a quarter toward the main text so it keeps AA contrast on the sidebar) above its links; "Setup and settings" is a disclosure whose chevron points down when open and toward the reading direction's end when closed. Store status and Menu and products sit between Operations and Receipt printing as two links without a heading, with a rule below them. Help and guides, the language and theme controls and the user row sit in the fixed foot. Roles and routes: [../product/roles-and-permissions.md](../product/roles-and-permissions.md#sidebar-navigation).
- The main list scrolls (it does not wrap: Bootstrap's `.nav` wrapping is turned off there), and a long label wraps to a second line instead of being cut. Logout uses the danger text colour.
- Colours: hover is warm stone (`--wasla-sidebar-hover-bg`, `#F4F0E9`, the owner's choice of 2026-11-13) on the `#F1EDE6` sidebar. The selected page link, on every screen, is a step darker stone (`--wasla-sidebar-selected-bg`, `#EAE5DE`, the owner's choice of 2026-12-14 after the Figma sidebar reference) with a 650 label and the main text colour, and no edge (removed on 2026-12-14; the icon shows the selection); its keyboard focus ring is `--wasla-accent-hover` (at least 3:1 there). The selection colour `#FFF4E8` belongs to what is selected inside a screen (product, platform and today rows) and to the language menu's active item. Dark mode uses the night palette's stones: hover `#2C2824`, the selected link `#36312B`. `WaslaVisualFoundationTests.TenantSidebar_HoverAndTheSelectedLinkAreWarmStone_OnEveryScreen_AndTheChosenLanguageKeepsTheSelectionColour` and the colour tests of the menu and store status screens check it.
- Selected icon (owner's choice of 2026-12-14): the selected page link's icon keeps its dark outline (the main text colour; light in dark mode) and fills its inner parts with `--wasla-sidebar-icon-fill`, the Wasla orange. Unselected icons stay outline only, pixel for pixel. The outline is the Bootstrap Icons glyph as before; the fill is a second copy of the same glyph, transparent, under it, cut to the inner parts' shape by a mask drawn from the glyph's own (MIT) paths, so it lines up at every size, on the rail, in the drawer and right to left, and the selected link's padding is the unselected link's so the icon and label do not move. The parts: Dashboard the dial; Orders the bag below the handle; Live Screen the screen; Reports the three bars; Store status the awning and the door (not the window); Menu and products the page; Devices the printed sheet; Printing setup the tray; Receipt and printer settings the paper; Platform connections the plug body; Branches the pin; Users the person in front; Order settings the gear around its open centre; Account settings the circle behind the person; Help and guides the circle behind the question mark. Only the sidebar's page links: the language, theme and user controls, Logout and the group headings keep their icons. The fill meets the stone at about 2.4:1 in the light theme; it is always bounded by the outline, which keeps 5.2:1 against the fill and 12.4:1 against the stone, and the 650 label and `aria-current="page"` carry the selection as well. `PlatformMenuBrowserTests.TheSidebar_PutsStoreStatusAndMenuUnderOperations_ExpandedCollapsedAndInTheDrawer_ByKeyboard` checks it from screenshots, open, on the rail and in the drawer.
- Forced colours (a Windows contrast theme, 2026-12-15): the browser replaces the stone and drops the icon fill and any shadow, so the selected page link would look like the others, and on the rail nothing would mark it. There the selected link is a block of the system selection colours: `Highlight` behind it, `HighlightText` for its label and icon outline. It opts out of further forcing (`forced-color-adjust: none`), because the browser's text backplate would otherwise cover the label and icon with `Canvas`. The fill layer is hidden and the rail's icon background cleared, the padding is unchanged, and the icon and label do not move. Keyboard focus on a page link is a 2 px `CanvasText` ring 2 px outside it, so focus differs from the selection in colour and shape, also on the selected link. In Chromium's emulated palettes the block stands 14.4:1 (dark) and 15.1:1 (light) against the sidebar, the icon and label the same on the block, and the ring 21:1 against the sidebar. Only the sidebar's page links. The normal light and dark look is unchanged. The same browser test checks it on the rail and in the drawer.
- Collapsed rail: group headings are visually hidden and a rule separates the groups (the rule below Store status and Menu and products is that one rule); the "Setup and settings" toggle shows a sliders icon and opens its links as icons in the rail. The phone drawer keeps the expanded look.
- Figma reference: the component set [`Wasla/Sidebar · Onaylı (2026-12-11)`](https://www.figma.com/design/0oU2DHzIodHJ2tVX1g2UnH/Wasla?node-id=2441-229) on the page "Menü ve ürünler", section "Bileşenler · menü ve mağaza ekranları", the owner's sidebar reference of 2026-12-11, with Store status and with Menu and products selected, matched to the application on 2026-12-14 (no edge; the selected icon's orange fill). Store status and Menu and products follow Operations without a heading, and Receipt printing reads Devices, Printing setup, Receipt and printer settings. Where the component differs from the product decisions above (for example a menu in the user row), those decisions apply.

## Store status screen (colour)

**Owns:** the colour and surface hierarchy of `/platform-management` (Store status), from the Figma file *Wasla*, page "Mağaza durumu", section "Öneri · Görsel ayrım" (desktop `2562:2682`, phone `2562:3180`; one Trendyol GO branch), chosen by the owner on 2026-12-13. Behaviour, roles, the confirmation of Close (Open sends at once) and the menu entry are unchanged; the layout (list and week beside the panel when the content is at least 60rem wide, the panel first on a phone) is the existing one.

- **Where.** One block at the end of the branch section of `wasla-foundation.css`, every rule under `.wasla-platform-management`. Its `--wasla-store-*` variables are foundation tokens or a mix of two; no new palette.
- **Surfaces.** The canvas stays. The platforms list, the week, the menu entry and the branch's panel are `--wasla-surface-elevated` cards (dark: `--wasla-surface`) with an edge halfway between `--wasla-border` and `--wasla-border-strong`, 24 px apart on a wide page, where the week's table reaches the card's edges. Table headings are a step darker: `--wasla-border` 45 % into `--wasla-surface-muted` (dark: `--wasla-canvas` 60 % into it). The panel has a 2 px `--wasla-accent` line on top.
- **Selected.** The platform's row and today's row in the week take `--wasla-selected-bg` (`#FFF4E8`, 2026-12-14) with a 3 px `--wasla-accent` edge at the reading start (mirrored right to left). Today's name and its "Today" word are action orange 85 % toward the main text. The sidebar's selected link keeps the sidebar's own colour ([Tenant sidebar](#tenant-sidebar)).
- **State.** A compact badge at the end of its label's line, "Status on the platform" at the reading start (the owner's preview of 2026-12-14; it replaced the 26 px state in a coloured block). The badge is 15 px for every state at every width (`0.9375rem`, `calc(15rem / 14)` on the 14 px root below 768 px), a pill on the state's soft tint with a faint edge of its family (24 %), the word in that family 65 % toward the main text (at least 4.5:1) beside its mark: open `--wasla-success`, closed `--wasla-danger`, unknown or an uncertain result of the latest request `--wasla-warning`. The rules sit in the branch section of `wasla-foundation.css` (`--wasla-branch-tone`), the platforms table keeps its small copy of the state. A closed day in the week reads in `--wasla-text`, like the hours.
- **Open's pulse.** When the region appears with a settled Open (the page opens, the card is read again, a command's result arrives), a soft ring leaves the green mark twice (`wasla-branch-live`: 2.2 s each after 0.2 s, 4.6 s in all) and the mark then rests. Only the mark's box shadow moves, so the word, the badge and the line keep their size. It ends by itself in under five seconds, so it reads as a fresh read arriving rather than work still running, and it needs no pause control. While a command is followed (a follow address that is not empty), when the latest result is uncertain or the last read failed, and for Closed and Unknown, nothing moves; under reduced motion the mark stays still.
- **Text.** Secondary text on the selection colour, on the headings and in the last request steps toward the main text (75 %), so every word keeps at least 4.5:1, except the brand's white-on-orange primary button listed under [Dark mode](#dark-mode-in-the-tenant-app).
- **Not added.** The design's small "SEÇİLİ PLATFORM" eyebrow: the panel's header already names the platform beside its logo. "Refresh status" stays in the panel's header; the list's row holds no action, and a single platform has no "Refresh all".

Test: `PlatformBranchCardBrowserTests.WhatIsSelected_TakesTheSelectionColour_AndTheStateSitsInItsOwnColour` (Turkish and Arabic light at 1,440 px, Turkish dark at 390 px; open with its pulse and with reduced motion, closed and result uncertain).

## Live Screen Board (B2 + 3+2)

**Owns:** the look of the Live Screen's Board and its order card, from the Figma file *Wasla*, page "Canlı Ekran · Açık tema alternatifleri": the main Board and the final card (`2687:10436`), the late card examples (`2693:11228`) and the move from On the way to the order's details (`2692:11351`), chosen by the owner on 2026-12-16 (palette B2, layout 3+2). Behaviour is in [../orders/live-screen.md](../orders/live-screen.md#views-board-list-focus).

- **Where.** The Board section of `wasla-live-screen.css`, every colour a `--lv-*` token set on `.wasla-live-screen-page` with a dark value in its dark block; `wasla-theme.css` keeps the grid (three working columns at least 18rem and the summaries) and the shared card base.
- **New cards.** A New card carries the soft tint of the user's highlight colour, B2 amber by default (`#FFF6E3`, edge `#E3CB92`; dark: `--wasla-status-new` at 14 % of the card surface). The arrival effect uses the colour's strong tone (`#FBE7B8` for the amber) and a ring of it. The tint is a layer under the card's content (`::before`) and the ring the card's outline, because the dark theme forces every card's own background and shadow; the edge keeps its colour there too. The tones (`--lv-new-*`) and the arrival keyframes are in `site.css` and a custom colour's tones come from `orders-new-order-tones.js`, because the notification settings preview shows the same two cards: one arriving with the chosen effect and one waiting for approval. The colour choices show each colour's arrival tone on a light card; the stored default "yellow" is the B2 amber.
- **Card.** The waiting time sits in a chip (`--lv-chip`); Late is a warning icon and the word under the time on a soft red (`#FCE9E6` / `#A8321F`), never colour alone. A quantity of 2 or more is a dark chip (`#2A2A28` with white text; in dark mode a lighter stone, `#6B6257`, so no light surface appears). The order note is a quiet box with an amber bar (`#F7F6F2`, `#B07A0C`, label `#7A5300`; dark keeps the earlier warm note). Approve is the night success green `#2E7A50` in both themes; Mark ready is graphite (`#2A2A28` with white text; in dark mode the night palette's action orange `--wasla-action`, like every primary button there); Reject is outlined like Details, with no fill of its own so the card's tint shows, a 1 px `#D9D9D5` line and `#A3302B` text (dark mode keeps its soft red). Every button is at least 44 px tall and Details is 14 px text.
- **Headings.** Column and summary headings are white with the column's status colour (the colour of its cards' stripes) as a 3 px line on top; the count is a grey chip (`#EFEFEC`, text `#1D1D1B`), amber for New (`#F6E7C4`, text `#6B4A00`). Dark mode keeps the night palette's status bands and counts. List groups and Focus queue groups keep their status-tinted band.
- **Summaries.** On the way and Completed are bordered boxes with a heading like the columns' and one line per order. The heading's chevron points down while the summary is closed and up while it is open; a line's chevron points toward the reading direction's end (mirrored in Arabic) and opens the order's details.

Test: `LiveScreenBoardBrowserTests` (Turkish and Russian at 1,440 and 1,920 px, Arabic, dark and 390 px, and the settings preview measured against a real arriving order in both themes, default and saved custom colour; screenshots with `WASLA_TEST_SCREENSHOTS`) and the Board card tests of `Orders/live-screen-coordinator.test.js`.

## Typography

- System / local font stacks. Do not add a font CDN.
- Exception: the public marketing pages (see [Public marketing site](#public-marketing-site)) self-host the two Wasla Marketing typefaces from `wwwroot/fonts/`. The tenant app, Central Admin and the Live Screen keep system fonts.
- One semantic `H1` per page; clear section hierarchy
- Validate layout in tr-TR, en-US, ar-SA, ru-RU (Arabic line-height / RTL)

---

## Responsive, RTL, focus, reduced motion

- Mobile tenant nav: off-canvas (foundation/theme implement shell behavior)
- RTL via `dir` + `rtl.css` + logical border/margin where foundation/theme already use them
- Focus rings on Wasla controls; do not remove outline without a visible replacement
- Theme and Live Screen CSS include `@media (prefers-reduced-motion: reduce)` blocks; JS view transitions also check the media query
- Under reduced motion AdminLTE 4.0.0-rc3 sets `.fade{display:block}`; `wasla-theme.css` keeps closed modals (`.modal.fade:not(.show)`) hidden. Do not override `.fade` itself: Bootstrap's own rules already keep closed toasts, tab panes and collapses hidden

---

## Public marketing site

**Owns:** the homepage (`/`), the Wasla POS page (`/pos`), the contact page (`/contact`), the privacy notice of the contact form (`/privacy-notice`), the coming-soon page, and the shared header and footer of `_PublicLayout` (WAS-155). The homepage, contact page, privacy notice, header and footer follow the Figma file *Wasla Marketing*, page "Wasla Landing — Refined Direction" (`259:496`: desktop `265:729`, mobile `271:1372`, contact and privacy notice in section 06). The `/pos` page body still follows the earlier POS frame `18:2`. Figma is the visual source only; what the pages may claim follows the product state and the decisions below.

- **Coming soon (what is published today).** Until the company side is ready the marketing host publishes only a coming-soon page (decision of 2026-10-28). `Wasla:MarketingSite:FullSiteEnabled` (default `false`, `MarketingSiteOptions`) controls it. While it is `false`, `/` renders `Views/Home/ComingSoon.cshtml` and reads no plan prices. `/pos`, `/contact` (GET and POST) and `/privacy-notice` answer 404 through `FullMarketingSiteRequiredAttribute`, a resource filter that runs after the antiforgery check and before the contact rate limit, so a closed submission stores and sends nothing. The shared header and footer switch to their `--soon` variants on every public page: the header carries the logo, sign-in and the language menu; the footer carries the copyright, the contact e-mail and Instagram. The page follows the Figma page "Wasla — Yakında Sayfası" (`333:22`), recommended direction v2 "Mutfak ısınıyor": desktop `340:298`, mobile `341:328`. The whole page lies on the ocakbaşı photo in the brand duotone: greyscale, multiplied by the brand orange, its blacks lifted to ink, shaded under the text. `PublicLayoutViewData.ComingSoonPage` puts `wm-site--coming-soon` on `body`, so the header and footer turn light on dark. It shows a headline sized per language, a one-sentence description, a mailto link and Instagram. It shows no price, platform name or logo, signup, form, integration status or claim about restaurants using Wasla. Sign-in is an addition to the Figma frame, kept so existing restaurants can still reach the WAS-66 entry. Setting the key to `true` publishes the full site described below unchanged.
- **Pilot application (`/pilot`, WAS-217).** Follows the Figma file *Wasla — Web & App*, page "WAS-217 · Pilot Başvuru · Claude Alternatifi". `PublicLayoutViewData.StandalonePage` drops the shared header and footer: from 992 px the page is split, a dark ink panel on the start side (logo, headline, the three steps, language menu, photo) and the form on the end side; below it the panel shrinks to a header strip and the form follows. The photo is "Restaurant Cashier Using Touchscreen" by iMin Technology (Pexels, Pexels licence; `images/marketing/pilot-order-screen.jpg`), credited under it. The file is the top 840 of the original 1,067 pixel rows: the cut removes the maker mark on the stand and the emblem on the apron, so no brand shows at any width (checked at 1,440 and 390 px, Turkish and Arabic). Desktop shows it at `object-position: 84% 30%`, the phone band at `100% 30%`. Styles are the `.wm-pilot*` block of `wasla-marketing.css`; `wasla-marketing.js` keeps the submit button from sending twice and moves focus to the first error or the received heading. Behaviour, storage and the legal configuration are in [../operations/pilot-applications.md](../operations/pilot-applications.md).

- **Styles.** `wasla-marketing.css`, every rule scoped to a `wm-` class, so tenant, Admin and the other public pages are unaffected. `landing.css` still styles tenant-not-found and tenant-address-required; the signup page uses `wasla-signup.css` ([Signup page](#signup-page)), and the registration status and checkout pages add `wasla-registration-status.css` to it ([Registration status and checkout pages](#registration-status-and-checkout-pages)). The marketing tokens (`--wm-*`, on `.wasla-landing`) are the Figma design-system values; brand orange, action orange, canvas, surface, borders and ink equal the foundation tokens above. The extra peach, sand and ink surfaces come from the same Figma file; they are not a second palette. Form errors use the product's one danger pair (`--wm-danger` `#b4232c`, `--wm-danger-soft` `#f6e2e1`, the foundation's `--wasla-danger` and the signup page's `--su-danger`). The rules build on the Reboot of the Bootstrap stylesheet in `_PublicLayout` (box sizing, body margin, heading and form defaults), so that stylesheet stays on the marketing pages. The marketing pages load it and Bootstrap Icons from the site's pinned copies in `wwwroot/lib/`, the same files as on jsDelivr, so they contact no other origin (WAS-248; [architecture.md](architecture.md#bootstrap-files-cdn-and-pinned-copies)). Signup and the other public pages of `_PublicLayout` keep the CDN.
- **Type.** Bricolage Grotesque (headings; the display sizes use its ExtraBold at the 96 pt optical size), Figtree (text) and IBM Plex Mono (eyebrows, captions, footer headings and the kitchen ticket), all SIL Open Font License 1.1 with their `OFL.txt`, self-hosted as Latin and Latin Extended subsets (Turkish included). Arabic and Cyrillic have no glyphs in them and use the system font; Arabic labels keep normal letter spacing. Mockup UI text uses the system font instead of Figma's Inter.
- **Primary action.** Action orange `#B94F2A` with white text (4.9:1). Focus is a 2 px action-orange outline with a soft brand-orange ring; the brand orange alone is 3.0:1 on white and is not used as the only focus indicator, nor as the colour of small text (the step numbers use action orange). Small text on the soft orange (`#FBE9DF`: the orange badge, a chosen contact topic) uses the darker action shade `#9E4122` (5.5:1); action orange there is 4.2:1.
- **Responsive.** Figma has 1440 px desktop and 390 px mobile frames. From 992 px the homepage hero ends with the order-flow strip (platforms, order, Print Bridge, kitchen printer); below it the strip is replaced by the vertical order flow of the mobile frame. The Live Screen mockup shows two columns below 992 px and one order per column below 768 px. Below 1100 px the header navigation folds into a menu button and sign-in sits next to it. Checked in a real browser at 1440, 768 and 390 px with no horizontal scroll, in Turkish, English and Arabic (right to left).
- **Header.** On the homepage the header lies over the hero photo, transparent with light text (`PublicLayoutViewData.HeaderOverlay`); every other public page keeps the solid canvas header. The language menu is in the footer.
- **Behaviour.** `wasla-marketing.js` opens the language menu and the mobile menu on click or keyboard (never on hover); Escape closes the open menu and returns focus. Without JavaScript the mobile navigation stays visible. The marketing pages (those that set `PublicPageMetadata`) load no Bootstrap JavaScript; signup and the other public pages of `_PublicLayout` keep it.
- **Mockups.** Product screens are decorative markup, not images: `aria-hidden="true"`, with the surrounding text carrying the content. Their sample orders (dish names, customer notes) are order data and are shown as such in every culture; their labels come from the app's own resources where the app has them. Wasla POS screens are labelled "Konsept arayüz" (concept interface).
- **Photos.** Real restaurant-kitchen photos from Pexels (free licence, commercial use allowed), in `images/marketing/` and credited on the page: Saad Emris (hero), Hasan Hüseyin Turan (Print Bridge), Yasin Onuş (closing panel, desktop), Esra Erdem (closing panel, phone), Rachel Claire (phone order flow). The Print Bridge screens are the app's own interface (`Wasla.PrintBridge/WebShell`) in its dark theme with sample data, and `images/brand/wasla-app-icon.svg` is the app's icon (the wordmark's first letter on the orange tile, the recipe of `WaslaAppIcon.cs`).
- **Platform marks.** The four platforms appear as logos only, without any integration status (decision of 2026-10-27): Trendyol GO and Yemeksepeti use the repository assets the app already shows, GetirYemek uses `getiryemek-plate.svg` (the purple plate, for light surfaces) and Migros Yemek `migrosyemek.svg`, both exported from the Figma file. The Trendyol GO wordmark comes from a third-party logo site, and permission to use each platform's mark in marketing is not confirmed yet.
- **Truthfulness.** No integration status (active, planned, rolling out) is written anywhere on the homepage. No "coming soon" label is shown next to Wasla POS on the homepage or in the shared header and footer (decision of 2026-10-27); the homepage POS section describes the product as being built and labels its screen as concept interface. The `/pos` page keeps its own notice. Calls to action lead only to existing flows: signup (`/signup`, with a plan), sign-in (`/auth/login` on the configured application host `app.wasla.tr`, which asks for the restaurant address; WAS-66), in-page sections, `/pos`, `/contact`, `/privacy-notice`, and the confirmed Instagram account `app.wasla.tr`. Instagram links open in a new tab (`target="_blank" rel="noopener noreferrer"`, with a visually hidden `Common.OpensInNewTab` note). Unconfirmed social accounts, a help centre and an FAQ are left out, not linked to placeholders.
- **Contact page.** A form (name, restaurant, e-mail, optional Turkish phone with a fixed `+90`, topic, message, privacy notice acknowledgement) and the direct channels `mehmetaliozdemir@wasla.tr`, `+90 544 669 56 91` and Instagram (`PublicSiteUrls`). `ContactController` stores each message in CentralDb (`ContactMessages`) and then e-mails it to `Wasla:Contact:RecipientEmail`; Central Admin lists the messages at `/admin/contact-messages` with their notification status. The e-mail is sent only when `Email:Provider` is `Smtp`; otherwise the message is stored and marked as not notified. Antiforgery, a hidden honeypot field and the `contact-submission` rate limit ([../architecture/authentication.md](../architecture/authentication.md#credential-rate-limiting)) protect the form.
- **Privacy notice.** `/privacy-notice` is the KVKK article 10 notice for the contact form, written for this form and still a draft: it names Wasla as the data controller without a company title or address, and has not had legal review.
- **Metadata.** Each page sets its title, description, canonical URL and Open Graph tags through `PublicPageMetadata`. The canonical URL is built by `PublicSiteUrls` on the configured marketing domain (the apex), never from the request host; only a local run on `localhost` or an IP address keeps its own host. The redirect from `www.` belongs to deployment (WAS-76).

`PublicMarketingSiteTests` renders the four pages in every culture and checks the metadata, one `H1`, every link target, the external links, the images, the decorative mockups and the absence of "coming soon" next to Wasla POS. `ContactPageWebTests` and `AdminContactMessagesWebTests` cover the form and its Central Admin list. `MarketingVendorFilesTests` checks the bytes of the pinned Bootstrap and Bootstrap Icons copies; with `PublicMarketingSiteTests`, `ComingSoonPageTests` and `PilotPageWebTests` it checks that every marketing page links them and takes no stylesheet or script from another site. `MarketingVendorFilesBrowserTests` opens the marketing pages in a browser that reaches only the test host: Bootstrap's Reboot applies and the icon font loads from the site.

---

## Signup page

**Owns:** the look of `GET /signup` (WAS-194). It follows the Figma page "02 · Claude — Kayıt ve Ödeme" (`11:345`; developer notes `48:4282`): a registration receipt ("kayıt fişi") beside the steps. What the page saves, verifies and submits is the registration draft API ([../architecture/signup-registration.md](../architecture/signup-registration.md)); the page decides none of it.

- **Structure.** One page under `_PublicLayout` (its shared header, in the default coming-soon mode the logo, sign-in and language; the Figma's standalone signup header is not used). Five steps in one form: Plan, Restaurant, Account owner, Phone verification, Review. From 992 px the receipt sits beside the steps (sticky) and lists each step as done, current (`aria-current="step"`) or upcoming, with an Edit button for done steps and the amount below a perforation. Below 992 px a strip fixed to the bottom carries the amount and the step's main action and opens the same receipt as a modal sheet (`<dialog>`); the page reserves the strip's measured height, and the strip steps aside while the on-screen keyboard is open (`visualViewport`). On the review step the receipt is replaced by the subscription card with the submit.
- **Grid.** The page uses the public header's container (`min(1280px, 100% - 2 × gutter)`, gutters 20 px and from 768 px 32 px, as `.wm-container--wide`), so at every width the steps start at the logo's edge, and from 992 px the receipt (320–376 px, 408 px from 1200 px, where the step column still has its full measure) ends at the header's end. The step column is one 680 px measure for the heading, lead, cards and fields (wider than the Figma's 624 px, so the gap to the receipt stays moderate on wide screens); below 992 px it starts at the logo's edge too, like the progress bar above it. The space above the step bar is 24 px, and 16 px separate the bar from the title.
- **Styles.** `wwwroot/css/wasla-signup.css`, every rule scoped to `.su-shell` (prefix `su-`), linked from the view. Its `--su-*` tokens are the foundation and marketing values (canvas, surface, borders, ink, brand and action orange, success); only the danger pair (`#b4232c` / `#f6e2e1`) and the selected-row tint (`#fdf4ee`, chosen list rows and chips) come from the Figma variables. The chosen plan's row, its features included, is a very light warm gray (`--su-plan-selected` `#f3f1ed`, the owner's choice). Controls 48 px with 8 px radii, cards 16 px, chips are the only pills. Light only, like every signup and status page.
- **Address lists.** City, district, neighbourhood and street share one searchable list (`su-combo`, `signup-combobox.js`; behaviour in [../architecture/signup-registration.md](../architecture/signup-registration.md#address-fields)). The field is a normal 48 px control with a chevron; while the list is open a search icon leads the text. The list is a surface panel (1 px border, 12 px panel radius, soft shadow) anchored to the field at its width, 44 px rows, about six and a half visible, scrolling inside. The active row takes the muted surface, the chosen row the selected tint with a check, matched letters are bold (no highlight colour). The row that keeps typed text is in action orange behind a pencil icon. Loading, empty, no-match and failed states sit under the rows; a failed list also shows a danger-coloured message with a retry under its field. The field takes its text's direction (`dir="auto"`), so in Arabic a Latin name runs left to right; its padding follows the page, keeping the chevron and magnifier clear, and an empty field shows its placeholder right to left. Below 576 px the neighbourhood takes the full width, with the postal code under it.
- **Secondary actions.** Back, Edit (review and receipt), change number, Show / Hide, retry and resend take the public header's "Sign in" hover background (`--su-secondary-hover` = `--wm-surface-muted`, `#f4f0e9`), the owner's choice; their text and icons keep their normal colour (action orange on it is about 6:1). Their keyboard focus keeps the orange outline; disabled ones keep their disabled look. Only the signup page and the registration status and checkout pages use this token.
- **Password Show / Hide.** One quiet text control ("Göster" / "Gizle") inside the field's end (`su-reveal`): action-orange 600-weight text, no fill, border or box of its own, underlined on hover, a 2 px outline on keyboard focus, 36 px tall and at least 44 px wide. The field keeps its own border, focus ring and error state, with its end padding clear of the longest label; Edge's reveal eye is hidden.
- **Verified phone.** The 1.2-second confirmation after a fresh verification is one success-green line (check icon, sentence, small spinner) above the step's button, its sentence announced from a separate status region; under reduced motion it shows without the spinner. The code field's check sits at its right end in every language, since the code runs left to right.
- **Type.** Bricolage Grotesque for the step titles and amounts, Figtree for text, IBM Plex Mono for the panel address and the SMS code, all from `wwwroot/fonts/` (declared in `wasla-marketing.css`). Arabic and Cyrillic use the system font; Arabic keeps normal letter spacing and a taller line.
- **RTL.** Logical properties throughout; the back arrow flips. The panel address, phone fields, the SMS code, countdowns and amounts stay left to right (`dir="ltr"`, `<bdi>`, or isolate characters in composed text); user values in the review keep their own direction (`dir="auto"`) and line up with the page's side.
- **Focus and motion.** A 2 px action-orange outline with a 2 px gap; fields add a soft orange ring. Step changes move focus to the step title; one invalid field takes focus, several show a linked error summary that takes focus. Spinners slow down under reduced motion; there are no entrance animations.
- **Money wording.** "Due today" and automatic renewal are shown only where a payment step can follow (the Development payment simulator). Elsewhere the amount is labelled as the plan price with its period and VAT text, and the pending page keeps its own payment copy. Amounts and VAT texts are the Central Admin prices in effect ([../architecture/billing.md](../architecture/billing.md)); nothing is derived on the page.
- **Without JavaScript** the page shows a localized notice instead of the form: the steps need the draft API.

Tests: `Signup/SignupFlowBrowserTests` (the page in a real browser over the real API), `Signup/SignupPageMarkupTests` (markup, resources in all five files) and the signup Node tests; see [../operations/testing.md](../operations/testing.md).

## Registration status and checkout pages

**Owns:** the look of `/signup/pending/{id}`, `/checkout/review/{id}`, `/checkout/success/{id}`, `/checkout/failed/{id}`, `/checkout/cancelled/{id}` and the rate-limited checkout page. They follow the Figma page "03 · Güncel kayıt durumu ve ödeme" (`91:345`; desktop frames `92:1954` pending, `92:2035` checkout summary, `92:2113` payment received, `92:2191` panel ready, `92:2258` payment not completed, `92:2302` cancelled; public `95:1107`, Development simulator `95:1188`, no price `95:1275`; 390 px Turkish and Arabic variants). The older page "02" holds future payment concepts and is not their specification. What each page may show and offer is decided on the server ([../architecture/tenancy.md](../architecture/tenancy.md), [../architecture/billing.md](../architecture/billing.md)); the pages present it.

- **Structure.** `_RegistrationStatusLayout`: the signup canvas under a header with the logo (not a link: the status page is also served on a pending registration's own host) and the shared language menu (`_PublicLanguageMenu`); no footer. The signup grid: a 680 px main column at the logo's edge and, from 992 px, a 408 px registration card (`su-receipt`) at the header's end, sticky; below 992 px the card follows the content. Each page has a Bricolage title and a lead; Pending and Success add a progress list, Ready a sign-in card and the panel's next steps, Checkout the business and owner rows with the card's amount below a perforation.
- **Terminal state.** `/checkout/cancelled` (`92:2302`) is a short end state, so it drops the two-column layout and the registration card: one bounded card (`su-terminal__card`, up to 720 px, surface with a 1 px border, 16 px radius and the card shadow) centred in the space under the header and held a little above its middle. Inside, left-aligned: the slash-circle icon in a 44 px warm stone circle with the "İptal edildi" chip, the title, the explanation, and "Yeni kayıt oluştur" (primary) with "Ana sayfaya dön" (quiet) on one row from 576 px, stacked below. Below 768 px the card fills the page gutters with 24 px padding.
- **States.** The chip, the progress list, the title and the actions come from the stored registration status (`RegistrationStatusPresentation`): awaiting payment, payment received (panel being prepared) and panel ready are separate states, and the panel action appears only for a provisioned registration whose model carries an absolute http(s) `PanelLoginUrl`. The tenant address is a link only then too (`TenantAddressUrl` is set only for a provisioned registration); before that it is monospaced text. Nothing polls: while the panel is prepared the page offers "Durumu yenile", a plain link to the same page, and says the "Panele git" button will appear there. A cancelled registration offers "Yeni kayıt oluştur" (the marketing signup page) first and the way home second. No page promises a completion time, a charge or a ready panel. Pending and Success show no amount or renewal date (their model has no price).
- **Who sees what.** The applicant (ownership proof, `ShowPrivateDetails`) gets the business and plan in the card and every contact detail under "İletişim bilgileri" (owner name, email and phone, business phone and email, registration date). It is one shared disclosure for every owner status page: a full-width row of at least 44 px under a hairline, the title and the name · email preview at the start and the chevron at the end; opened, a label/value grid (184 px label column, stacked below 576 px). Anyone else gets the neutral "Kaydın durumu" page: the status, the progress list and the address only. Failed and cancelled stay generic for every browser.
- **Checkout.** Amount, currency, VAT and period come only from the server's `BillingPriceQuote`; without one the card says the price has not been set and shows no number. Outside Development a notice says online payment is not available yet; the Development simulator sits in its own dashed "test environment only" panel below the page's actions.
- **Styles.** `wwwroot/css/wasla-registration-status.css` on top of `wasla-signup.css`, its root class `.su-status-page` (`.su-status` is the signup form's inline status line). It adds an info notice (`#e1eaf4` with a `#2f5a8a` icon), a warning notice for the rate limit, neutral and danger chips, and the progress markers (done in the success pair, failed in the danger pair, upcoming as an outlined circle). Primary actions are the signup's orange button; secondary ones (Ana sayfaya dön, Kaydı iptal et, Yeni kayıt oluştur, the contact disclosure) take `--su-secondary-hover` (`#f4f0e9`) on hover with their text unchanged, and the orange focus outline. Light only.
- **Alignment.** Text lines up on two guides: the column edge (title, lead, primary button, the text of quiet actions and of the contact row, whose 12 px padding and hover area reach into the gutter through a negative start margin) and the progress steps' text line, 44 px in (status notices use a 14 px start padding so their text lands there; signup form notices keep 20 px). The contact section sits 32 px below the actions.
- **RTL and long values.** Logical properties; values align to the end of their row, domains, phones and emails are isolated left to right, and long names, emails and addresses wrap inside the column at 390 px.

Tests: `Signup/RegistrationStatusPagesRenderedTests` (state-dependent actions, owner and public visibility, the simulator only in Development, Arabic right to left, and `RegistrationStatusPresentationTests`), `Signup/CheckoutReviewPriceRenderedTests` (amount, VAT and period from the quote, nothing without one, no amount on the status page), `Signup/SignupRenderedResponseTests` and `Signup/SignupAbuseProtectionTests`.

---

## Future

- Gradual migration of theme accent/status tokens onto foundation values
- Optionally load foundation on Live Display once operational styles are verified against warm tokens
- Do not claim every screen already matches this document

---

## Source map

| Concern | Location |
| --- | --- |
| Canonical guidance | `docs/frontend/design-system.md` |
| Historical rationale (not normative) | `docs/wasla-design-language-v1.md` |
| Foundation tokens | `src/Wasla.Web/wwwroot/css/wasla-foundation.css` |
| Theme / components | `src/Wasla.Web/wwwroot/css/wasla-theme.css` |
| RTL helpers | `src/Wasla.Web/wwwroot/css/rtl.css` |
| Logo (canonical asset, partial) | `src/Wasla.Web/wwwroot/images/brand/wasla-logo.svg`, `Views/Shared/_WaslaLogo.cshtml` |
| Logo master | `docs/brand/wasla-logo-source.svg` |
| Signup page | `src/Wasla.Web/wwwroot/css/wasla-signup.css`, `wwwroot/js/signup/*.js`, `Views/Signup/Index.cshtml`, `Views/Shared/_Signup*.cshtml` |
| Registration status and checkout pages | `src/Wasla.Web/wwwroot/css/wasla-registration-status.css`, `Views/Shared/_RegistrationStatus*.cshtml`, `Views/Signup/Pending.cshtml`, `Views/Checkout/*.cshtml`, `Models/Signup/RegistrationStatusPresentation.cs` |
| Report page | `src/Wasla.Web/wwwroot/css/wasla-reports.css`, `wwwroot/js/reports/reports-page.js`, `Areas/Tenant/Views/Reports/*` |
| Public marketing site | `src/Wasla.Web/wwwroot/css/wasla-marketing.css`, `wwwroot/js/wasla-marketing.js`, `wwwroot/fonts/`, `wwwroot/lib/bootstrap-5.3.3/`, `wwwroot/lib/bootstrap-icons-1.11.3/`, `wwwroot/images/marketing/`, `Views/Home/Index.cshtml`, `Views/Home/ComingSoon.cshtml`, `Views/Marketing/Pos.cshtml`, `Views/Marketing/PrivacyNotice.cshtml`, `Views/Contact/Index.cshtml`, `Views/Shared/_Public*.cshtml`, `Views/Shared/_Marketing*.cshtml` |
