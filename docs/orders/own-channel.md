# The restaurant's own order channel

**Owns:** the right to the own order channel, its settings and publishing (WAS-412), and the sales catalog of its order page (WAS-415).

**Does not own:** what happens to an order of the channel once it is placed ([lifecycle.md](lifecycle.md#orders-without-a-provider-was-411)), roles ([../product/roles-and-permissions.md](../product/roles-and-permissions.md)), prices of Wasla's packages ([../architecture/billing.md](../architecture/billing.md)), the menus on the platforms ([../integrations/platform-store-management.md](../integrations/platform-store-management.md)).

Customers order on the restaurant's own page, `/order` on its tenant host, and pay the restaurant on receipt. Three things decide whether that page takes orders, and each has its own owner:

| What | Who decides | Where |
| --- | --- | --- |
| **Released** | Wasla, for every restaurant together | Two [settings](#settings-of-the-deployment) |
| **The right** | A Central Admin, per business | `Tenants.HasOwnChannel` in CentralDb |
| **Published** | The restaurant's Owner or Manager | `OwnChannelSettings.IsPublished` in the tenant's database |

## The right

An add-on of 499 TL a month, separate from the plans. In the pilot a Central Admin gives it by hand and nothing is charged automatically.

- **One operation sets it:** `IOwnChannelRightService.SetAsync`. It stores an `OwnChannelRightChanges` row in the same transaction: given or ended, by which admin and when. Setting what is already set writes nothing.
- **Who calls it.** A Central Admin on the business's page (`_OwnChannelRight.cshtml`, `POST /admin/restaurants/{id}/own-channel`, `OwnChannelRightsController`). Ending it asks first. Only a business on Wasla Orders can be given it; ending it always works.
- **When it counts.** `IOwnChannelGate` reads CentralDb on every call and caches nothing, so a change counts from the next request. It is open only for an active tenant assigned to Wasla Orders that has the right.
- **Without it** every panel address under `/own-channel` answers 404 (`[OwnChannelRequired]`) and no panel page names the channel. The sidebar asks the gate for an Owner or a Manager, one CentralDb read per page; when that read fails, the link is hidden and the page still opens.
- **Ending it stops new orders only.** Open orders are finished as usual. The settings, the catalog and `IsPublished` stay, so a page that was published when the right ended is **published again at once** when the right is given again.

## The order page's settings

Own channel → Order page (`/own-channel`, `OwnChannelController`), for the Owner and the Manager. `IOwnChannelSettingsService` reads, checks and stores; the page only shows its answer.

- **What is set:** pickup, delivery by the restaurant's own courier or both; cash or card on receipt; the phone number customers can call; the pickup address; the delivery fee, the minimum amount for delivery and the neighbourhoods, one per line; the opening hours per weekday. A closing time earlier than the opening time is on the next day, and the same time means open all day.
- **Publishing** is refused while something is missing. Each missing thing has its own sentence (`OwnChannel.Problem.{OwnChannelProblem}`), in the list at the top and at its field. `NotReleased` is one of them, so a restaurant can prepare everything before the release.
- **A published page stays complete.** A change that would leave something missing is refused as a whole. Stopping always works, at once, and asks first.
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
- **The product form** posts its groups and options under keys of their own (`Groups.Index`), so nothing is numbered again when one is removed. At the limits that is more than 4,000 fields, above ASP.NET Core's default, so the two save actions have a limit of their own.

## Settings of the deployment

| Key | Value |
| --- | --- |
| `Wasla:OwnChannel:Enabled` | `true` releases the channel. Missing or `false`: no page can be published and none takes an order, also one that was published before |
| `Wasla:OwnChannel:CustomerPrivacyNoticeUrl` | The approved privacy notice customers see before they order, an absolute `http` or `https` address. Without it the channel counts as not released |

Neither holds a secret. The right, the settings and the catalog can be prepared while the channel is not released.
