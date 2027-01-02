# Frontend architecture

**Owns:** how Wasla Web UI is structured today — Razor, Bootstrap, vanilla JS modules, localization wiring, and cross-cutting browser concerns.

**Does not own:** order lifecycle ([../orders/lifecycle.md](../orders/lifecycle.md)), Live Screen operational detail ([../orders/live-screen.md](../orders/live-screen.md)), visual tokens ([design-system.md](./design-system.md)).

---

## Purpose

Describe the **current** frontend stack so contributors extend the existing ASP.NET MVC/Razor + Bootstrap 5 + vanilla JS pattern. Do **not** introduce React, Vue, or a heavy SPA build for MVP.

---

## Current implementation

### Stack

- ASP.NET Core MVC / Razor views and partials
- Bootstrap 5.3.3 + Bootstrap Icons 1.11.3: from jsDelivr, except on the public marketing pages, which serve pinned copies from `wwwroot/lib/` (see [Bootstrap files: CDN and pinned copies](#bootstrap-files-cdn-and-pinned-copies))
- Vanilla JavaScript IIFEs under `src/Wasla.Web/wwwroot/js/`
- Shared toast helper `wasla-toast.js`. The layout that loads it names the toast region and the close button in the current culture with `data-label-region` and `data-label-close` on its script tag; the script holds no UI text. Besides `key` and `durationMs`, a caller may pass `icon` and `tone` ([Toast](design-system.md#toast) lists them)
- Shared request helper `wasla-requests.js`, loaded by both tenant layouts through `_WaslaRequests` with its sentences. `WaslaRequests.send` sends nothing without a network and tells an ended session (401 or a redirect to the sign-in page) from a missing answer; `showProblem` says "no internet" or "your session has ended" with a way to sign in, inside an open dialog when there is one; a missing answer is left to the page, because the server may have acted. `submissionStopped` lets a form be sent again after the user stopped it in the browser. Page scripts use it instead of showing an error's own text.
- No frontend bundler requirement for orders JS (asp-append-version script tags)

### Bootstrap files: CDN and pinned copies

- **CDN.** The tenant app, the Live Screen, Central Admin, the tenant and Admin sign-in pages, signup and the other public pages of `_PublicLayout`, the registration status and checkout pages, `TenantNotFound`, `TenantAddressRequired` and `Error/Index` load Bootstrap 5.3.3 (CSS, and JS where used), Bootstrap Icons 1.11.3 and, where used, AdminLTE and the validation scripts from `cdn.jsdelivr.net` at pinned versions. When jsDelivr is slow or unreachable, these pages wait for it and then open without Bootstrap's styles and icons.
- **Pinned copies (WAS-248).** The marketing pages, the views that set `PublicPageMetadata` (homepage, coming-soon page, `/pos`, `/contact`, `/privacy-notice`, the legal texts, `/pilot`, `/pilot/privacy-notice`), and the public site's not-found page load Bootstrap's stylesheet and Bootstrap Icons from the site: `wwwroot/lib/bootstrap-5.3.3/dist/css/bootstrap.min.css` and `wwwroot/lib/bootstrap-icons-1.11.3/font/` (its stylesheet, and the `fonts/` folder beside it with `bootstrap-icons.woff2` and `.woff`). `_PublicLayout` chooses by the metadata, so these pages contact no other origin. They load no Bootstrap JavaScript.
- **The files.** Unchanged files from the npm releases, at the paths they have in the package. Each folder's `LICENSE.txt` names the package, the source tarball and its integrity, followed by the package's MIT licence. `MarketingVendorFilesTests` checks each file's SHA-384: the stylesheets match the files jsDelivr serves, and Bootstrap's matches the SRI hash of the CDN link. `.gitattributes` marks both folders `-text`, so a Windows checkout keeps their bytes. `wwwroot/lib/bootstrap/` (Bootstrap 5.1.0 from the project template) is not linked by any page.
- **Versions and caching.** The version is part of the folder name: an upgrade adds a new folder and changes the two links, and the old folder is removed. The links carry `asp-append-version`. The icon stylesheet requests its fonts by relative URL, with the release's own query string; the folder name keeps those URLs unique per release. Kestrel sends `ETag` and `Last-Modified` for static files, no `Cache-Control`, and does not compress. The repository's Nginx site configuration (`deploy/linux/nginx/`) adds no compression or cache rule for them. A returning visitor's browser therefore keeps them only as long as its own heuristics allow and then revalidates them with the server, where jsDelivr sends `max-age=31536000, immutable`. Compression and long-lived cache headers for these versioned files belong to the Nginx compression work (WAS-247).
- **Compression is required.** The two stylesheets are about 319 KB uncompressed; jsDelivr sends them brotli-compressed at about 33 KB. Served uncompressed, the marketing pages paint later than with the CDN on a slow mobile connection: in the local WAS-248 measurement (headless Edge, 150 ms latency, 1.6 Mbps, 4× CPU, median of 5) first contentful paint moved from 2.2 s to 3.9 s on the coming-soon page and from 3.0 s to 4.9 s on the homepage. With gzip it stayed within the measurement's noise on mobile and improved slightly on desktop. Production therefore needs compression of `text/css` in front of Web (WAS-247) before or together with the deployment that switches the marketing pages to the pinned copies.
- **Icon font loading.** The font face is the release's own (`font-display: block`, so an icon stays blank rather than showing a wrong glyph while the font loads). The font is not preloaded: the icons are decorative, and a preload would take bandwidth from the stylesheets, text fonts and hero photo on slow connections.

### Page composition

1. Layout chooses CSS (`_TenantLayout`, `_OrdersDisplayLayout`, public/admin layouts).
2. View renders markup + `window.waslaOrdersOptions` (or similar) with **localized message dictionaries** from `IStringLocalizer<SharedResource>`.
3. Scripts load in dependency order (core → feature modules → page bootstrap).

Supported UI cultures remain **tr-TR** (default/fallback), **en-US**, **ar-SA**, **ru-RU**. User-facing strings go through SharedResource; do not hardcode new UI copy in Razor/JS.

### `window.WaslaOrders`

`orders-core.js` builds the shared namespace from `waslaOrdersOptions`:

- URLs (table, live data, notification settings, detail panel, print, sync/order settings)
- `pollingIntervalMs` default `10000`
- `messages` map + `getMessage`
- toast/warning helpers, debug flags (`Wasla.ordersDebug`)
- feature attachments: `O.table`, `O.audio`, `O.liveStore`, `O.liveView`, `O.notificationSettings`, …

Other pages may use other option bags; Orders/Live Screen are the densest example.

### Module organization (`wwwroot/js/orders/`)

| File | Role |
| --- | --- |
| `orders-core.js` | Namespace, options, messaging |
| `orders-page.js` | Orders Index filters only (no live poll/sound) |
| `orders-table.js` | Table/card partial refresh helpers; optional `initPolling` (not started by Live coordinator) |
| `orders-actions.js` | Lifecycle POST, confirmation and antiforgery |
| `orders-action-preference.js` | The employee's confirmation preference: read on load and when the tab becomes visible, saved from the Live Screen menu |
| `orders-print.js` | Shared print / reprint action UI |
| `orders-audio.js` | Sound unlock, playback, browser notifications |
| `orders-notification-settings.js` | Modal load/save for notification preferences |
| `orders-automation-status.js` | Live settings chips for auto-approve / receipt |
| `orders-order-settings.js` | Order settings screen, and the receipt timing and copy count of Receipt settings. A save sends only the changed setting; one without a clear answer reads the saved settings and says what is true, or that it is not known |
| `settings/receipt-printer-settings-page.js` | Receipt settings: content, language, text size, texts and preview. Closed until the saved settings are loaded (a failed load offers to try again); a save sends only what was changed and keeps what is typed meanwhile |
| `orders-live-view.js` | Board/List/Focus selection |
| `orders-live-language.js` | The Live Screen's rules for following a language change, and what it hands to its next page (WAS-405) |
| `orders-live-store.js` | Snapshot coordinator + incremental render |
| `orders-live-list.js` | The List's lines ("Tabela"): their order, how heavy a waiting time looks, their few words, and their drawing ([../orders/live-screen.md](../orders/live-screen.md#list-layout-tabela)) |
| `orders-live-press-guard.js` | A press on the Live Screen counts only for the order that stood there before the orders moved ([../orders/lifecycle.md](../orders/lifecycle.md#confirmations-was-119)) |
| `orders-live-detail-modal.js` | Lazy detail fetch, the one detail client of the Live Screen and the side window |
| `orders-courier-arrival.js` | The line about the platform courier's expected arrival (WAS-357), on the Live Screen and in an order's details: its words and its countdown on the server's time |
| `orders-detail-view.js` | What the side window and the order-path page share: the history filter, the elapsed minutes, noticing a newer receipt, and restoring the focused control after a fresh read |
| `orders-delivery.js` | The courier steps in an order's details, on the order page and in the side window: take back, leave again, not delivered, close ([../orders/couriers.md](../orders/couriers.md#without-a-courier-app)) |
| `wasla-press-hold.js` | Waits for the end of a press before a script replaces the part of the page under it: the Orders list (WAS-383), Deliveries → Assignment (WAS-384), an order that waited for an answer (WAS-399) and the Live Screen's Board and List |
| `deliveries/deliveries-page.js` | Deliveries → Assignment: the choice, giving and taking back, reading the board again, the courier sheet on a phone. It sets `O.table.refreshOrdersTable`, so the order's window and its actions read the board again |
| `own-channel/setup.js`, `own-channel/setup-preview.js`, `storefront/storefront-preview.js` | The setup page of the own order channel ([../orders/own-channel.md](../orders/own-channel.md#the-setup-page-was-410)): loads each state of the left side by its own address, keeps what is typed, saves an open product when something else is pressed, and keeps the order page in the frame beside it up to date. The page works without them, apart from the preview |
| `own-channel/own-channel-page.js`, `own-channel/product-form.js`, `own-channel/share-card.js` | Its parts: sends a form once and asks before stopping or removing; adds and removes option groups and options; draws the sharing card |
| `orders/orders-live-own-page.js` | The Live Screen's mark for an order page that is closed, and opening it again without leaving the screen |
| `own-channel/own-channel-intro.js` | The introduction of web orders ([../orders/own-channel.md](../orders/own-channel.md#the-introduction-was-410)): fetches the preview once, puts it into both frames and shows where its products come from. The page is complete without it |
| `orders-item-answer.js` | Lets the side window and the order-path page learn the platform's late answer to a removal, or that none came (WAS-399): it looks only while the order waits, shows nothing itself, and has the screen read its order again |
| `orders-window.js` | The side window of the Orders list and of Deliveries (`_OrderWindow`): opening and closing, the address and Back, focus, and its re-read after an action (`O.orderWindow`) |
| `orders-detail-page.js` | The order-path page: its re-read after a lifecycle action (`O.detailPage`, used by `orders-actions.js`), its history panel after a receipt change, and Back to the Orders list after its side window was reloaded, also while the page still loads |
| `orders-live-display-page.js` | Live Display bootstrap |

### Fetch and antiforgery

- Mutations use `fetch` with `RequestVerificationToken` from a hidden antiforgery input on the page.
- Live snapshot uses GET `/orders/live-data` with abort + timeout.
- Session expiry / login redirect is treated as a hard stop on Live Screen (`onStatus("session")`).

### Localization pattern

Pass strings from Razor into a config object (`messages: { … }`). JS never embeds Turkish/English UI sentences. Cultures and RTL are layout concerns (`html lang` / `dir`, `rtl.css` when Arabic).

### Modals and events

- Bootstrap modals for detail and notification settings. Confirmations use the one dialog of `wasla-confirm.js` (`WaslaConfirm.ask` closes on confirm, `WaslaConfirm.run` stays open while its action runs); do not call the browser's `confirm()` on tenant pages.
- Document-level **event delegation** for actions and Live view controls (DOM nodes are replaced on poll).
- Custom event `wasla:order-action-completed` coordinates detail refresh without duplicating lifecycle rules.

### Formatters and density

- Live Screen money uses `Intl.NumberFormat` with `currency: "TRY"` and `currencyDisplay: "narrowSymbol"` so visible amounts show `₺`. UI culture changes separators and placement, not the business currency. Do not print the literal code `TRY` or concatenate `₺` in those formatters. See [../orders/live-screen.md](../orders/live-screen.md).
- Server-rendered order amounts (Dashboard, the Orders list, order details, the Live Screen dialog) use `OrderUiHelper.FormatMoney`: the culture's number format with `OrderCurrency` (`Wasla.Application.Orders`, code `TRY`, symbol `₺`) as the currency (WAS-44). Never `ToString("C")`, which takes the currency from the culture (`$` in en-US, `₽` in ru-RU). The Focus panel keeps a plain number (`OrderUiHelper.FormatAmount`) in `data-money` elements for the browser formatter to replace. The two formatters agree on the symbol, separators and placement.
- Numbers have Latin digits in every UI culture, and in Arabic `,` for thousands and `.` for decimals: `1,080.00`, `8:23 م`, `12.5%` (owner's decision). On the server `SupportedCultures` builds the Arabic request culture with `LatinNumbers.For` (`Wasla.Application.Printing`), so use the request culture and never `CultureInfo.GetCultureInfo("ar-SA")`, which has the Arabic separators. In a script give `Intl` and `toLocaleString` the locale of `WaslaLocale.withLatinDigits(culture)` (`wasla-locale.js`, loaded by the pages whose scripts format numbers or times, before them), because a browser writes Arabic-Indic digits for `ar-SA`; where the browser's own language is meant, pass `numberingSystem: "latn"`. `wasla-locale.test.js` fails for a script that does neither. What a user types with Arabic digits is still read where it was before.
- Dates use the Gregorian calendar in every UI culture (WAS-130). `SupportedCultures` builds each request culture with `GregorianCulture.For`, so ar-SA keeps its language, month names and right-to-left layout but not its default Umm al-Qura calendar. Browser formatters pass `calendar: "gregory"` to `Intl.DateTimeFormat` instead of relying on the browser's default for the language. Machine-readable dates (date input values, filter query strings, `todayYmd`) are invariant `yyyy-MM-dd` through `OrdersReceivedAtQueryRange.FormatWebDate` and are parsed only by `TryParseWebDate`, never with the request culture.
- Operational screens favor compact Bootstrap controls and Wasla-owned classes; management screens use filter cards and dense tables.

### Responsive, RTL, accessibility

- Viewport meta on layouts; Live Screen has narrow Focus behavior.
- RTL: `dir="rtl"` + `wwwroot/css/rtl.css` (+ logical properties in foundation/theme where applied). The panel's shell (`_TenantLayout`, `_AdminLayout`) lays its body and `.app-wrapper` out left to right and turns the sidebar and the main area back; what stands in the body beside the shell (the shared confirm dialog, the toasts) takes the document's direction through one rule in `wasla-foundation.css` (WAS-406). The Live Screen's layout has no such shell, so a check there says nothing about the panel.
- Focus-visible styles on key controls; `aria-pressed` on view switch; live regions for connection/sound status.
- A label's `for` names the id the input actually renders (an explicit `id` overrides the one `asp-for` would give it).
- The collapsed tenant sidebar shows icons only: link and control text is visually hidden, never `display: none`, so it stays the accessible name; decorative icons are `aria-hidden` (WAS-132).
- The tenant sidebar is grouped (Operations; Store status and Menu and products, without a heading; Receipt printing; Setup and settings; who sees what is in [../product/roles-and-permissions.md](../product/roles-and-permissions.md#sidebar-navigation)). Each group heading names its list (`aria-labelledby`). "Setup and settings" is a disclosure button (`aria-expanded`, `aria-controls`), rendered open by the server when the current page is one of its links; `sidebar-toggle.js` opens and closes it and stores nothing. The current link carries `aria-current="page"`. The main list scrolls on short screens while the foot (Help, language, theme, user) stays fixed; opening the group, or a current link below the fold, scrolls only that list.
- A region rebuilt from polled markup is replaced only when its markup changed, and not while the user is selecting text in it or would lose the focused control; see the Print Bridge Devices page in [../integrations/print-bridge.md](../integrations/print-bridge.md#devices-page-presence-web-panel).
- `prefers-reduced-motion`: Live view transitions and several theme animations disable/simplify when reduce is set.

### Other open tabs follow a language change (WAS-405)

The language is one cookie per browser and address (`CultureCookie`, set by `/culture/set`), not a setting of the account. It is changed in the panel's sidebar and Account settings, in Central Admin's sidebar and on the public pages. The texts come from the server, so a tab follows by loading its own address again (`wwwroot/js/wasla-language.js`). There is no server message: the page that opens in the new language writes it to `localStorage` (`Wasla.language`), whose `storage` event reaches the other tabs of the same address and nothing else. Another computer, another browser and another restaurant's address keep their language.

**Which pages follow.** Every page of the panel (`_TenantLayout`), the Live Screen (`_OrdersDisplayLayout`), Central Admin (`_AdminLayout`), and the two sign-in pages and the forgotten-password page, through `_LanguageFollow`. Not: a page that answers a sent form, the Print Bridge setup (its element has `data-language-stays`), the reset-password, logout and error pages, signup, checkout, the registration status pages and the public site. Such a page shows the new language when it is next opened.

**When.** At once, also in a hidden tab, unless something would be lost. Then the page looks again every second:

- an open dialog, side window, menu or phone navigation, or a message that is still showing (`OPEN` in the script);
- a control the user changed that no longer shows what the page brought. `data-saves-itself` marks controls whose change is saved at once;
- a request that changes something is on its way (the script sees every `fetch` other than GET), a press is held, or either ended less than 3 seconds ago;
- the page is already leaving, for example because a sent form is being answered;
- the page's own reason, given with `WaslaLanguage.holdWhile`. `WaslaLanguage.beforeReload` runs right before the page goes.

**It asks first.** The page reads its own address and loads again only when the answer is a page in the new language. Without a connection it asks again every 30 seconds; an ended session, an error or an address that no longer opens leaves the page as it is.

**No loop.** A page acts only on another tab's change or when it is shown again, never because it was loaded.

The Live Screen has rules of its own: [../orders/live-screen.md](../orders/live-screen.md#following-a-language-change-was-405).

### Browser-local vs server settings

| Concern | Storage |
| --- | --- |
| Notification sound enabled, sound name, volume, browser notification flag, highlight prefs | Server (notification settings endpoints) |
| Confirm before Approve and Mark ready | Server (`/order-action-preference`, per employee and tenant) |
| Live view mode | `localStorage` (`Wasla.liveScreen.viewMode`) |
| UI language | Cookie (`.AspNetCore.Culture`); `localStorage` (`Wasla.language`) only tells the other tabs; see [above](#other-open-tabs-follow-a-language-change-was-405) |
| Tenant app light/dark choice | `localStorage` (`Wasla.tenant.theme`); see [Theme](#theme) |
| Central Admin light/dark choice | `localStorage` (`Wasla.theme`); see [Theme](#theme) |
| Orders debug badge | `localStorage` (`Wasla.ordersDebug`) |
| What is typed on the setup page of the own order channel and not saved yet | `sessionStorage` (`Wasla.setup.typed`); see [Own channel](../orders/own-channel.md#the-setup-page-was-410) |
| The basket in the setup page's preview | `sessionStorage` (`Wasla.preview.cart`, `Wasla.preview.example`) |
| The menu import's list under review, until it is added or cancelled | `sessionStorage` (`Wasla.menuImport`); see [Own channel](../orders/own-channel.md#filling-the-menu-was-425-was-426) |
| Report page filter, to restore it when the page is reopened without a query string | `sessionStorage` (`Wasla.reports.query`); the URL holds the filter itself |

### Theme

`wwwroot/js/theme-preference.js` is the only code that resolves, applies and stores the light/dark theme. Each layout loads it synchronously in `<head>`, before the stylesheets, and names its app on `<html data-wasla-theme-scope>`: `tenant` for `_TenantLayout` and `_OrdersDisplayLayout` (Live Screen), `admin` for `_AdminLayout`. It sets `data-bs-theme` on `<html>`, and on `<body>` as soon as the parser inserts it, so the first frame is painted in the resolved theme. `theme-mode.js` only drives the toggle buttons (`.wasla-theme-toggle`), and the theme choice in Account settings (`settings/account-settings-page.js`) only calls its `choose` and `followSystem`.

**Scope: browser, per app.** The choice is stored in the browser, not on the user or the tenant. That matches the architecture: the theme has no per-user row in CentralDb or TenantDb, the theme must be known before the first frame (a server or user setting would need a request or a database read on every page), operational devices such as a kitchen Live Screen are often shared by several users, and each tenant host is its own origin, so one tenant's choice never reaches another tenant's pages. Central Admin is served under `/admin` on the marketing, application and tenant hosts (not on unknown host names, WAS-66), so it can share an origin with the tenant app; the two apps use separate keys and never read or write each other's.

**Tenant app precedence:**

1. An explicit choice (`Wasla.tenant.theme` is `light` or `dark`), made with the toggle or in Account settings, applies on every tenant page, after reloads and in new browser sessions, until the user chooses again or clears site data.
2. "Match device" in Account settings (WAS-301) is stored too (`system`): the operating-system theme (`prefers-color-scheme`) applies then, and a later system change updates open pages. Picking light or dark ends it.
3. Without any stored choice the panel is light, whatever the operating system says (owner decision, 2026-12-20). Clearing site data returns to light.

Open pages of the app follow a choice made in another tab (the `storage` event), so an open Live Screen follows the panel. Any other stored value is ignored. The tenant app does not read the old shared `Wasla.theme` key. Its value is not a reliable tenant choice: the previous script wrote `light` there whenever nothing was stored yet, and the tenant app and Central Admin both wrote to it, so a stored value may have come from either app. A user who had chosen dark before this change gets the light default until they choose again.

**Central Admin** keeps its existing precedence under its existing key: its stored choice, otherwise light. It does not follow the system theme. Like the tenant app, it now follows a choice made in another Admin tab and no longer writes the key when a page loads, only when the toggle is used.

Themed without a layout: the not-found and not-saved pages (`Views/Error/StatusPage.cshtml`, WAS-118) load the theme script with the tenant scope and carry their own dark colours; see [design-system.md](design-system.md#not-found-and-not-saved-pages-was-118).

Not themed: every other page that does not use one of the three layouts above has no theme script and no dark styles, so it stays light. That includes the tenant sign-in, forgot-password and reset-password pages, the tenant logout page and its failure page (WAS-186), the Central Admin sign-in page, the error page, the public landing, tenant-not-found and tenant-address-required pages, and the signup and status layouts. How the tenant app and the Live Screen are painted in dark mode, and what stays light on purpose, is in [design-system.md](design-system.md#dark-mode-in-the-tenant-app).

---

## Future

- Continue modular vanilla JS; avoid a second parallel orders UI framework.
- The live channel (`wasla-realtime.js`, one connection per page) has two consumers: `orders-print-status.js` (the shared print action) and `orders-live-realtime.js` (Live Screen invalidation through the snapshot coordinator); see [../architecture/realtime.md](../architecture/realtime.md). A further consumer should subscribe to it and read its state from the server, not render from the notification. Live Screen polling remains as the safety net.

---

## Source map

| Concern | Location |
| --- | --- |
| Tenant shell | `Areas/Tenant/Views/Shared/_TenantLayout.cshtml` |
| Live layout | `Areas/Tenant/Views/Shared/_OrdersDisplayLayout.cshtml` |
| Orders JS | `wwwroot/js/orders/*.js` |
| RTL | `wwwroot/css/rtl.css` |
| Public marketing header, footer and menus | `Views/Shared/_PublicLayout.cshtml`, `wwwroot/js/wasla-marketing.js`; see [design-system.md](design-system.md#public-marketing-site) |
| Pinned Bootstrap and Bootstrap Icons copies (marketing pages) | `wwwroot/lib/bootstrap-5.3.3/`, `wwwroot/lib/bootstrap-icons-1.11.3/`; see [Bootstrap files: CDN and pinned copies](#bootstrap-files-cdn-and-pinned-copies) |
| Signup page (steps over the registration draft API) | `Views/Signup/Index.cshtml`, `Views/Shared/_Signup*.cshtml`, `wwwroot/js/signup/*.js` (`signup-flow.js` drives the steps, `signup-api.js` calls the API, `signup-draft.js` reads the draft, `signup-phone-step.js` the phone step); see [design-system.md](design-system.md#signup-page) and [../architecture/signup-registration.md](../architecture/signup-registration.md) |
| Report page | `Areas/Tenant/Views/Reports/*`, `wwwroot/js/reports/reports-page.js`, `wwwroot/css/wasla-reports.css`; see [design-system.md](design-system.md#report-page) |
| Localization | `Wasla.Web/Resources/SharedResource*.resx` |
| Tabs that follow a language change | `wwwroot/js/wasla-language.js`, `Views/Shared/_LanguageFollow.cshtml`, `wwwroot/js/orders/orders-live-language.js` |
