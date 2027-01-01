# Terms of use and privacy notices

WAS-314. The texts a restaurant agrees to or is told about, how they are published, what makes each sentence true, and
the record of an acceptance. The owner accepted the Turkish texts on 1 January 2027; no lawyer has reviewed them.

## The texts

| Page (marketing host) | What it is | Linked from |
|---|---|---|
| `/terms` | The terms of use (Kullanım Koşulları). Annex 1, the data processing terms for the customers' data (`#data-processing`), is part of them | Signup, the pilot invitation (opening page and form), the sign-in page, Account settings |
| `/user-privacy-notice` | The privacy notice (Aydınlatma Metni) for business owners and staff | The same places |
| `/privacy-notice` | The privacy notice of the contact form | The contact form and the full site's footer |
| `/pilot/privacy-notice` | The privacy notice of the pilot application ([pilot-applications.md](pilot-applications.md)) | The pilot form |

- **Turkish is the binding text.** The English, Arabic and Russian pages say so and link to the Turkish text
  (`?text=tr`), which opens without changing the visitor's language.
- The sentences are resources (`Legal.*`), their order is in `LegalDocument`, and both pages use one view.
- The first two do not depend on `Wasla:MarketingSite:FullSiteEnabled`. They are not in the sitemap.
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
| `ControllerName` | The data controller's full name or trade name |
| `ControllerAddress` | The address, readable by everybody once published |
| `ContactEmail`, `ContactPhone` | Where requests and notices go |
| `HostingProvider` | The company whose server holds the data |
| `PublishedOn` | The publication day, `yyyy-MM-dd` |
| `Confirmed:*` | `true` once a step below is done; anything else counts as not done |

### What a missing value does

`LegalTexts` decides, and a start never fails because of it.

| | Terms and users' notice | Contact form's notice |
|---|---|---|
| A value is missing, any environment but `Development` | Both pages answer 404, no page links to them, signup and the invitation work without the box and nothing is recorded, as before the texts existed. Web logs one warning at startup that names the missing keys | The page answers 404 and its footer link is gone. The contact page shows the e-mail, phone and Instagram without the form, and a post is refused. Web logs a warning while the full site is on |
| A value is missing, `Development` | The draft with its blanks marked and the missing keys listed; the box is asked for | The draft with its blanks marked |
| Every value is there | Published | Published |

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
| A pilot application is deleted 90 days after it was received or last handled | The `pilot-applications-retention` timer runs ([pilot-applications.md](pilot-applications.md#scheduling)) | None: open the pilot form only after it |
| Everything else of a business is deleted within 30 days after it leaves | By hand: `delete-tenant`, then its `PendingRegistrations` row with its invitation and drafts | None |
| E-mails with a business are kept for at most one year after it leaves | By hand in the mailbox | None |
| Deleted data stays in backups for at most 30 days | Nightly files are gone after 14 days; a backup taken by hand is deleted by hand within 30 days ([linux-vds-runbook.md](linux-vds-runbook.md#backups-and-restore)) | None |
| An unsent form is kept for at most 3 days | The draft cleanup of Wasla.Web ([signup-registration.md](../architecture/signup-registration.md#cleanup)) | None: runs today |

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
2. When the meaning changed, raise `LegalTexts.TermsVersion` or `UserNoticeVersion`, and set a new `PublishedOn` with the
   release. `LegalTextsTests` fails until the version's hash is updated, so no change goes out unnoticed.
3. Keep the old text: the tag or commit of its release is the version a business accepted.

Showing a new version to businesses that accepted an older one, which the terms promise, is not built yet. Build it
before version 2.
