# The restaurant's own order channel

**Owns:** the right to the own order channel, how a restaurant asks for it (WAS-410), its settings and publishing (WAS-412), the sales catalog of its order page (WAS-415), the two imports that fill it (WAS-425, WAS-426), the customer's pages with the order submission (WAS-416, WAS-418, WAS-419, WAS-421), and the products' photos (WAS-427).

**Does not own:** what happens to an order of the channel once it is placed ([lifecycle.md](lifecycle.md#orders-without-a-provider-was-411)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices of Wasla's packages ([../architecture/billing.md](../architecture/billing.md)), the menus on the platforms ([../integrations/platform-store-management.md](../integrations/platform-store-management.md)).

Customers order on the restaurant's own page, `/order` on its tenant host, and pay the restaurant on receipt. Three things decide whether that page takes orders, and each has its own owner:

| What | Who decides | Where |
| --- | --- | --- |
| **Released** | Wasla, for every restaurant together | Two [settings](#settings-of-the-deployment) |
| **The right** | A Central Admin, per business | `Tenants.HasOwnChannel` in CentralDb |
| **Published** | The restaurant's Owner or Manager | `OwnChannelSettings.IsPublished` in the tenant's database |

## The right

An add-on of 500 TL a month, VAT included, separate from the plans. The amount is in one place, `OwnChannelPrice.Monthly`; every page and email formats it from there, and no translated text holds it. The charge starts when the order page is first published (owner, 2027-01-01). A Central Admin gives the right by hand and nothing is charged automatically.

Two more are decided but not built, and come after the pilot: a custom design, 2,000 TL once (WAS-423), and the restaurant's own domain, 350 TL a month more (WAS-424), VAT included as well. When the domain ends, the standard `/order` address keeps working while the channel's own add-on is active.

- **One operation sets it:** `IOwnChannelRightService.SetAsync`. It stores an `OwnChannelRightChanges` row in the same transaction: given or ended, by which admin and when. Setting what is already set writes nothing.
- **Who calls it.** A Central Admin on the business's page (`_OwnChannelRight.cshtml`, `POST /admin/restaurants/{id}/own-channel`, `OwnChannelRightsController`). Ending it asks first. Only a business on Wasla Orders can be given it; ending it always works.
- **When it counts.** `IOwnChannelGate` reads CentralDb on every call and caches nothing, so a change counts from the next request. It is open only for an active tenant assigned to Wasla Orders that has the right.
- **Without it** every panel address of the order page answers 404 (`[OwnChannelRequired]`). The Owner then has [the introduction](#asking-for-it-was-410) while the channel is released; for everyone else no panel page names the channel. The sidebar asks the gate for an Owner or a Manager, one CentralDb read per page (`IOwnChannelGate.GetAccessAsync`: none, offered or open); when that read fails, the link is hidden and the page still opens.
- **When the charge starts.** `OwnChannelSettings.FirstPublishedAtUtc` is set the first time the page is published and never again. Central Admin shows it on the business's page, or that the page is not published yet.
- **Ending it stops new orders only.** Open orders are finished as usual. The settings, the catalog and `IsPublished` stay, so a page that was published when the right ended is **published again at once** when the right is given again.

### Asking for it (WAS-410)

A restaurant asks, the Wasla team answers. Nothing opens by itself and nothing is paid with the press. Two places ask, and both make the same request:

- **The introduction** (`/own-channel/introduction`, `OwnChannelIntroductionController`), where "Web Sipariş" in the sidebar leads the Owner of a business without the right: what it is, what it costs, one button, and a preview of the order page. After the press the page says that the request has arrived, with its time, and that Wasla writes by email. With the right the address leads to `/own-channel`.
- **Signup**, a question under the plans ([signup-registration.md](../architecture/signup-registration.md#web-orders-question)). A "yes" is kept with the registration and becomes the request when the tenant is created, in the same transaction.

**The request** is an `OwnChannelRequests` row in CentralDb: the tenant, when, and who pressed (none from signup). It is open until `ClosedAtUtc` is set. A filtered unique index allows one open request per tenant, so two presses at once are one request. Provisioning adds none when the tenant already has one, open or closed, so a retry makes no second one.

**The team** gets one email ([../operations/email.md](../operations/email.md)), the count "Web orders" in the Admin menu and the list `/admin/own-channel-requests`. It answers on the business's page, by giving the right. That closes the request, and the restaurant gets an email with the link to its page: the Owner who asked, or every active Owner when nobody did or that person is no Owner any more. A right given without a request sends nothing. Ending the right closes a request that is still open. There is no "decline": a request that is not wanted stays open until the team and the restaurant have talked. Requests of an inactive business, or of one on Wasla POS, do not wait for the team and are not counted.

**Emails are best effort,** sent after the commit. A failed one changes nothing; Central Admin and the panel show the stored state.

**The preview.** The page opens at once and fetches the preview afterwards (`/own-channel/introduction/preview`, `own-channel/own-channel-intro.js`). It is the order page's own stylesheet and product row in two frames, with the restaurant's name and logo and the first of these that has something (`IOwnChannelPreviewReader`):

| Source | What | When not |
| --- | --- | --- |
| Trendyol Go menu | The first sections that are on sale, with names, descriptions and prices, through the menu screen's own read (`IPlatformMenuQuery`, its cache and its limits) | No active connection, a failure, or no answer within 6 seconds |
| Past orders | The products sold most in the last 90 days, with their last price, as "En çok satanlar"; cancelled and failed orders do not count | No orders |
| Example | A small invented menu in the page's language | – |

A source that fails is passed over without a message. The page says under the button where the products come from. Nothing of it is stored, nobody but the Owner sees it, and no photo of a platform is used. The example has no photos: the origin and licence of the drawing's photos could not be established, and this repository is public.

## The order page's settings

Web orders → Order page (`/own-channel`, `OwnChannelController`), for the Owner and the Manager. `IOwnChannelSettingsService` reads, checks and stores; the page only shows its answer.

- **What is set:** pickup, delivery by the restaurant's own courier or both; cash or card on receipt; the phone number customers can call; the pickup address; the delivery fee, the minimum amount for delivery and the neighbourhoods, one per line; the opening hours per weekday. A closing time earlier than the opening time is on the next day, and the same time means open all day.
- **Publishing** is refused while something is missing. Each missing thing has its own sentence (`OwnChannel.Problem.{OwnChannelProblem}`), in the list at the top and at its field. `NotReleased` is one of them, so a restaurant can prepare everything before the release.
- **A published page stays complete.** A change that would leave one of the settings missing is refused as a whole. The release and the menu do not refuse it. Stopping always works, at once, and asks first.
- **Delivery's fields** are shown and read only while delivery is offered. Without it they keep their stored values.
- **A refused form** comes back with everything that was typed.
- **The address** is built from the tenant's host name (`TenantWelcomeUrlBuilder.BuildTenantAddressUrl`), never from the request's `Host` header. The QR code on the page and its PNG (`/own-channel/qr`) hold the same address.

## The catalog

Web orders → Menu (`/own-channel/menu`, `OwnChannelMenuController`), for the Owner and the Manager. It is the menu of the own order page only. Nothing done here changes a menu on a platform, and no change goes from one menu to the other by itself. A restaurant can [copy its Trendyol Go menu](#filling-the-menu-was-425-was-426) here once, as a start.

- **Categories** hold the products. Both have an order that the customer sees and that the up and down buttons change. Only an empty category can be removed. A removed product is gone for good; orders that were placed keep their own copy.
- **Sold out** is one press in the list, for a short time; the customer still sees the product. **Hidden** is a field of the product; the customer does not see it.
- **A product** has a name, a description, a category, a price and up to 20 option groups with up to 50 options each (`OwnChannelLimits`). A group says how many options the customer chooses at least and at most.
- **Amounts** are typed with a comma or a point, whatever the panel's language is, with at most two decimals (`OwnChannelAmount`). `1.250` is refused, because it can mean two amounts.
- **Two people editing one product** never overwrite each other. The form carries the product's version; a save on an older one is refused (`ChangedMeanwhile`). What was typed stays on the screen with a link that opens the current version in a new tab. Sold out and the order are no edits and change no version.
- **Options keep their ids** through an edit, so an open cart that holds them stays valid.
- **The list** shows each product with its photo, price, description and the names of its option groups. A product without a photo has a place that leads to choosing one in its form (`#photo`). A sold-out and a hidden product each have their own badge and look.
- **"Must the customer choose?"** (`Shared/_ChoiceRule.cshtml`, `own-channel/choice-rule.js`) is the question over a group's two numbers. "Yes, exactly one" writes 1 and 1, "optional" writes a minimum of 0; the exact numbers open under it. Only the numbers are posted, so the answers are no second rule.
- **The preview in the product form** (`own-channel/product-preview.js`) is the order page's own row (`Shared/_StorefrontProduct.cshtml`) with that page's stylesheet in a frame, filled with what is typed. It stores nothing. The photo stands first in the form (owner, 2027-01-01): on a computer with this preview beside it, on a phone above the fields.
- **The product form** posts its groups and options under keys of their own (`Groups.Index`), so nothing is numbered again when one is removed. At the limits that is more than 4,000 fields, above ASP.NET Core's default, so the two save actions have a limit of their own.

### Filling the menu (WAS-425, WAS-426)

A restaurant fills its menu in one of three ways and chooses itself: copy it from Trendyol Go, upload an Excel file, or type it in. The Wasla team enters no menus. An empty menu starts with the three ways (`_MenuWays.cshtml`); a menu with products keeps the two imports as links.

Both imports make the same list (`MenuImportList`) and show it on the same review page (`OwnChannelMenuImportController`, `/own-channel/menu/import`), for the Owner and the Manager. `IMenuImportService` reads, checks and stores.

- **Nothing is stored before the restaurant approves.** The list travels with the page as it was read, sealed for its tenant (`MenuImportToken`, ASP.NET Core Data Protection), so there is no table and nothing to clean up. A reload of the review page or a change of its language loses the list; the restaurant starts again.
- **An approval stores everything or nothing:** one transaction. One problem in a selected product keeps the whole list out.
- **A list is stored once.** The ids of its products come from the list's id and their places in it, so the primary key refuses a second approval, also one from another tab at the same moment. Approvals of one restaurant run one after the other (`TenantApplicationLock`).
- **An existing product never changes.** A product whose name is already in the menu, or earlier in the list, starts left out with a note; taking it in adds a second product of that name. Case, spacing and the Turkish i letters make no difference (`MenuImportNames`). A category whose name exists takes the products in.
- **What is missing is a question, and the rest reads like a menu.** The page asks above the list only for what an approval needs (`MenuImportQuestion`): a missing price, a category, how a customer chooses from a group. Each question holds the field of its answer, for a file with its row; an answered one is ticked, and after the last one the block is a single line. The list has no fields until a product is pressed, and a product that is left out stays in it, greyed.
- **Nothing is invented and nothing is left out silently** (`MenuImportRules`, by `OwnChannelLimits`). How a customer chooses is asked in words: "one" is at least 1 and at most 1, "optional" is at least 0 and at most every option; other numbers can be typed. A maximum above the number of options is lowered to that number, and the opened product says so.
- **All prices by a percentage,** extra prices included. Every change starts from the price that was read, so the same change twice is one change and 0 brings the first prices back.
- **Limits** (`MenuImportLimits`): 1,000 products and 5,000 options in a list, 30,000 options stored by one approval. What the menu itself holds stays at `OwnChannelLimits`.

**From Trendyol Go.** The list comes from the menu screen's own read (`IPlatformMenuQuery`, with its cache and its limit on refreshes); there is no other provider request and no write. The way is offered only while [its setting](#settings-of-the-deployment) is on and the restaurant has an active Trendyol Go connection; otherwise its address answers 404. It is a one-time copy. A product that is off sale there, or whose section is, comes as sold out. Option groups and options that are off sale start left out, because the own channel has no sold-out option: one sentence above the list names them and takes them in, and the products' lines do not show them. Products that are in no section and only an option of others start left out as well, in a closed part of the list. Photos and ingredient lists are not copied.

**From Excel.** The template (`MenuWorkbookTemplate`) comes in the panel's language with two sheets to fill, products and options, joined by the product's name, and a third one with an example and the rules that is never read. The reader finds sheets and columns by their headings, in any of the four languages. Number and text cells follow `OwnChannelAmount`; a price that Excel turned into a date is a problem, not its day number. An empty extra price is 0, and empty numbers of choices are 0 and 1, as the template says. The file is untrusted (`MenuWorkbookFile`): at most 5 MB, at most 20 MB unpacked, counted while unpacking; only `.xlsx`, without macros or a password; no formula is calculated, no link is followed, and its XML is read forward without a document type.

## The customer's pages (WAS-416, WAS-418, WAS-419, WAS-420)

`/order` and `/order/status` on the restaurant's own address are anonymous. They have their own layout
(`Views/Storefront/_StorefrontLayout.cshtml`), stylesheet and scripts, load nothing from a CDN and work in the four
languages. Everything is decided by `IOwnChannelStorefront`; the page's scripts only show it. Their look is in
[../frontend/design-system.md](../frontend/design-system.md#order-page-of-the-own-channel-was-416).

**When an order is taken.** All of these must hold at that moment, read again for every order: the release settings, the
right, the published page and the opening hours (Turkey time). An order that was placed needs none of them any more: the
restaurant finishes it and the customer follows it.

**What is checked on the server.** The fulfillment and payment the restaurant offers, the name, a Turkish mobile number,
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

**Limits (WAS-421).** Per restaurant address and client network: 10 submissions in ten minutes, refused ones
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
minute per restaurant address and client network, so that a long menu does not use up the reads of the page.

**On the status page.** An order's line keeps the id of its product (`OrderItems.CatalogProductId`, no foreign key), and the
page shows the photo that product has at that moment, each product once and at most four. A product that was hidden or
removed, a page that was stopped, and an order from before this column show none. The order's words and prices stay its own
copy.

## Settings of the deployment

| Key | Value |
| --- | --- |
| `Wasla:OwnChannel:Enabled` | `true` releases the channel. Missing or `false`: no page can be published and none takes an order, also one that was published before; the introduction answers 404, and signup neither asks nor takes a "yes" |
| `Wasla:OwnChannel:CustomerPrivacyNoticeUrl` | The approved privacy notice customers see before they order, an absolute `http` or `https` address. Without it the channel counts as not released |
| `Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled` | `true` lets every restaurant with an active Trendyol Go connection copy its menu from there. Missing or `false`: the way is not offered. Keep it off until the owner says that Trendyol Go allows its menu data on another sales page |

None of them holds a secret. The right, the settings and the catalog can be prepared while the channel is not released.

**Rolling Web back** to a release without the channel: set `Wasla:OwnChannel:Enabled` to `false` and finish the open own-channel orders first. The older Live Screen does not know the channel and stops updating for a restaurant as long as its screen would show such an order, also one that was just delivered. Without such orders a rollback needs nothing.
