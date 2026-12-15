# Email delivery

This document covers how Wasla sends email:

- the email providers;
- which sender each kind of email goes out as;
- the configuration and its startup checks;
- Google Workspace SMTP;
- the manual check of a real delivery.

The templates are in `src/Wasla.Infrastructure/Email/Templates`.

## Sender profiles

Wasla sends only the emails in the table below. One factory builds each of them, and that factory sets the sender
profile (`EmailMessage.SenderProfile`, `Support` or `Info`). No request value or form field can name a sender or a
From address.

| Email | Built by | Sent from | Profile | To |
|---|---|---|---|---|
| Password reset link | `PasswordResetEmailFactory` | `TenantPasswordResetService`, through the forgot-password queue | Support | the tenant user who asked |
| Contact form notification | `ContactMessageEmailFactory` | `ContactMessageService` (form submit and the Central Admin resend) | Support | `Wasla:Contact:RecipientEmail` |
| Pilot application notification | `ContactMessageEmailFactory` | `ContactMessageService` | Support | `Wasla:Contact:PilotRecipientEmail`, else `Wasla:Contact:RecipientEmail` |
| Panel ready (welcome) | `ProvisioningEmailFactory` | `PendingRegistrationProvisioningService` and the CLI `provision-signup-request` | Info | the registration's owner email |

The other templates in that folder have no factory method, so nothing sends them. They cover signup received,
payments, trial ending, user invitation and provisioning failure.

Contact and pilot notifications:

- They set no Reply-To, Cc or Bcc.
- The visitor's address appears only in the body.
- A reply goes to the From address.
- Sender profiles do not change their recipients.

Every email ends with a `{{FromName}}` signature line. It shows the display name of the email's profile.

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
| `Email:Senders:<profile>:SmtpUsername`, `Email:Senders:<profile>:SmtpPassword` | Optional: a login of the profile's own. Left empty, the profile signs in with the shared `Email:SmtpUsername` and `Email:SmtpPassword`. |
| `Email:SmtpHost`, `Email:SmtpPort`, `Email:EnableSsl` | Shared by both profiles |

Setting any `Email:Senders` value switches to profiles. From then on:

- Both profiles need `FromEmail` and `FromName`, with either provider:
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

**Decision (owner, 2026-12-15): one SMTP account and one app password.** `info@wasla.tr` is a Workspace alias of
`destek@wasla.tr`. Both profiles sign in as `destek@wasla.tr` with its app password. Neither profile sets a login of
its own, so no second app password exists.

For Gmail to keep `info@wasla.tr` as the From address, the alias must appear under "Send mail as" in
`destek@wasla.tr`'s Gmail settings (Settings → Accounts). If it is missing there, add it.

Gmail does not refuse a From address that the login may not use. It replaces it with the login's own address. So only
the From header of a delivered email proves that the alias works ([Real delivery check](#real-delivery-check)).

The per-profile login keys (`Email:Senders:<profile>:SmtpUsername` and `SmtpPassword`) stay available. Under this
decision they are left unset.

Every `Email sent via SMTP` log line names `SenderProfile`, `OwnSmtpLogin` and `SenderMatchesAuthenticatedAccount`,
and no address. With the shared login, Info logs `SenderMatchesAuthenticatedAccount=False`. That is expected, but it is
safe only after the delivered From header has been checked.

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
```

In `/etc/wasla/secrets.env`, with values entered on the server only:

```text
Email__SmtpPassword=""
```

A changed value takes effect when the processes restart. Changing these values on the production server is a release
step and needs its own approval.

## Real delivery check

The unit tests send to a loopback server and do not reach Gmail ([What the tests prove](#what-the-tests-prove)). A
real delivery is checked by hand. Use the test environment and the test inbox chosen for it, never a real
restaurant's users.

Do not copy a reset link, a token or a password into a chat, a ticket, a pull request or a log. Note only what each
step found.

1. **Workspace.** Check two things for `destek@wasla.tr`. In the Admin console, its user page lists `info@wasla.tr`
   under Alternate email addresses. In its Gmail settings, Accounts → "Send mail as" lists `info@wasla.tr`.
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
   `provision-signup-request` ([cli.md](cli.md)). Check that the From header of the panel ready email is
   `Wasla <info@wasla.tr>`.
6. **Results.** Write down the From header of both emails as delivered:
   - If Gmail replaced `info@wasla.tr` with `destek@wasla.tr`, the shared login may not send as Info. Add the alias
     under "Send mail as" (step 1) and send again.
   - If the send failed, the log line has `FailureCategory=SenderRejected` or `AuthenticationFailed`.

## What the tests prove

`EmailSenderProfileTests` and `EmailSenderConfigurationTests` are unit tests. The SMTP tests send through
`SmtpEmailSender` to a loopback SMTP server in the test process, without TLS.

They prove, for each profile and for the single sender:

- the From header;
- the envelope sender;
- the SMTP login;
- the contact notification's recipient and its missing Reply-To;
- the startup failures.

They do not prove:

- Gmail's handling of a From address;
- STARTTLS against smtp.gmail.com;
- that an app password works;
- DKIM signing;
- delivery to an inbox.

The real delivery check covers those.
