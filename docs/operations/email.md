# Email delivery

This document covers how Wasla sends email:

- the email providers;
- the language each email is written in;
- the pictures in an email and where they come from;
- which sender each kind of email goes out as;
- the configuration and its startup checks;
- Google Workspace SMTP;
- the manual check of a real delivery.

The templates are in `src/Wasla.Infrastructure/Email/Templates`.

## Sender profiles

Wasla sends only the emails in the table below. One factory builds each of them. The factory sets the email's language
and its sender profile (`EmailMessage.SenderProfile`: `Support`, `Info` or `International`). No request value or form
field can name a sender or a From address.

| Email | Built by | Sent from | Language | Purpose | To |
|---|---|---|---|---|---|
| Password reset link | `PasswordResetEmailFactory` | `TenantPasswordResetService`, through the forgot-password queue | the recipient account's email language | Support | the tenant user who asked |
| Panel ready (welcome) | `ProvisioningEmailFactory` | once per restaurant, when its owner can sign in: `PendingRegistrationProvisioningService` (Central Admin and the CLI `provision-signup-request`) for a signup, `PilotInvitationCompletion` for an invited restaurant whose owner has finished the form. Best effort: a failed email fails neither | the registration's email language | Information | the registration's owner email |
| Contact form notification | `ContactMessageEmailFactory` | `ContactMessageService` (form submit and the Central Admin resend) | Turkish | Support | `Wasla:Contact:RecipientEmail` |
| Pilot application notification | `ContactMessageEmailFactory` | `ContactMessageService` | Turkish | Support | `Wasla:Contact:PilotRecipientEmail`, else `Wasla:Contact:RecipientEmail` |
| Store change request notification (WAS-347) | `StoreChangeRequestEmailFactory` | `StoreChangeRequestService` | Turkish | Support | the Support sender's own address and `mehmetaliozdemir@wasla.tr` (owner decision, 2026-12-24; no setting), one message each; see [../integrations/store-change-requests.md](../integrations/store-change-requests.md#e-mail-to-the-team) |
| Web orders request: to publish the page (WAS-410) or for a domain (WAS-424) | `OwnChannelEmailFactory` | `OwnChannelRequests`; best effort | Turkish | Support | the recipients of the store change request notification, one message each |
| Order page published (WAS-410) | `OwnChannelEmailFactory` | `CentralAdminOwnChannelRequestService`, when the team approves; best effort | each recipient's email language | Information | the Owner who asked, else every active Owner; see [../orders/own-channel.md](../orders/own-channel.md#publishing-for-the-first-time-was-410) |
| Order report (WAS-215) | `ReportMailEmailFactory` | `ReportMailRun`, from Wasla.Web's background sender | the user's email language | Information | the user who switched it on, never another address; with a PDF or Excel file. See [../orders/reporting.md](../orders/reporting.md#report-by-email) |

`EmailSenderSelection` is the one place that turns an email's language and purpose into its profile (WAS-300):

| Language and purpose | Profile | Sender in production |
|---|---|---|
| Turkish, Support: password reset, contact, pilot and store change notifications | `Support` | `Wasla Destek <destek@wasla.tr>` |
| Turkish, Information: panel ready (welcome) and general information | `Info` | `Wasla <info@wasla.tr>` |
| English or Arabic, either purpose | `International` | `Wasla Support <support@wasla.tr>` |

The addresses come from configuration ([Profiles](#profiles)), never from code.

The other templates in that folder have no factory method, so nothing sends them. They cover signup received,
payments, trial ending, user invitation and provisioning failure.

Contact and pilot notifications:

- They set no Reply-To, Cc or Bcc.
- The visitor's address appears only in the body.
- A reply goes to the From address.
- Sender profiles do not change their recipients.

Every email ends with a `{{FromName}}` signature line. It shows the display name of the email's profile.

## Email language

Account emails are written in Turkish, English or Arabic (WAS-300). Russian is a UI language, but it has no email
templates.

The language of an email to a user is, in order:

1. the email language saved on the user's account (`AppUsers.EmailLanguage`);
2. Turkish.

The account stores no application language of its own: the UI language is the browser's culture cookie. So nothing
comes between the saved choice and Turkish. An account with no saved choice, such as every account made before WAS-300,
gets Turkish emails without any action.

- **Choosing it.** Account Settings (`/settings/account`) has an Email language field with Türkçe, English and العربية.
  It saves the signed-in user's own choice and does not change the UI language. Every role opens the page and
  chooses its own (WAS-301; [../product/roles-and-permissions.md](../product/roles-and-permissions.md)).
- **Signup.** Submitting the registration stores the email language of the signup page's UI language on the
  registration (`PendingRegistrations.EmailLanguage`; none for Russian). The panel ready email is written in it, and
  provisioning gives it to the owner account as its starting choice. An invited owner's form does the same when it is
  finished.
- **Password reset.** The background sender reads the language from the account the email goes to, in the tenant of
  the host that was asked. The forgot-password page's own language is not used: anyone can choose it. The page's
  answer is the same for every email.
- **Templates.** Each email's subject, body and button are in the same language
  (`Templates/<Name>.{tr,en,ar}.{html,txt}`). The Arabic HTML is right to left (`dir="rtl"` on `html`, `body` and the
  tables), with links kept left to right. The direction is in the HTML itself, so it does not depend on the sending
  process.
- **Same facts twice.** The text body says everything the HTML body says: a reader of plain text misses only the looks.

## Pictures

The panel ready, order page published, password reset and report emails show pictures: the logo, the torn edges of the slip, the ticket rail
and the squares of the board. An email holds only their addresses, so they are loaded when somebody opens it.

| | |
|---|---|
| Address | `https://{Wasla:TenantOnboarding:ApplicationBaseDomain}/images/email/<name>.png`, in production `https://app.wasla.tr/images/email/…` |
| Files | `src/Wasla.Web/wwwroot/images/email`, served by Wasla.Web before tenant resolution and sign-in |
| Caching | `Cache-Control: public, max-age=31536000, immutable` (`EmailPictureFiles`), for this folder only |
| Set by | `EmailTemplateRenderer`, as `{{ImageBaseUrl}}`, for every template |

- **A file there is never changed, renamed or removed.** An email read months later still asks for it. A new or changed
  picture gets a new name with the next number (`wasla-logo-2.png`) and its hash in `EmailPictureTests`, which pins
  every file byte for byte.
- **No tracking, no other host.** Every reader gets the same address: no query, no identifier, no counter, no cookie. No
  template loads a picture, font or style from anywhere else.
- **Blocked pictures.** Many programs block pictures until the reader allows them. Every word, figure, bar and button is
  real text or a coloured table cell; the logo's place says "Wasla" (`alt`), and decorative pictures have an empty `alt`.
- **The domain setting.** Web and Api refuse to start without a public application domain. The CLI does not check it, but
  `wasla-cli` loads the same environment file. A Development domain in a real email would only leave its pictures empty.

The templates are built for programs that keep different parts of an email. The inline styles are the phone layout, for a
program that drops `<style>`. The night colours are in `@media (prefers-color-scheme: dark)`, and the sizes for wide and
very narrow screens in `@media (min-width)` and `(max-width)`. Outlook for Windows takes its width and font from the `mso`
comments and shows no background picture and no round corner.

## Providers

`Email:Provider` selects the provider:

- `Log`, the default, sends nothing. `LogEmailSender` logs only the profile, the recipient's domain and the subject,
  never the address or the body.
- `Smtp` sends with MailKit (`SmtpEmailSender`). With `Email:EnableSsl` set to `true` it starts TLS after connecting
  (STARTTLS). `false` means no encryption at all and is only for a local test server.

Contact and pilot notifications are sent only with `Smtp`. With `Log`, the message is stored and marked "not
configured" ([pilot-applications.md](pilot-applications.md)).

Web, Api, the Worker and the CLI all register email delivery and check its configuration at startup. One invalid
value stops each of them.

## Configuration

### Single sender

The single sender is the setup that existed before profiles, and it keeps working without changes. While no
`Email:Senders` value is set:

- every email goes out as `Email:FromEmail` and `Email:FromName`;
- every email signs in with `Email:SmtpUsername` and `Email:SmtpPassword`.

### Profiles

| Key | Meaning |
|---|---|
| `Email:Senders:Support:FromEmail`, `Email:Senders:Support:FromName` | The Support sender |
| `Email:Senders:Info:FromEmail`, `Email:Senders:Info:FromName` | The Info sender |
| `Email:Senders:International:FromEmail`, `Email:Senders:International:FromName` | The International sender (WAS-300) |
| `Email:Senders:<profile>:SmtpUsername`, `Email:Senders:<profile>:SmtpPassword` | Optional: a login of the profile's own. Left empty, the profile signs in with the shared `Email:SmtpUsername` and `Email:SmtpPassword`. |
| `Email:SmtpHost`, `Email:SmtpPort`, `Email:EnableSsl` | Shared by every profile |

Setting any `Email:Senders` value switches to profiles. From then on:

- All three profiles need `FromEmail` and `FromName`, with either provider. A configuration with only `Support` and
  `Info`, as PR #218 introduced them, stops at startup until `International` is set:
  - `FromEmail` is one email address with no display name.
  - `FromName` contains no line breaks or other control characters.
- `Email:FromEmail` and `Email:FromName` are no longer used.
- With `Smtp`, a profile that has its own login needs both `SmtpUsername` and `SmtpPassword`. A profile without its
  own login needs the shared `Email:SmtpUsername` and `Email:SmtpPassword`.

A configuration that breaks these rules stops the host at startup. The error names the keys, never a value, for
example `Email:Senders:Info:FromEmail is required once any Email:Senders value is set.` `SmtpEmailSender` checks the
same rules again before each send.

**Secrets.** `Email:SmtpPassword` and `Email:Senders:<profile>:SmtpPassword` are kept only in the server's secret
configuration: `/etc/wasla/secrets.env` on the Linux VDS ([linux-vds-runbook.md](linux-vds-runbook.md)), or
user-secrets locally. They never go in `appsettings*.json`, Git, a ticket, a pull request or a log.

## Google Workspace SMTP

wasla.tr mail runs on Google Workspace. This was checked in public DNS on 2026-12-15:

- MX: `smtp.google.com`
- SPF: `include:_spf.google.com`
- DKIM: a `google._domainkey` key
- DMARC: `p=none`

SMTP settings:

- `Email:SmtpHost` is `smtp.gmail.com`, `Email:SmtpPort` is `587`, and `Email:EnableSsl` is `true` (STARTTLS).
- Each login is the account's full address with an app password. An app password needs 2-Step Verification on that
  account. Google shows it in four groups; enter its 16 characters without spaces.

**Decision (owner, 2026-12-15, extended by WAS-300): one SMTP account and one app password.** `info@wasla.tr` and
`support@wasla.tr` are Workspace aliases of `destek@wasla.tr`. All three profiles sign in as `destek@wasla.tr` with its
app password. No profile sets a login of its own, so no second app password exists.

For Gmail to keep `info@wasla.tr` and `support@wasla.tr` as the From address, both aliases must appear under "Send mail
as" in `destek@wasla.tr`'s Gmail settings (Settings → Accounts). If one is missing there, add it.

Gmail does not refuse a From address that the login may not use. It replaces it with the login's own address. So only
the From header of a delivered email proves that the alias works ([Real delivery check](#real-delivery-check)).

The per-profile login keys (`Email:Senders:<profile>:SmtpUsername` and `SmtpPassword`) stay available. Under this
decision they are left unset.

Every `Email sent via SMTP` log line names `SenderProfile`, `OwnSmtpLogin` and `SenderMatchesAuthenticatedAccount`,
and no address. With the shared login, Info and International log `SenderMatchesAuthenticatedAccount=False`. That is
expected, but it is safe only after the delivered From header has been checked.

### Example: the Linux VDS

In `/etc/wasla/wasla.env`:

```text
Email__Provider="Smtp"
Email__SmtpHost="smtp.gmail.com"
Email__SmtpPort="587"
Email__EnableSsl="true"
Email__SmtpUsername="destek@wasla.tr"
Email__Senders__Support__FromEmail="destek@wasla.tr"
Email__Senders__Support__FromName="Wasla Destek"
Email__Senders__Info__FromEmail="info@wasla.tr"
Email__Senders__Info__FromName="Wasla"
Email__Senders__International__FromEmail="support@wasla.tr"
Email__Senders__International__FromName="Wasla Support"
```

In `/etc/wasla/secrets.env`, with values entered on the server only:

```text
Email__SmtpPassword=""
```

A changed value takes effect when the processes restart. Changing these values on the production server is a release
step and needs its own approval.

## Real delivery check

The unit tests send to a loopback server and do not reach Gmail ([What the tests prove](#what-the-tests-prove)). A
real delivery is checked by hand.

On 2026-12-15, during PR #218, one test email each from `destek@wasla.tr`, `info@wasla.tr` and `support@wasla.tr` went
through smtp.gmail.com with the shared `destek@wasla.tr` login to a test inbox. All three arrived with the From header
unchanged, and SPF, DKIM (`d=wasla.tr`) and DMARC passed. That check proves the three addresses, not the WAS-300
language selection in a deployed environment: steps 5 and 6 above cover that. Use the test environment and the test inbox chosen for it, never a real
restaurant's users.

Do not copy a reset link, a token or a password into a chat, a ticket, a pull request or a log. Note only what each
step found.

1. **Workspace.** Check two things for `destek@wasla.tr`. In the Admin console, its user page lists `info@wasla.tr` and
   `support@wasla.tr` under Alternate email addresses. In its Gmail settings, Accounts → "Send mail as" lists both.
2. **Configure and start.** Set the keys of the example in the test environment, put the app password only in its
   secret configuration, and restart its processes. Check that each process starts: an invalid value stops it with
   the key names in the error.
3. **Support: password reset.** In a test tenant, use a user whose email is the test inbox. Ask for a reset at
   `https://<slug>.app.wasla.tr/auth/forgot-password`, then check:
   - The From header in the delivered email's source (Gmail: "Show original") is `Wasla Destek <destek@wasla.tr>`.
     There is no "via" or "on behalf of" note, and SPF, DKIM and DMARC pass.
   - The link opens `https://<slug>.app.wasla.tr/auth/reset-password?token=…`, the host of the tenant that was asked.
   - The link sets a new password.
   - Opening the same link again shows "The password reset link is invalid or has expired."
   - After a second request, the first request's link no longer works.
4. **Support: contact form.** The contact page `/contact` is published only while
   `Wasla:MarketingSite:FullSiteEnabled` is on ([../frontend/design-system.md](../frontend/design-system.md)), so this
   step needs an environment where it is on. Send the form with the test inbox as the visitor's email. The
   notification goes to `Wasla:Contact:RecipientEmail`, unchanged. In that mailbox, check:
   - From is `Wasla Destek <destek@wasla.tr>`.
   - To is the configured recipient.
   - The source has no Reply-To.
   - The visitor's address is only in the body.
   - Central Admin (`/admin/contact-messages`) shows the message as sent.
5. **Info: welcome.** Provision a test registration whose owner email is the test inbox, with the CLI
   `provision-signup-request` ([cli.md](cli.md)). Use a registration submitted from the Turkish signup page. Check that
   the From header of the panel ready email is `Wasla <info@wasla.tr>`.
6. **International: English and Arabic.** Sign in as the test user from step 3 and set Account Settings → Email
   language to English. Ask for a reset as in step 3. Check that the email is in English and its From header is
   `Wasla Support <support@wasla.tr>`. Set the language to العربية and ask again: the email is in Arabic, reads right to
   left, and has the same From header.
7. **Results.** Write down the From header of every email as delivered:
   - If Gmail replaced `info@wasla.tr` or `support@wasla.tr` with `destek@wasla.tr`, the shared login may not send as
     that address. Add the alias under "Send mail as" (step 1) and send again.
   - If the send failed, the log line has `FailureCategory=SenderRejected` or `AuthenticationFailed`.

## What the tests prove

`EmailSenderProfileTests`, `EmailSenderConfigurationTests`, `EmailLanguageTests`, `AccountEmailTemplateTests` and
`EmailPictureTests` are unit tests. The SMTP tests send
through `SmtpEmailSender` to a loopback SMTP server in the test process, without TLS.

`AccountEmailTemplateTests` and `EmailPictureTests` prove, for the panel ready, order page published, password reset and
report emails in each language:

- both bodies carry the same facts, every token is filled, and values are encoded in the HTML;
- the panel ready email names the two steps as the Panel does;
- pictures come only from the application host, and each one is the file that was sent before;
- the caching of a picture, over loopback HTTP.

The other three prove, for each profile and for the single sender:

- the From header;
- the envelope sender;
- the SMTP login;
- the contact notification's recipient and its missing Reply-To;
- the startup failures, including a configuration without `International`;
- the sender of each language and purpose, and the subject, body and right-to-left Arabic HTML of each language.

The language is also tested through the application:

- `AccountEmailLanguageWebTests`: Account Settings shows Turkish while nothing is saved, saves only the signed-in
  user's choice, refuses any other value, keeps the UI language and keeps the page's role policy.
- `PasswordResetEmailLanguageTests`: a reset asked without a session uses the recipient account's saved language in
  the asked tenant, not the page's language, and Turkish when none is saved.
- `SignupEmailLanguageTests`: the signup page's UI language is stored on the registration.
- On SQL Server: `TenantEmailLanguageMigrationSqlServerTests` and `CentralEmailLanguageMigrationSqlServerTests` (the
  two migrations), and `OwnerEmailLanguageProvisioningSqlServerTests` (the provisioned owner starts with the
  registration's language).

They do not prove:

- how an email looks in a real mail program, or that the public host serves its pictures;
- Gmail's handling of a From address;
- STARTTLS against smtp.gmail.com;
- that an app password works;
- DKIM signing;
- delivery to an inbox.

The real delivery check covers those.
