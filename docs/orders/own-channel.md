# The restaurant's own order channel

**Owns:** the right to the own order channel, its settings and publishing (WAS-412), the sales catalog of its order page (WAS-415), the customer's pages with the order submission (WAS-416, WAS-418, WAS-419, WAS-421), and the products' photos (WAS-427).

**Does not own:** what happens to an order of the channel once it is placed ([lifecycle.md](lifecycle.md#orders-without-a-provider-was-411)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices of Wasla's packages ([../architecture/billing.md](../architecture/billing.md)), the menus on the platforms ([../integrations/platform-store-management.md](../integrations/platform-store-management.md)).

Customers order on the restaurant's own page, `/order` on its tenant host, and pay the restaurant on receipt. Three things decide whether that page takes orders, and each has its own owner:

| What | Who decides | Where |
| --- | --- | --- |
| **Released** | Wasla, for every restaurant together | Two [settings](#settings-of-the-deployment) |
| **The right** | A Central Admin, per business | `Tenants.HasOwnChannel` in CentralDb |
| **Published** | The restaurant's Owner or Manager | `OwnChannelSettings.IsPublished` in the tenant's database |

## The right

An add-on of 500 TL a month, VAT included, separate from the plans. In the pilot a Central Admin gives it by hand and nothing is charged automatically.

Two more are decided but not built, and come after the pilot: a custom design, 2,000 TL once (WAS-423), and the restaurant's own domain, 350 TL a month more (WAS-424), VAT included as well. When the domain ends, the standard `/order` address keeps working while the channel's own add-on is active.

- **One operation sets it:** `IOwnChannelRightService.SetAsync`. It stores an `OwnChannelRightChanges` row in the same transaction: given or ended, by which admin and when. Setting what is already set writes nothing.
- **Who calls it.** A Central Admin on the business's page (`_OwnChannelRight.cshtml`, `POST /admin/restaurants/{id}/own-channel`, `OwnChannelRightsController`). Ending it asks first. Only a business on Wasla Orders can be given it; ending it always works.
- **When it counts.** `IOwnChannelGate` reads CentralDb on every call and caches nothing, so a change counts from the next request. It is open only for an active tenant assigned to Wasla Orders that has the right.
- **Without it** every panel address under `/own-channel` answers 404 (`[OwnChannelRequired]`) and no panel page names the channel. The sidebar asks the gate for an Owner or a Manager, one CentralDb read per page; when that read fails, the link is hidden and the page still opens.
- **Ending it stops new orders only.** Open orders are finished as usual. The settings, the catalog and `IsPublished` stay, so a page that was published when the right ended is **published again at once** when the right is given again.

## The order page's settings

Own channel → Order page (`/own-channel`, `OwnChannelController`), for the Owner and the Manager. `IOwnChannelSettingsService` reads, checks and stores; the page only shows its answer.

- **What is set:** pickup, delivery by the restaurant's own courier or both; cash or card on receipt; the phone number customers can call; the pickup address; the delivery fee, the minimum amount for delivery and the neighbourhoods, one per line; the opening hours per weekday. A closing time earlier than the opening time is on the next day, and the same time means open all day.
- **Publishing** is refused while something is missing. Each missing thing has its own sentence (`OwnChannel.Problem.{OwnChannelProblem}`), in the list at the top and at its field. `NotReleased` is one of them, so a restaurant can prepare everything before the release.
- **A published page stays complete.** A change that would leave one of the settings missing is refused as a whole. The release and the menu do not refuse it. Stopping always works, at once, and asks first.
- **Delivery's fields** are shown and read only while delivery is offered. Without it they keep their stored values.
- **A refused form** comes back with everything that was typed.
- **The address** is built from the tenant's host name (`TenantWelcomeUrlBuilder.BuildTenantAddressUrl`), never from the request's `Host` header. The QR code on the page and its PNG (`/own-channel/qr`) hold the same address.

## The catalog

Own channel → Menu (`/own-channel/menu`, `OwnChannelMenuController`), for the Owner and the Manager. It is the menu of the own order page only. The menus on the platforms are neither read nor changed, and nothing is copied between them.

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
| `Wasla:OwnChannel:Enabled` | `true` releases the channel. Missing or `false`: no page can be published and none takes an order, also one that was published before |
| `Wasla:OwnChannel:CustomerPrivacyNoticeUrl` | The approved privacy notice customers see before they order, an absolute `http` or `https` address. Without it the channel counts as not released |

Neither holds a secret. The right, the settings and the catalog can be prepared while the channel is not released.

**Rolling Web back** to a release without the channel: set `Wasla:OwnChannel:Enabled` to `false` and finish the open own-channel orders first. The older Live Screen does not know the channel and stops updating for a restaurant as long as its screen would show such an order, also one that was just delivered. Without such orders a rollback needs nothing.
