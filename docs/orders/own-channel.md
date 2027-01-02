# The restaurant's own order channel

**Owns:** the right to the own order channel, how a restaurant opens it and asks for its page to be published (WAS-410), its settings (WAS-412), the sales catalog of its order page (WAS-415), the two imports that fill it (WAS-425, WAS-426), the customer's pages with the order submission (WAS-416, WAS-418, WAS-419, WAS-421), and the products' photos (WAS-427).

**Does not own:** what happens to an order of the channel once it is placed ([lifecycle.md](lifecycle.md#orders-without-a-provider-was-411)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices of Wasla's packages ([../architecture/billing.md](../architecture/billing.md)), the menus on the platforms ([../integrations/platform-store-management.md](../integrations/platform-store-management.md)).

Customers order on the restaurant's own page, at [an address of its own](#the-address) or at `/order` on its tenant host, and pay the restaurant on receipt. Three things decide whether that page takes orders, and each has its own owner:

| What | Who decides | Where |
| --- | --- | --- |
| **Released** | Wasla, for every restaurant together | Two [settings](#settings-of-the-deployment) |
| **The right** | The restaurant's Owner opens it, at signup or in the panel; a Central Admin can end it and give it | `Tenants.HasOwnChannel` in CentralDb |
| **Published** | The Wasla team approves the first time, afterwards the restaurant's Owner or Manager | `OwnChannelRequests` in CentralDb, `OwnChannelSettings.IsPublished` in the tenant's database |

## The right

An add-on of 599 TL a month, VAT included, separate from the plans. The amount is in one place, `OwnChannelPrice.Monthly`; every page and email formats it from there, and no translated text holds it. Having the right costs nothing: [the charge](#the-charge) starts after the page is published, and Wasla charges nothing automatically.

[A domain of the restaurant's own](#a-domain-of-the-restaurants-own-was-424) costs 399 TL a month more, VAT included, in `OwnChannelPrice.DomainMonthly`; today it can be requested, and the team sets it up by hand. When the domain ends, the standard address keeps working while the channel's own add-on is active. A custom design, 2,000 TL once with VAT (WAS-423), is decided but not built, and comes after the pilot.

- **The Owner opens it at once** (`IOwnChannelRightService.OpenAsync`), with one press on [the introduction](#the-introduction-was-410) or with "yes" at signup ([signup-registration.md](../architecture/signup-registration.md#web-orders-question)), where the tenant gets it in the transaction that creates it. No request, no waiting and no email. What opens is the setup: the menu, the settings and the private preview. Customers still reach nothing.
- **The team can end it and give it again** on the business's page (`SetAsync`, `_OwnChannelRight.cshtml`, `POST /admin/restaurants/{id}/own-channel`, `OwnChannelRightsController`). Ending it asks first. After that the restaurant cannot open it again by itself: the introduction's address says so in plain words, with Wasla's support address. Only a business on Wasla Orders can have the right; ending it always works.
- **Every change is recorded** in `OwnChannelRightChanges`, in the same transaction: given or ended, when, and by whom (`AdminUserId` for the team, `UserId` for the Owner, neither for signup). Setting what is already set writes nothing, so a repeated provisioning or two presses at once are one record.
- **When it counts.** `IOwnChannelGate` reads CentralDb on every call and caches nothing, so a change counts from the next request. It is open only for an active tenant assigned to Wasla Orders that has the right.
- **Without it** every panel address of the order page answers 404 (`[OwnChannelRequired]`). The Owner then has the introduction while the channel is released; for everyone else no panel page names the channel. The sidebar asks the gate for an Owner or a Manager, one CentralDb read per page (`IOwnChannelGate.GetAccessAsync`: none, offered, open or ended); when that read fails, the link is hidden and the page still opens.
- **Ending it stops new orders only,** and closes the requests that wait. Open orders are finished as usual. The settings, the catalog and `IsPublished` stay, so a page that was published when the right ended is **published again at once** when the right is given again.

### Publishing for the first time (WAS-410)

The restaurant asks, the Wasla team approves. `IOwnChannelPublishingService` is the restaurant's side, `ICentralAdminOwnChannelRequestService` the team's.

1. **"Yayına al" on [the setup page](#the-setup-page-was-410).** It is refused while [something is missing](#the-order-pages-settings). Otherwise it stores an open `OwnChannelRequests` row and tells the team by email. The first time only the Owner can ask, because a charge follows; a Manager reads that sentence in the button's place. In the button's place then stands that the request has arrived, for every Owner and after a reload. The menu and the settings stay editable; when something is taken away again meanwhile, the page says what is missing now.
2. **The payment step** (`IOwnChannelPaymentStep`) stands between the press and the row. Until a payment provider is connected it lets every request pass and stores `NotCollected`. No form asks for a card, and no sentence or record says that money was received. With a provider, this step takes the payment and replaces the team's approval.
3. **The team** sees the count "Web orders" in the Admin menu, the list `/admin/own-channel-requests`, which says what each business asks for, and the request's own page. **Approving** checks the same conditions again. If something is missing now, the page says what, and nothing is published. Otherwise the page is published and the Owner who asked gets an email, or every active Owner when that person is no Owner any more. **Declining** needs a reason of at most 500 characters. The restaurant reads it in its panel and can ask again. As for store change requests, a decline sends no email.
4. **Afterwards** the Owner and the Manager close and open the page themselves, without a request.

A filtered unique index allows one open request per tenant and kind, so two presses at once are one request with one email. An approval and a decline at the same moment are one answer: each updates the row only while it is open. Requests of an inactive business, of one on Wasla POS or of one without the right do not wait for the team and are not counted. `OwnChannelRequestKind` says what is asked for: publishing, or [a domain](#a-domain-of-the-restaurants-own-was-424). Both are stored and told to the team in one place, `OwnChannelRequests`.

**Emails are best effort,** sent after the commit ([../operations/email.md](../operations/email.md)). A failed one changes nothing; Central Admin and the panel show the stored state.

### The charge

Free from the first publishing until the business's next monthly payment; that payment is the first one that holds the price. There are no part-month amounts (owner, 2027-01-02). The day of the first publishing is the approval's `DecidedAtUtc`, and stopping the page or publishing it again does not move it. A business that pays its plan once a year has no monthly payment to add the price to: its page is free for the first month and then charged monthly, apart from the plan.

`OwnChannelCharge.StartsAt` calculates the day. Central Admin shows it on the business's page, or that the payment day is not known. The restaurant reads the rule without a date, in the words for its plan (monthly or yearly): under the introduction's button, beside "Yayına al" and in the email once the page is public. Nothing collects the amount.

### A domain of the restaurant's own (WAS-424)

One row under the page's address on [the setup page](#the-setup-page-was-410), from the moment the page is ready: "Kendi alan adınız olsun". It is a request and nothing more. Wasla buys no domain, connects none and takes no payment here; the team speaks with the restaurant and does the rest by hand.

- **Choosing a name.** The Owner types a name and presses "Bak". The answer is "müsait görünüyor", "alınmış" or that Wasla could not look, and never a promise: a name can be reserved, or taken a moment later. "Talep aç" stands under every answer but "alınmış". With "Alan adım zaten var" the Owner writes a domain the restaurant has, and nothing is looked up.
- **Only a domain name is accepted** (`OwnDomainName`): letters, digits and hyphens with an ending. A copied address loses its scheme, `www.` and path. Turkish letters are stored as the registries write them (`xn--…`) and shown as they are read. The address is never opened.
- **The request** is an `OwnChannelRequests` row of the kind `Domain` with the name and whether the restaurant says it owns it (`IOwnChannelDomainService`). It goes the way of [the first publishing](#publishing-for-the-first-time-was-410): one open request, the same list, the same email to the team. It waits apart from a request to publish.
- **The team** presses "Görüşüldü olarak kapat" once it spoke with the restaurant, which only takes the request off the list: no charge starts and no email is sent. The row then says that the two spoke. Declining needs a reason; the row shows it, and the Owner can ask again.
- **Who sees it:** the Owner, because the domain costs more every month. A Manager sees the row once there is a request.

**Looking a name up** (`IDomainNameLookup`, `DomainNameLookup`) asks the public registry of the ending, from the server:

| Ending | How | Address |
| --- | --- | --- |
| `.com`, `.net` | RDAP | `rdap.verisign.com` |
| `.org` | RDAP | `rdap.publicinterestregistry.org` |
| `.tr` and the open second levels such as `.com.tr` | WHOIS, port 43, only with [its switch](#settings-of-the-deployment) | `whois.trabis.gov.tr` |
| Any other, and a name below a domain | not asked | – |

The RDAP addresses are those of IANA's list (`data.iana.org/rdap/dns.json`, read on 2027-01-02), which has no service for `.tr`. They are fixed in the code, redirects are not followed, and nothing but the name goes along. An answer counts only in RDAP's own format, so a service that moved does not make every name look free. The Owner waits at most 4 seconds. An answer is kept for 10 minutes, and a restaurant has 20 questions in 10 minutes, counted per process; past that, and without an answer, Wasla says that it could not look.

The registries' terms (Verisign, Public Interest Registry) allow questions for information and forbid automated mass questions. The published rules of the `.tr` registry say nothing for or against questions sent by a program, so it is not asked until the owner decides.

### The introduction (WAS-410)

`/own-channel/introduction` (`OwnChannelIntroductionController`), where "Web Sipariş" in the sidebar leads the Owner of a business without the right: what it is, what it costs, the button that opens it, and a preview of the order page with the business's own products. With the right the address leads to `/own-channel`.

**The preview.** The page opens at once and fetches the preview afterwards (`/own-channel/introduction/preview`, `own-channel/own-channel-intro.js`). It is the order page's own stylesheet and product row in two frames, with the restaurant's name and logo and the first of these that has something (`IOwnChannelPreviewReader`):

| Source | What | When not |
| --- | --- | --- |
| Trendyol Go menu | The first sections that are on sale, with names, descriptions and prices, through the menu screen's own read (`IPlatformMenuQuery`, its cache and its limits) | No active connection, a failure, or no answer within 6 seconds |
| Past orders | The products sold most in the last 90 days, with their last price, as "En çok satanlar"; cancelled and failed orders do not count | No orders |
| Example | A small invented menu in the page's language | – |

A source that fails is passed over without a message. The page says under the button where the products come from. Nothing of it is stored, nobody but the Owner sees it, and no photo of a platform is used. The example has no photos: the origin and licence of the drawing's photos could not be established, and this repository is public.

## The setup page (WAS-410)

Web orders (`/own-channel`) is one page for the Owner and the Manager: the setup on one side, the restaurant's own order page on the other (owner's drawing, 2027-01-02). The order is menu, delivery and payment, phone, hours, and then "Yayına al". A finished step is one line with what was set and "Değiştir".

- **Every state has an address.** `?step=menu|delivery|phone|hours` opens a step, `&product={id}` a product, `&add={category}` a new one, `&category={id}` a category and `&category=new` a new one. `?domain=new|own` opens the row for [a domain](#a-domain-of-the-restaurants-own-was-424). Without a step the page opens the first one that is not finished. `OwnChannelSetupPage` decides what is shown and `OwnChannelSetupUrls` writes the addresses, so every press is a link or a form, and the page works without a script.
- **The script** (`own-channel/setup.js`) asks for the same addresses and puts only the left side in its place, so the preview stays where it is.
- **What is typed is not lost.** What is not saved yet stays in this tab (`sessionStorage`, `Wasla.setup.typed`) over a reload, a change of language and a look at another step, for the person who typed it. Of a step only the changed fields stay, so what a colleague saved meanwhile is not put back; a product stays whole and is saved only on [its version](#the-catalog). A refused form comes back with everything that was typed. An open product or category with changes is saved when something else of the page is pressed; a refusal keeps the page where it is, with the focus on the field.
- **On a phone** the order page is the second tab, "Sayfanız".

| State (`OwnChannelSetupState`) | When | What stands under the steps |
| --- | --- | --- |
| Setup, Ready | It was never published and no request waits | The button, or what is still missing |
| Waiting | The request waits for the team | That it arrived |
| Published, PublishedIncomplete | Published; the second when something was taken away later and customers cannot order | The address with "Kopyala", the sharing card, "Sipariş almayı durdur" |
| Stopped | It was published before | "Yeniden aç" |

**The sharing card** (`own-channel/share-card.js`) is one plate with the restaurant's name and the address, in the size of an Instagram story. The browser draws it from the pictures the panel shows anyway: nothing is stored and nothing is sent. Its place is there before it is drawn (`is-drawing`), so the steps under it do not move. "Paylaş" opens the device's own sharing where it takes a picture; "İndir" saves it. The QR code has no place on the page any more; its PNG stays at `/own-channel/qr`.

**A stopped page is not forgotten.** The Panel has a line in its waiting work and the Live Screen a mark in its header. Who may open the page again has the button there; everybody else reads only that it is closed. The Panel asks once when it opens (`OwnChannelStoppedReader`). The Live Screen's state comes with the read of the automation settings that every snapshot makes anyway; only for a business whose page is off it asks further, whether it was public once and the business has the right. A state that cannot be read is logged and nothing is said.

## The order page's settings

Delivery and payment, phone and hours on [the setup page](#the-setup-page-was-410), each saved on its own (`POST /own-channel/steps/{step}`, `OwnChannelController`). `IOwnChannelSettingsService` reads, checks and stores; the page only shows its answer.

- **What is set:** pickup, delivery by the restaurant's own courier or both; the [ways to pay on receipt](#payment-on-receipt-was-410); the phone number customers can call; the pickup address; the delivery fee, the minimum amount for delivery and the neighbourhoods, one per line; the opening hours, one pair for every day or per weekday. A closing time earlier than the opening time is on the next day, and the same time means open all day.
- **A step stores its own fields only** and is refused only for its own, so the page can be filled in any order.
- **"Every day the same"** and the single days are two sets of fields. What was typed for the days stays while the box is ticked and comes back when the tick is removed.
- **Publishing** is refused while something is missing, and [the first time](#publishing-for-the-first-time-was-410) the Wasla team approves it. Each missing thing has its own sentence (`OwnChannel.Problem.{OwnChannelProblem}`), under the steps and at its field. `NotReleased` is one of them, so a restaurant can prepare everything before the release.
- **A published page stays complete.** A change that would leave one of the settings missing is refused as a whole. The release and the menu do not refuse it: when one of them goes, the page says that it is published and cannot take orders, and why. Stopping always works, at once, and asks first.
- **Delivery's fields** are shown and read only while delivery is offered. Without it they keep their stored values.
- **The address** ([below](#the-address)) is never taken from the request's `Host` header. The sharing card and the QR code's PNG hold the same address.

### The address

| Deployment | The page is at | `/order` on the tenant host |
| --- | --- | --- |
| `OrderPageBaseDomain` is set (WAS-429) | `{slug}.wasla.tr`, at the root; an order's status at `/status` | leads there, and `/order/status` too; the key after `#` goes along |
| It is not set (the default) | `{slug}.app.wasla.tr/order` | is the page |

- **One place builds it:** `OwnChannelOrderPage` (`TenantOnboardingOptions.OrderPageOf`). The setup page, the QR code, the introduction, the email after the first publishing and the redirect take it from there, and `StorefrontUrls` makes the links on the page itself. The restaurant's own domain (WAS-424) would be one more host of the same role and belongs in the same place.
- **Only the order page is on the short address,** with its status pages, photos and logo. The panel stays at `{slug}.app.wasla.tr`. The host rule, and what an unknown name gets, are in [tenancy.md](../architecture/tenancy.md#host-and-path-policy).
- **Nothing is shared between the two hosts in the browser.** Every cookie is for its own host, so no session of the panel reaches the order page. The basket and the last order a customer's browser kept at the old address stay there when the address moves.
- **A page that was open while the address moved** still sends its order and follows it at the old address; only opening the two pages leads away. The limits count both addresses as one restaurant.
- **A reserved name** (`mail`, `odeme`, …) never becomes an order page's address. A restaurant that already has such a name keeps its panel and the page at `/order` ([reserved root names](../architecture/tenancy.md#host-contract-was-66)).
- The operator's steps (DNS, certificate, Nginx) are in the [runbook](../operations/linux-vds-runbook.md#order-page-site).

### Payment on receipt (WAS-410)

Customers never pay on the page. The restaurant chooses the ways it takes when the order is handed over, and one is enough for publishing: cash, a bank card, and the meal card brands it ticks.

- **Meal cards.** `OwnChannelMealCards.Brands` is the list: the brands whose logo the app has ([design-system.md](../frontend/design-system.md)). `OwnChannelSettings.MealCards` keeps the ticked ones as their numbers. Without a ticked one the page does not offer a meal card. With some, the customer sees only those and must choose one; the server refuses any other. The order is stored as a platform's is: `PaymentMethod.MealCard` with `MealCardBrand`, and no `MealCardForm`, because nobody asked for card or code. So the screens show the logo and the receipt says "Kapıda Multinet".
- **Change for cash.** With cash the page asks "Kaç TL ile ödeyeceksiniz?". An empty field is fine and then nothing is said anywhere. An amount below the total, or text that is no amount, is refused at the field. `Order.CashGiven` keeps the amount.
- **The change is never stored.** `CashHandover` works it out from the order's total each time it is read, on the server, so it follows when the total changes. If the total becomes more than the amount, or is not known, or the order is no longer cash to be collected, nothing is said. Thirty days after the order ended the amount is removed [with the customer's data](lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369).
- **Where it stands:** under the payment in the order's details, the side window, the Live Screen's Focus panel and the courier assignment page (`_OrderPayment`), on the customer's status page, and in the receipt's payment text ([print-bridge.md](../integrations/print-bridge.md)).
- **A pickup order** has no door: there the words are "Nakit" and "Multinet", as for every platform (WAS-394).

Migration: `AddOwnChannelMealCardsAndCash` (TenantDb), two new columns. Existing settings take no meal card.

### The preview beside the setup (WAS-410)

`/own-channel/preview` (`OwnChannelPreviewController`) is the customers' own view with the restaurant's logo, name, menu, photos and hours, before it is published and half filled as well. It stands in a frame beside the setup (`own-channel/setup-preview.js`, `storefront/storefront-preview.js`); "Büyük aç" shows it large.

- **Who sees it.** The Owner and the Manager of that restaurant, with the right. For everybody else the page stays what `/order` answers. The photos come through the panel's own address (`/own-channel/menu/products/{id}/photo`), so the public one stays closed.
- **It follows the typing.** The open form is posted to the same address and comes back as the page with what is typed (`OwnChannelPreviewPage`). Nothing of it is stored. A new photo is not sent: the browser puts it into the answer. The next page is loaded behind the shown one and takes its place when it is ready, with the basket and the place on the page.
- **It goes to the end.** Basket, delivery, payment and "Siparişi gönder" work as for a customer, also outside the opening hours. Then comes the status page a customer would see (`POST /own-channel/preview/order`), written from what the page itself sent. No order is stored, no number is used, and the basket is one of this tab only.
- **A stopped page** is shown closed, as its customers see it.

## The catalog

The first step of [the setup page](#the-setup-page-was-410); what it stores goes through `OwnChannelMenuController` (`/own-channel/menu/…`), for the Owner and the Manager. It is the menu of the own order page only. Nothing done here changes a menu on a platform, and no change goes from one menu to the other by itself. A restaurant can [copy its Trendyol Go menu](#filling-the-menu-was-425-was-426) here once, as a start.

- **Categories** hold the products. A new one asks for its name and then opens its first product. A name that exists already is refused, whatever its case, spacing or Turkish i (`CatalogProblem.NameTaken`); the name is read before the insert, so two people adding the same one at the same moment can both pass. Only an empty category can be removed. Categories and products have an order that the customer sees and that the up and down buttons in their forms change. A deleted product is gone for good; orders that were placed keep their own copy.
- **Sold out** is one press in the list, for a short time; the customer still sees the product. **Out of the menu** (`IsHidden`, "Çıkar" and "Ekle") is one press as well: the customer does not see it, and it stays in the list as "Menüde yok". Deleting a product for good stands in its form.
- **A product** has a name, a description, a category, a price and up to 20 option groups with up to 50 options each (`OwnChannelLimits`). A group says how many options the customer chooses at least and at most.
- **Amounts** are typed with a comma or a point, whatever the panel's language is, with at most two decimals (`OwnChannelAmount`). `1.250` is refused, because it can mean two amounts.
- **Two people editing one product** never overwrite each other. The form carries the product's version; a save on an older one is refused (`ChangedMeanwhile`). What was typed stays on the screen with a link that opens the current version in a new tab. Sold out and the order are no edits and change no version.
- **Options keep their ids** through an edit, so an open cart that holds them stays valid.
- **The list** shows each product with its photo, price, description and the names of its option groups. Pressing its name or "Düzenle" opens it in its place. While the page is published each row has "Tükendi yap" or "Satışa aç" instead of "Çıkar". A product without a photo has a quiet place.
- **"Must the customer choose?"** (`Shared/_ChoiceRule.cshtml`, `own-channel/choice-rule.js`) is the question over a group's two numbers. "Yes, exactly one" writes 1 and 1, "optional" writes a minimum of 0; the exact numbers open under it. Only the numbers are posted, so the answers are no second rule.
- **The form** has the photo, the name, the price, the description and the category; the options are a closed part of it. An option group in which nothing was typed is left out and not refused.
- **The product form** posts its groups and options under keys of their own (`Groups.Index`), so nothing is numbered again when one is removed. At the limits that is more than 4,000 fields, above ASP.NET Core's default, so the two save actions have a limit of their own.

### Filling the menu (WAS-425, WAS-426)

A restaurant fills its menu in one of three ways and chooses itself: copy it from Trendyol Go, upload an Excel file, or type it in. The Wasla team enters no menus. An empty menu starts with the three ways (`_MenuStep.cshtml`); under a menu with products the two imports are quiet links. Where copying is not possible the page starts with the field for the first category, and Excel is a quiet link under it.

Both imports make the same list (`MenuImportList`), and the setup page shows it in the menu step (`OwnChannelMenuImportController`, `/own-channel/menu/import`, `_Review.cshtml`) with the preview beside it, for the Owner and the Manager. `IMenuImportService` reads, checks and stores.

- **The list stands alone with the steps.** The address, the sharing card and the buttons that publish or stop the page come back when the list is over: each of them would put another page in the list's place.
- **Nothing is stored before the restaurant approves.** The list travels with the page as it was read, sealed for its tenant and the person who read it (`MenuImportToken`, ASP.NET Core Data Protection), so there is no table and nothing to clean up.
- **A reload, a tab the phone threw away, a change of language, Back and Forward keep the work** (`own-channel/menu-import-kept.js`). When the review page is hidden or left, its fields (the sealed list, names, prices, what is left out, the answers, the percentage) are written to this tab's `sessionStorage` (`Wasla.menuImport`). The page's address becomes `GET /own-channel/menu/import/review`, which opens a small page that posts them back; the review takes that page's place, in the panel's current language.
  - Forgotten when the list was added or can no longer be opened (`data-import-over` on the setup page), when the restaurant leaves with "Cancel", when a new list is read, and when the tab closes. Another link of the panel keeps it, so Back brings it back.
  - What is missing, was changed, or belongs to somebody else who used the browser leads to the menu with one sentence. After three attempts that did not bring the page, the list is given up.
  - If the browser stores nothing or the list does not fit, the page works without it: a reload then starts again. Measured on 2027-01-01: 500 products from Trendyol Go take about 39,000 characters; 1,000 products and 5,000 options from a file, every option with an open question, about 280,000. That was invented, repetitive text; real text packs less well. Safari has room for about 2,500,000.
- **An approval stores everything or nothing:** one transaction. One problem in a selected product keeps the whole list out.
- **A list is stored once.** The ids of its products come from the list's id and their places in it, so the primary key refuses a second approval, also one from another tab at the same moment. Approvals of one restaurant run one after the other (`TenantApplicationLock`).
- **An existing product never changes.** A product whose name is already in the menu, or earlier in the list, starts left out with a note; taking it in adds a second product of that name. Case, spacing and the Turkish i letters make no difference (`MenuImportNames`). A category whose name exists takes the products in.
- **What is missing is a question, and the rest reads like a menu.** The page asks above the list only for what an approval needs (`MenuImportQuestion`): a missing price, a category, how a customer chooses from a group. Each question holds the field of its answer, for a file with its row; an answered one is ticked, and after the last one the block is a single line. The list has no fields until a product is pressed, and a product that is left out stays in it, greyed.
- **Nothing is invented and nothing is left out silently** (`MenuImportRules`, by `OwnChannelLimits`). How a customer chooses is asked in words: "one" is at least 1 and at most 1, "optional" is at least 0 and at most every option; other numbers can be typed. A maximum above the number of options is lowered to that number, and the opened product says so.
- **A category or a product can be added to the list** before the approval (`MenuImportAdditions`). A product added there has a name and a price; its category, options and photo follow in the menu. An empty one is a question like any other, and a category without a product is not stored.
- **All prices by a percentage,** extra prices included. Every change starts from the price that was read, so the same change twice is one change and 0 brings the first prices back.
- **Limits** (`MenuImportLimits`): 1,000 products and 5,000 options in a list, 30,000 options stored by one approval. What the menu itself holds stays at `OwnChannelLimits`.

**From Trendyol Go.** The list comes from the menu screen's own read (`IPlatformMenuQuery`, with its cache and its limit on refreshes); there is no other provider request and no write. The way is offered only while [its setting](#settings-of-the-deployment) is on and the restaurant has an active Trendyol Go connection; otherwise its address answers 404. It is a one-time copy. A product that is off sale there, or whose section is, comes as sold out. Option groups and options that are off sale start left out, because the own channel has no sold-out option: one sentence above the list names them and takes them in, and the products' lines do not show them. Products that are in no section and only an option of others start left out as well, in a closed part of the list. Photos and ingredient lists are not copied.

**From Excel.** The template (`MenuWorkbookTemplate`) comes in the panel's language with two sheets to fill, products and options, joined by the product's name, and a third one with an example and the rules that is never read. The reader finds sheets and columns by their headings, in any of the four languages. Number and text cells follow `OwnChannelAmount`; a price that Excel turned into a date is a problem, not its day number. An empty extra price is 0, and empty numbers of choices are 0 and 1, as the template says. The file is untrusted (`MenuWorkbookFile`): at most 5 MB, at most 20 MB unpacked, counted while unpacking; only `.xlsx`, without macros or a password; no formula is calculated, no link is followed, and its XML is read forward without a document type.

## The customer's pages (WAS-416, WAS-418, WAS-419, WAS-420)

`/order` and `/order/status` on the tenant host, which are `/` and `/status` on [the short address](#the-address), are
anonymous. They have their own layout (`Views/Shared/_StorefrontLayout.cshtml`), stylesheet and scripts, load nothing from a CDN and work in the four
languages. Everything is decided by `IOwnChannelStorefront`; the page's scripts only show it. Their look is in
[../frontend/design-system.md](../frontend/design-system.md#order-page-of-the-own-channel-was-416).

**When an order is taken.** All of these must hold at that moment, read again for every order: the release settings, the
right, the published page and the opening hours (Turkey time). An order that was placed needs none of them any more: the
restaurant finishes it and the customer follows it.

**What is checked on the server.** The fulfillment and [payment](#payment-on-receipt-was-410) the restaurant offers, the name, a Turkish mobile number,
and for a delivery a neighbourhood from the restaurant's list, the address and the least amount. Prices come from the
catalog: the browser sends only products, options and quantities, and the total the customer saw. A different total, a
product that is gone, hidden or sold out, or a broken option rule stores nothing (`MenuChanged`); the page loads the menu
again and keeps what was typed.

**One order for one submission.** The cart has a key from its first product on. It becomes the order's `ExternalOrderId`,
so the existing unique indexes allow one order for it, also for simultaneous requests. An attempt without a clear answer
(no connection, a server error) locks the cart; it can only be sent again, with the same key. Then only the order
service's own 409 unlocks it, because that looked for the stored order first; a 429 or an expired page does not.

**How the order is stored.** Through the insert every platform order uses (`OrderIngestion.TryInsertNewOrderAsync`), with
the restaurant's next order number, `New`, payment pending, and one notification after the commit. Automatic approval does
not apply. The line prices contain the options; `DeliveryFee` is separate and part of the total.

**The status page.** The key after `#` in its address is the order id with a signature over the restaurant and the order
(`OwnChannelOrderKeys`, derived from `ENCRYPTION_MASTER_KEY`; nothing is stored). The browser does not send that part of an
address, and the script sends it in the header `X-Order-Key`, so it is in no log and no referrer. Never log it. The page
shows the steps, the lines, the total and the restaurant's phone number, never the customer's name, phone number or
address, and works for three days. It reads every 5 seconds while the order waits, then every 15, and stops at the end.

**Limits (WAS-421).** Per restaurant and client network: 10 submissions in ten minutes, refused ones
included, and 600 reads a minute (`RateLimitPolicies`). Waiting for an answer at the same time: 2 orders of one phone number and 60 of one restaurant (`OwnChannelLimits`). These
counts are read before the insert, so simultaneous orders can pass them by a few. Phone numbers are not verified and
cannot be blocked yet, so the limit per network is what keeps one sender with invented numbers from taking all 60 places.
Someone with many networks still can; the restaurant then stops the page.

**Customer data.** The order's customer fields are the same columns as for a platform order, so the
[30-day removal](lifecycle.md) covers them when it is switched on. The browser keeps the cart and the key of the last
order, never the name, phone number or address; only while the page loads the menu again are the typed fields in the tab's
session storage. The customer privacy notice must name these entries: `Wasla.order.cart` and `Wasla.order.last` in local
storage, and `Wasla.order.draft` in session storage with the name, phone number and address.

## Product photos (WAS-427)

A product may have one photo. The restaurant adds it in the product form; the customer sees it in the menu, in the product
window and, for an order, on the status page. A product without one is a plain row.

**In the product form** (`_ProductPhoto.cshtml`, `own-channel/product-photo.js`). The Owner or the Manager chooses an
ordinary phone photo (JPG, PNG or WebP, up to 30 MB) and moves and zooms it inside the circle by touch, mouse or keyboard.
The photo always covers the square around the circle. It is stored by the product's own Save, so leaving the page changes
nothing, and a form that is refused for another reason keeps the chosen photo.
The product is stored before its photo. When the database then does not take the photo, the page says that the product is
stored and its photo is not, and leads to the product's form, so that a new product is not stored twice.

**The file itself never leaves the browser.** The script draws three pictures from it and sends them as JPEG in Base64:

| Picture | Size | For |
| --- | --- | --- |
| Small | 512 × 512, at most 150 KB | The menu row and the status page |
| Large | 1024 × 1024, at most 500 KB | The product window |
| Source | The whole photo, longer side at most 1600, shorter side at least 500, at most 1 MB | The panel only: choosing another part of it later |

**The server trusts none of it** (`ProductPhotoRules`, `ProductPhotoImage`). It checks the bytes, the sizes and the place of
the square itself, and refuses anything else with a sentence of its own (`OwnChannel.Photo.Problem.{ProductPhotoProblem}`).
It writes each JPEG again from the segments a decoder needs. Exif with the place and time a phone writes, XMP, comments,
colour profiles and whatever follows the picture are left out, whoever sent them. It does not decode the pixels: no image
library was added for this, so a file with damaged picture data can be stored and shows as a broken picture.

**Where it is stored.** `CatalogProductPhotos` in the tenant's database, one row with the product's id, apart from the
catalog so that reading the menu never reads a picture. It goes with its product. A photo takes about half a megabyte; all
photos of a restaurant may take 400 MB, because its database may hold 10 GB (SQL Server Express), orders included.
Every full backup of that database holds the photos as well, and JPEG hardly gets smaller by compression.

**Who gets it.** `/order/photos/{product}` answers only while the page is published, released and the restaurant has the
right, only for a product that is not hidden, and never with the whole photo. Anything else is the same 404. The panel reads
its own address, `/own-channel/menu/products/{id}/photo`, with the panel's roles. The version in the address is a hash of the
pictures: the current one is cached for a year, any other is asked for again. Photos have a limit of their own, 3,000 a
minute per restaurant and client network, so that a long menu does not use up the reads of the page.

**On the status page.** An order's line keeps the id of its product (`OrderItems.CatalogProductId`, no foreign key), and the
page shows the photo that product has at that moment, each product once and at most four. A product that was hidden or
removed, a page that was stopped, and an order from before this column show none. The order's words and prices stay its own
copy.

## Settings of the deployment

| Key | Value |
| --- | --- |
| `Wasla:OwnChannel:Enabled` | `true` releases the channel. Missing or `false`: no page can be published or approved and none takes an order, also one that was published before; the introduction answers 404, and signup neither asks nor takes a "yes" |
| `Wasla:OwnChannel:CustomerPrivacyNoticeUrl` | The approved privacy notice customers see before they order, an absolute `http` or `https` address. Without it the channel counts as not released |
| `Wasla:OwnChannel:DomainLookup:TrEnabled` | `true` asks the `.tr` registry whether [a domain name](#a-domain-of-the-restaurants-own-was-424) is taken. Missing or `false`: a `.tr` name can be requested, unchecked. Keep it off until the owner decides; the registry's rules neither allow nor forbid it. The server needs a way out to `whois.trabis.gov.tr`, port 43 |
| `Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled` | `true` lets every restaurant with an active Trendyol Go connection copy its menu from there. Missing or `false`: the way is not offered. Keep it off until the owner says that Trendyol Go allows its menu data on another sales page |

None of them holds a secret. The right, the settings and the catalog can be prepared while the channel is not released.

**Rolling Web back** to a release without the channel: set `Wasla:OwnChannel:Enabled` to `false` and finish the open own-channel orders first. The older Live Screen does not know the channel and stops updating for a restaurant as long as its screen would show such an order, also one that was just delivered. Without such orders a rollback needs nothing. To a release with the channel but without the request for an own domain, close the open domain requests first: that release would take one for a request to publish.
