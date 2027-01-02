# Legal texts, the contact page and the about page

WAS-314, and WAS-149 for the about page and the texts of a paid subscription. The texts a restaurant agrees to or is told
about, the pages that name who runs Wasla, how they are published, what makes each sentence true, and the record of an
acceptance. The owner accepted the Turkish texts on 1 January 2027; those of the about page, the delivery and refund terms
and the distance sales contract on 2 January 2027. No lawyer has reviewed them.

## The pages

| Page (marketing host) | What it is | Linked from |
|---|---|---|
| `/contact` | The contact page (İletişim): who runs Wasla, address, phone, e-mail and hosting provider. The full site adds the contact form | The footer of every public page; the texts |
| `/user-privacy-notice` | The privacy notice (Aydınlatma Metni) for business owners and staff | Signup, the pilot invitation (opening page and form), the sign-in page, Account settings |
| `/cookie-policy` | The cookie policy (Çerez Politikası) for the site and the panel | The users' privacy notice; the menu below |
| `/terms` | The terms of use (Kullanım Koşulları) | The same places as the users' privacy notice |
| `/data-processing-terms` | Annex 1 (Ek-1), the data processing terms for the data of customers and couriers. Part of the terms, with their version | The box of signup and the invitation; the terms |
| `/about` | The about page (Hakkımızda): what Wasla makes, what is not on sale yet, who runs it. Full site only | The full site's footer; the menu below |
| `/delivery-and-refund-terms` | The delivery and refund terms (Teslimat ve İade Şartları) of paid subscriptions. Part of the contract, with its version. Full site only | The same places; the contract |
| `/distance-sales-contract` | The distance sales contract (Mesafeli Satış Sözleşmesi). Full site only | The same places |
| `/privacy-notice` | The privacy notice of the contact form | The contact form and the full site's footer |
| `/pilot/privacy-notice` | The privacy notice of the pilot application ([pilot-applications.md](pilot-applications.md)) | The pilot form |

- **One frame.** The first eight share `Views/Shared/_LegalFrame.cshtml`: a list of the pages with the shown text's sections
  beside the text, two drop-down lists above it on a narrow screen. While the texts are not published the contact page
  stands alone, without the list.
- **On paper.** "Yazdır veya PDF kaydet" prints only the text; the terms come out together with their annex.
- **The address and the phone number stand on the contact page only** (owner decision of 1 January 2027), and in the copy a
  business signs by hand. Every text sends its reader there. Law No. 5651 (Article 3) and its regulation (Article 5) ask
  every commercial site for these facts on a contact page that the homepage leads to.
- **Turkish is the binding text.** The English, Arabic and Russian pages say so and link to the Turkish text
  (`?text=tr`), which opens without changing the visitor's language.
- The sentences are resources (`Legal.*`), their order is in `LegalDocument`, and the seven texts use one view. The about
  page is no legal text: it has no version, no section numbers and no print button.
- The first five do not depend on `Wasla:MarketingSite:FullSiteEnabled`, except for the contact form. The about page, the
  delivery and refund terms and the contract do: without the full site they answer 404 whatever the settings say. The
  texts are not in the sitemap.
- **The contract has no purchase to show yet.** Neutral words stand where a concluded contract names the buyer and the
  chosen items. Filling them in, storing the approved summary with the contract's version and showing a business its copy
  belong to the checkout (WAS-149).
- **The two notes beside a plan.** What cancelling a yearly and a monthly plan means before the payment is in the resources
  (`Pricing.CancelNoteYearly`, `Pricing.CancelNoteMonthly`) with the text of their link, `Pricing.CancelNoteRefundCases`,
  which leads to section 5 of the delivery and refund terms. No page shows them yet.
- A tenant host does not serve them. Its sign-in page and Account settings link to the marketing host, through
  `/culture/set` so that the page opens in the same language. This is the one exception to "no public site under a
  tenant's address" ([tenancy.md](../architecture/tenancy.md#host-and-path-policy)).
- The terms are a contract, so their box must be ticked. A privacy notice is information: it has no box.

## Configuration

Section `Wasla:LegalTexts` (Web). The repository is public: the values are never written in code, documents, tests or
issues. There is no setting for a tax number, because it is not published. The texts name no MERSIS number and no registered
e-mail (KEP), because the business has neither; getting one means a new version of the texts.

| Key | Content |
|---|---|
| `ControllerName` | The full name or trade name of the service provider and data controller |
| `ControllerAddress` | The address, readable by everybody once published |
| `ContactEmail`, `ContactPhone` | Where requests and notices go |
| `CancellationEmail` | Where a business cancels the renewal of a service: an e-mail address. Once the panel has a page for it, the sentence in section 3 of the delivery and refund terms changes |
| `HostingProvider` | The company whose server holds the data. The contact page shows its full trade name, as on its invoice |
| `PublishedOn` | The publication day, `yyyy-MM-dd` |
| `Confirmed:*` | `true` once a step below is done; anything else counts as not done |

The Turkish sentences join an ending to the name (`’dir`) and to the hosting provider (`’in`, `’dir`). When a value needs
other endings, correct them in the resources with the value.

### What a missing value does

`LegalTexts` decides, and a start never fails because of it.

| | Terms, annex, users' notice and cookie policy | Contact form's notice |
|---|---|---|
| A value is missing, any environment but `Development` | The pages answer 404, no page links to them, signup and the invitation work without the box and nothing is recorded, as before the texts existed. Web logs one warning at startup that names the missing keys | The page answers 404 and its footer link is gone. There is no form, and a post is refused. Web logs a warning while the full site is on |
| A value is missing, `Development` | The draft with its blanks marked and the missing keys listed; the box is asked for | The draft with its blanks marked |
| Every value is there | Published | Published |

The about page waits for everything the first column waits for and for `Confirmed:RealPlatformOrders`; the delivery and
refund terms and the contract for the same column, `CancellationEmail` and `Confirmed:PaymentFlow`. A missing one closes
those pages and their links only, and Web logs the keys while the full site is on. In `Development` the draft shows the
owner's marks: "to be verified with a real order" and "to be verified once the payment flow is built".

The contact page follows the first text that sends its reader there: it is open as soon as one of the two columns is
published, and answers 404 before. A full site without either shows it with the site's e-mail address only.

Whoever signs up before the terms are published has accepted nothing. Their acceptance has to be asked for later; that
screen does not exist yet.

## What makes each sentence true

A text may promise only what happens. Set a confirmation after its step, never before.

| The text says | It is true when | Setting |
|---|---|---|
| The server is in Türkiye; customer data does not go abroad | The server stands in Türkiye. On another one the texts need a new version | `Confirmed:ServerInTurkey` |
| E-mails at Google are transferred under the standard contract of Article 9 | The Turkish standard contract with Google is accepted, and the authority (KVKK) is told within five business days of its signature | `Confirmed:GoogleTransferContract` |
| Server logs are kept for at most 90 days | The journal (`MaxRetentionSec`) and the Nginx log rotation are limited to 90 days on the server | `Confirmed:ServerLogs90Days` |
| A customer's name, phone, address, location and notes are deleted 30 days after the order ends | `OrderCustomerDataRemoval:Enabled` is on in Wasla.Worker, by the steps in [linux-vds-runbook.md](linux-vds-runbook.md#removing-order-customer-data-was-369), and the first run is checked | `Confirmed:OrderCustomerData30Days` |
| The data is shared only with the server company, Google and public authorities | The sign-in, panel, signup and error pages load Bootstrap and its icons from our own server. Today they load them from jsDelivr, which sees the visitor's IP address | `Confirmed:PageFilesFromOwnServer` |
| A contact message is deleted 90 days after the last correspondence | A cleanup for contact messages exists and runs. It does not exist yet | `Confirmed:ContactMessages90Days` |
| About page: orders of Yemeksepeti and Trendyol Go by Uber Eats are collected in one panel | A real order of each platform was seen in the panel | `Confirmed:RealPlatformOrders` |
| About page: reports are offered in the Pro plan | The plans are separated in the code. Today every plan has the reports | None: check before the full site |
| About page: Wasla POS is not on sale; Web orders and Wasla Kurye are not open to customers | Until the day one of them opens. Change the page with that release | None |
| Delivery and refund terms: how a renewal is cancelled, and that a refund goes to the card | Somebody reads the address, stops the renewal at the payment provider and refunds there | `CancellationEmail`, `Confirmed:PaymentFlow` |
| Contract: what sections 3 to 6 and 12 say about the payment | The checkout was tried in the payment provider's sandbox (below) | `Confirmed:PaymentFlow` |
| Contract: the privacy notice says which data goes to iyzico | The users' privacy notice names iyzico as a recipient. Version 1 does not, and its section 3 lists every recipient: it needs a version 2 first | `Confirmed:PaymentFlow` |
| A pilot application is deleted 90 days after it was received or last handled | The `pilot-applications-retention` timer runs ([pilot-applications.md](pilot-applications.md#scheduling)) | None: open the pilot form only after it |
| Everything else of a business is deleted within 30 days after it leaves | By hand: `delete-tenant`, then its `PendingRegistrations` row with its invitation and drafts | None |
| E-mails with a business are kept for at most one year after it leaves | By hand in the mailbox | None |
| Deleted data stays in backups for at most 30 days | Nightly files are gone after 14 days; a backup taken by hand is deleted by hand within 30 days ([linux-vds-runbook.md](linux-vds-runbook.md#backups-and-restore)) | None |
| The cookie policy names every cookie and browser storage entry | A new one gets its row in the policy, with a new version. `LegalTextsTests` fails for a storage entry of a script that the policy does not name; a cookie set by the server has to be added by hand | None |
| An unsent form is kept for at most 3 days | The draft cleanup of Wasla.Web ([signup-registration.md](../architecture/signup-registration.md#cleanup)) | None: runs today |

### What `Confirmed:PaymentFlow` stands for

Nothing of this is built today ([billing.md](../architecture/billing.md)). The confirmation is set when all of it was seen
to work, for a monthly and a yearly purchase, with and without automatic renewal:

- The summary before the payment shows each chosen item on its own line, with period, fee, VAT, today's amount and the next
  payment.
- The card details are entered in iyzico's form. No card number reaches Wasla's server or logs.
- The box for automatic renewal starts empty, and the items, amounts and periods it covers stand beside it. Without it
  nothing is charged after the first payment, and the service ends with the paid period.
- Each item renews and can be cancelled by itself. A cancelled one works until the end of the paid period.
- A failed payment for the main product is announced, and the account is suspended after 7 days at the earliest.
- A new price is announced 30 days ahead and charged only after the business approved it.
- The approved summary is stored with the contract's version and the time, and the business can save and print both.

## The acceptance

- Above the submit button of signup and of the pilot invitation: an empty box that names both the terms and the annex,
  and below it, without a box, the link to the privacy notice (`Views/Signup/_SignupTerms.cshtml`).
- The browser sends the version of the ticked box (`acceptedTermsVersion`). The server refuses a submit without the
  current version: `400 Signup.Terms.NotAccepted`; nothing is created and an invitation stays unused.
- CentralDb `TermsAcceptances` (migration `AddTermsAcceptances`), one row per accepted submit, written in its
  transaction: the person's name and e-mail, the business name and panel address, the registration id, the time (UTC),
  and the versions of the terms and of the privacy notice. No IP address.
- The row has no foreign key, so it stays when the business, its registration or its database is deleted. The notice
  promises ten years after the business leaves; nothing deletes it earlier or later by itself.

## Changing a text

1. Change the Turkish resource and the three translations.
2. When the meaning changed, raise `LegalTexts.TermsVersion`, `UserNoticeVersion`, `CookiePolicyVersion` or
   `SalesContractVersion` (the contract with the delivery and refund terms), and set a new
   `PublishedOn` with the release. `LegalTextsTests` fails until the version's hash is updated, so no change goes out unnoticed.
3. Keep the old text: the tag or commit of its release is the version a business accepted.

Showing a new version to businesses that accepted an older one, which the terms promise, is not built yet. Build it
before version 2.
