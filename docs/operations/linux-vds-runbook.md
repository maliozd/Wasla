# Linux VDS runbook

## Purpose and scope

This runbook installs, updates, backs up and rolls back Wasla Orders on one Ubuntu 22.04 server behind Nginx (WAS-76, WAS-77, WAS-78, first local part of WAS-79). The files it uses live in `deploy/linux/`. Configuration keys and their meaning are in [deployment.md](deployment.md); migrations and the release gate in [migrations.md](migrations.md); CLI commands in [cli.md](cli.md).

It holds no secret value, no deployed commit and no temporary status. Record those in the release ticket.

## Topology

| Piece | Where | Notes |
|-------|-------|-------|
| Nginx | `:80`, `:443`, public | The only public listener. `deploy/linux/nginx/wasla-http.conf` (ACME challenge, redirect to HTTPS) and `wasla-https.conf` |
| Nginx catch-all | `/etc/nginx/sites-available/00-default-reject` | `default_server` on 80 and 443 that closes (444) any host no site names, so no site answers for another domain. The server also hosts unrelated sites with their own server blocks; never make one of them the default |
| `wasla-web.service` | `127.0.0.1:5200` | Marketing, application entry, every tenant host, SignalR hub |
| `wasla-api.service` | `127.0.0.1:5201` | Nginx publishes only the provider webhook paths and the couriers' phone app on `api.wasla.tr` once the [webhook site](#provider-webhook-site) is enabled |
| `wasla-worker.service` | no listener | Order synchronization; sends live changes to Web on `127.0.0.1:5290` |
| SQL Server | `127.0.0.1:1433` | UFW allows only SSH and HTTP/HTTPS; 1433 is never opened to the Internet |

Run exactly one Web and one Worker ([realtime-scale-out.md](../architecture/realtime-scale-out.md)).

### Hosts

| Host | Served by |
|------|-----------|
| `wasla.tr` | Web, marketing host |
| `www.wasla.tr` | Nginx, permanent redirect to `https://wasla.tr` |
| `app.wasla.tr` | Web, application entry |
| `{slug}.app.wasla.tr` | Web, the tenant whose stored `PrimaryDomain` it is. Web answers every other name under `app.wasla.tr` with tenant-not-found |
| `{slug}.wasla.tr` | Web, only the order page of that restaurant, once the [order page site](#order-page-site) is enabled |
| `api.wasla.tr` | Nginx, provider webhooks and the couriers' phone app on Wasla.Api, once enabled |
| Any other name | Nginx catch-all, connection closed |

DNS: `A` records for `wasla.tr`, `www.wasla.tr`, `app.wasla.tr` and `*.app.wasla.tr` pointing to the server, and for `api.wasla.tr` once the [webhook site](#provider-webhook-site) is used, and for `*.wasla.tr` once the [order page site](#order-page-site) is. Leave the domain's mail and verification records alone.

## Paths

| Path | Owner, mode | Content |
|------|-------------|---------|
| `/opt/wasla/releases/<commit>/` | `root:wasla 0750`, files `0640` | One immutable release: `web/`, `api/`, `worker/`, `cli/`, `RELEASE`, `migrate-before-start.sh`, `deploy/linux/` |
| `/opt/wasla/current` | symlink | The release systemd runs. Switched atomically, never built into |
| `/opt/wasla/previous-release` | `root 0644` | Commit of the release before the last switch |
| `/opt/wasla/product-floor` | `root 0644` | Commit of the product floor release, written once, at its first install ([The floor release](#the-floor-release)) |
| `/opt/wasla/product-assignment-status` | `root 0644` | `none` or `assigned`: whether any tenant has ever been assigned to anything but Orders. `none` is decided only at the floor's first install ([Assignment records](#assignment-records)) |
| `/opt/wasla/retired-releases/` | `root 0700` | Releases older than the floor, moved aside before the first assignment other than Orders |
| `/etc/wasla/hold/` | `root 0700` | Restore hold: one empty file per held unit, named after the unit ([Held restore](#held-restore-cases-2-and-3)) |
| `/etc/systemd/system/<unit>.d/50-restore-hold.conf` | `root 0644` | Drop-in that refuses to start the unit, a service or the backup timer, while its hold file exists |
| `/opt/wasla/bin/` | `root 0755` | `wasla-preflight`, `wasla-cli`, `wasla-install-release`, `wasla-rollback`, `wasla-backup` |
| `/etc/wasla/wasla.env` | `root:root 0600` | Non-secret settings ([example](../../deploy/linux/env/wasla.env.example)) |
| `/etc/wasla/secrets.env` | `root:root 0600` | `ENCRYPTION_MASTER_KEY`, runtime CentralDb connection string, internal channel secret ([names](../../deploy/linux/env/secrets.env.example)) |
| `/etc/wasla/operator.env` | `root:root 0600` | Migrator connection string, tenant owner and backup logins; never read by a service ([names](../../deploy/linux/env/operator.env.example)) |
| `/var/lib/wasla/keys/web`, `/var/lib/wasla/keys/api` | `wasla:wasla 0700` | ASP.NET Core Data Protection key rings (separate for Web and Api) |
| `/var/log/wasla/{web,api,worker}` | `wasla:wasla 0750` | Working directories; Api and Worker write `logs/wasla-*-<date>.log` here |
| `/var/opt/mssql/backup/wasla-prod/` | `mssql:mssql 0750` | Local backups |
| `/etc/letsencrypt/live/wasla.tr/` | certbot | TLS certificate and key |
| `/etc/letsencrypt/live/order-pages.wasla.tr/` | certbot | TLS certificate and key of the [order pages](#order-page-site), once used |

systemd reads the environment files as root and starts the processes as `wasla`, so the account cannot read the files themselves. `sudo wasla-cli` parses them (it never sources them) and runs the CLI as `wasla`. Values are written `KEY="value"` without `$`, backquote, `"` or `\`.

## Accounts and SQL identities

| Identity | Rights | Used by |
|----------|--------|---------|
| Linux `wasla` | System account, no shell, owns only its key and log folders | Web, Api, Worker, CLI |
| SQL `waslaprod_migrator` | Owner (`db_owner`) of `WaslaProd_Central`; `CREATE ANY DATABASE` only for the first `migrate-central` | Release gate and `migrate-central`, via `wasla-cli --operator` |
| SQL `waslaprod_app` | `db_datareader` and `db_datawriter` in `WaslaProd_Central` | Web, Api, Worker and CLI as `ConnectionStrings__CentralDb` |
| SQL `waslaprod_tenant` | Creates and owns every tenant database; `CREATE ANY DATABASE` only while a tenant is provisioned | `add-tenant --sql-auth` via `wasla-cli --tenant-sql-auth`; its credential is stored, encrypted, as each tenant's connection string, so Web, Api, Worker and the CLI use it for tenant databases |
| SQL `waslaprod_backup` | `db_backupoperator` in every Wasla database; `CREATE ANY DATABASE`, which `RESTORE VERIFYONLY` requires | `wasla-backup` |
| SQL administrator | sysadmin | Server administration only. `sa` stays disabled and is never in an application connection string |

A tenant's runtime access is its owner credential because the application stores one connection string per tenant ([tenancy.md](../architecture/tenancy.md#tenantdbcontextfactory-and-secrets)); a separate least-privilege runtime login for tenant databases would need an application change.

## Fail-closed configuration

The application already refuses to start, outside Development, without the marketing and application domains or with a Development-only domain, without `Platforms:ProviderMode`, without `ENCRYPTION_MASTER_KEY` (Web, Api, Worker) and, for Worker and Api, without `Realtime:Internal`; the CLI refuses without `ConnectionStrings:CentralDb` ([deployment.md](deployment.md)). These cases fall back silently in the application and are refused by `wasla-preflight`, which every unit runs before it starts:

| Fallback in the application | Preflight check |
|-----------------------------|-----------------|
| Web, Api and Worker use the committed LocalDB `CentralDb` | `ConnectionStrings__CentralDb` set, a SQL login, not LocalDB, not Windows authentication, not `sa` |
| Data Protection keys in a default or in-memory store | `DataProtection__KeyPath` set (Web, Api), an existing `0700` folder owned by the account |
| Trendyol GO stage endpoint when `appsettings.Production.json` is not loaded | `Platform__TrendyolGo__BaseUrl` is `https://api.tgoapis.com`; the release's Production file names no stage endpoint |
| `Mock` from the committed base files | `Platforms__ProviderMode` is `Real` |
| Clients seen as the proxy, HTTPS seen as HTTP | `TrustedProxies__KnownProxies__0` set (Web, Api) |
| `localhost` (`Wasla:ApiBaseUrl`), `wasla.local`, PFX or Kestrel certificates | No Wasla setting names any of them; `ASPNETCORE_URLS` is one `http://127.0.0.1:<port>` address |
| Public signup open although no payment can be taken | `Wasla__TenantOnboarding__PublicSignupEnabled` is `false` |

The preflight names keys only. `deploy/linux/bin/wasla-preflight.test.js` covers it.

## First deployment

1. **Host.** As root on the server, from an extracted release archive: `deploy/linux/bin/wasla-install-host`. It creates the account and folders and installs scripts, units and Nginx files; it enables nothing.
2. **Catch-all and port 80.** Enable `00-default-reject` and `wasla-http`, then `nginx -t` and `systemctl reload nginx`. Check that the server's other sites still answer on their own names.
3. **TLS certificate** (see [below](#tls-certificate)).
4. **Database names.** List the existing databases and logins first and choose names that collide with none; never attach, rename, overwrite or drop an existing database.
5. **SQL identities.** As the SQL administrator create the four logins above with generated passwords (written straight into the environment files on the server, never printed), grant `waslaprod_migrator` `CREATE ANY DATABASE`.
6. **Secrets.** Generate `ENCRYPTION_MASTER_KEY` (`openssl rand -base64 32`) and the internal channel secret on the server into `secrets.env`; keep an offline copy of the master key with the backup recovery material. Losing it makes every tenant database unreachable.
7. **Install the release without starting it**: `sudo wasla-install-release --no-start <archive> <commit>`. On a fresh server the gate's `migrate-central` creates `WaslaProd_Central`; `migrate-all-tenants` finds no tenant.
8. **CentralDb rights.** Map `waslaprod_app` (`db_datareader`, `db_datawriter`) and `waslaprod_backup` (`db_backupoperator`) in `WaslaProd_Central`; revoke `CREATE ANY DATABASE` from `waslaprod_migrator`.
9. **Reference data**: `sudo wasla-cli -- seed-address-reference-data` (idempotent; seeds Türkiye's cities and districts and says that no neighbourhood or street was imported). The neighbourhood and street catalog is a separate, owner-approved step with `--source`: see [address-reference-data.md](address-reference-data.md#import-into-a-target-centraldb).
10. **Central Admin**: `sudo wasla-cli --prompt --password "Central Admin password" -- add-central-admin --email <email> --display-name "<name>"`. The password is typed on the terminal and reaches the CLI through a response file in `/run` that only `wasla` can read and that is deleted on exit.
11. **Pilot tenant** ([Add a tenant](#add-a-tenant)).
12. **Gate again**: `sudo wasla-cli --operator --gate`, which ends with `migration-status --require-current`.
13. **Backups** before the first start: `sudo wasla-backup INITIAL`; then `systemctl enable --now wasla-backup.timer`.
14. **Start**: `systemctl enable --now wasla-web wasla-api wasla-worker`; check `/health/ready` on both ports; enable `wasla-https` and reload Nginx.
15. **Verify** ([Verification](#verification)).

## Add a tenant

Signup cannot provision while no payment can be taken, so tenants are added with the CLI:

1. Grant: `GRANT CREATE ANY DATABASE TO waslaprod_tenant;`
2. `sudo wasla-cli --tenant-sql-auth --prompt --admin-password "Owner password" -- add-tenant --name "<name>" --slug <slug> --domain <slug>.app.wasla.tr --admin-email <email> --admin-name "<name>" --sql-server 127.0.0.1,1433`. Use a lowercase slug that starts with a letter or digit and is not reserved (`admin`, `api`, `app`, `docs`, `help`, `partners`, `pos`, `status`, `www`), nor one of the names signup refuses for the order pages, such as `mail`, `panel` or `odeme` ([reserved root names](../architecture/tenancy.md#host-contract-was-66)): the CLI checks only the character set. Optionally add `--business-phone`, `--city`, `--country`.
3. Revoke: `REVOKE CREATE ANY DATABASE FROM waslaprod_tenant;`
4. In the new tenant database: `CREATE USER waslaprod_backup FOR LOGIN waslaprod_backup; ALTER ROLE db_backupoperator ADD MEMBER waslaprod_backup;` Without it the nightly backup fails, by design.
5. Add `<slug>.app.wasla.tr` to the certificate (below).
6. `sudo wasla-cli --operator --gate`.

## Add a free pilot restaurant with an invitation

A free pilot restaurant gets an invitation instead of an operator-created owner ([signup-registration.md](../architecture/signup-registration.md#pilot-invitations)). It needs a release that contains the pilot invitations and its CentralDb migration `AddPilotInvitations` applied (`migrate-central`, in the release window). The panel is prepared before the link is shared; completing the form needs no operator step. Each command below is run only with its own approval.

Before the first link is shared, the server runs the release's `wasla-http.conf` and `wasla-https.conf` (installed over `/etc/nginx/sites-available/wasla-http` and `wasla-https` in the release window, with `sudo nginx -t` and a reload). They write the invitation link (`/signup/invite?token=…`) and the one-time sign-in link (`/auth/welcome?token=…`) to the access logs without their query; an older site file logs both tokens. Check after the reload: `grep -c "token=" /var/log/nginx/wasla.access.log /var/log/nginx/access.log` finds no line written since.

1. Create the invitation (CentralDb only; nothing is created when the address is in use). `--plan` has no default:

   ```bash
   sudo wasla-cli -- create-pilot-invitation --slug <slug> --business-name "<name>" --owner-name "<owner>" \
     --city <city> --district <district> --neighborhood "<neighbourhood>" --street-address "<street>" \
     --postal-code <code> --address-note "<note>" --plan <Starter|Pro|ProPlus> --valid-days 7
   ```

   Keep the printed `RegistrationId` and link; the link is shown only now and works until it is used or expires.
2. Check what will be prepared: `sudo wasla-cli --tenant-sql-auth -- provision-signup-request --registration-id <id> --sql-server 127.0.0.1,1433 --dry-run` (it prints the database name).
3. Grant: `GRANT CREATE ANY DATABASE TO waslaprod_tenant;`
4. `sudo wasla-cli --tenant-sql-auth -- provision-signup-request --registration-id <id> --sql-server 127.0.0.1,1433`: the database, tenant row and membership, no owner user, no payment status.
5. Revoke: `REVOKE CREATE ANY DATABASE FROM waslaprod_tenant;`
6. In the new tenant database: `CREATE USER waslaprod_backup FOR LOGIN waslaprod_backup; ALTER ROLE db_backupoperator ADD MEMBER waslaprod_backup;`
7. Add `<slug>.app.wasla.tr` to the certificate ([TLS certificate](#tls-certificate)) after checking that the name resolves to the server.
8. `sudo wasla-cli --operator --gate`, then open `https://<slug>.app.wasla.tr/auth/login`: it must load with a valid certificate and show the sign-in page.
9. Share the link with the restaurant. The owner fills the form; its submit activates the owner account and signs in on the panel.

An expired link is replaced with `sudo wasla-cli -- renew-pilot-invitation --registration-id <id> --valid-days 7`. A pilot is not a paid signup: it writes no billing subscription or payment, and the owner's mobile number is stored unverified.

## Yemeksepeti restaurants (WAS-328)

A restaurant connects Yemeksepeti on its own Platform connections page with its Yemeksepeti link or code. Wasla generates the Remote ID; the operator sends the details to Yemeksepeti and records the steps in Central Admin, `/admin/yemeksepeti`. The first order completes the connection. No server setting, no restart and no CLI command is needed per restaurant. The flow and its rules are in [yemeksepeti-direct.md](../integrations/yemeksepeti-direct.md#connecting-a-restaurant-was-328).

The server needs, once:

- `YemeksepetiDirect__Enabled="true"` in `/etc/wasla/wasla.env`, and `YemeksepetiDirect__PluginSecret` in `/etc/wasla/secrets.env`, as for WAS-306;
- `Platform__Yemeksepeti__PluginUsername` and `Platform__Yemeksepeti__PluginPassword` in `/etc/wasla/secrets.env`: Wasla's plugin credentials, for every restaurant. Web, Api and Worker read them. Check only that the names are there, never the values: `sudo grep -c '^Platform__Yemeksepeti__Plugin' /etc/wasla/secrets.env` prints `2`.
- `YemeksepetiDirect__PublicBaseUrl="https://api.wasla.tr/webhooks/yemeksepeti"` in `/etc/wasla/wasla.env`: the public address Wasla.Web checks once a minute for the Live Screen badge (WAS-344). The release already has this value in Web's production settings; the line is needed only for another address.

### The Yemeksepeti badge on the Live Screen (WAS-344)

The first release with WAS-344 applies the CentralDb migration `AddYemeksepetiOrderFailure` in its gate: one empty column, `YemeksepetiRestaurantLinks.LastOrderFailureAtUtc`. An older release ignores the column, so a rollback needs nothing.

After installing it, check:

- `curl -sS -o /dev/null -w '%{http_code}\n' https://api.wasla.tr/webhooks/yemeksepeti/ready`, run on the server, prints `204`. The server must reach its own public address: Web sends the same request.
- The Live Screen of a restaurant with Yemeksepeti says "Canlı", with the time of its last order, within a minute after the services start.

When it says "Bağlantı sorunu: Yemeksepeti":

- For every restaurant with Yemeksepeti: the public address does not answer. Web's log has the Error line `Wasla's public Yemeksepeti webhook address does not answer as expected` with the reason. `status 404`: the receiver is off, `YemeksepetiDirect__Enabled`. `status 502`: Wasla.Api is not running. Anything else: Nginx, the certificate or DNS.
- For one restaurant: Wasla.Api's log has the Warning line `A Yemeksepeti order was not taken` with its `TenantId`, and the reason just before it, unless the order's body could not be read at all. The next order Wasla takes clears it. Without that line, the restaurant's setup and connection name different Remote IDs, as for a connection made before WAS-328 that was not [moved](#the-release-that-brings-was-328-moving-the-test-restaurant).

### The release that brings WAS-328: moving the test restaurant

The test tenant's Yemeksepeti connection (Remote ID `wasla-test-hb-54`) was set up before WAS-328:

- its tenant is routed by `YemeksepetiDirect__Vendors__*` in `wasla.env`;
- its connection row holds the plugin credentials.

A release with WAS-328 reads neither. It routes by the CentralDb setup and reads the credentials from `secrets.env`. Move the connection in the release window, with the [Update](#update) steps and an approval for each step below:

1. Follow [Update](#update) steps 1 and 2: the archive, then the stop and the `PRE` backup.
2. While the services are stopped, add the two `Platform__Yemeksepeti__Plugin*` lines to `/etc/wasla/secrets.env`, with the values the test connection holds today (Delivery Hero's plugin credentials). Check them by name only, as above.
3. Install without starting: `sudo wasla-install-release --no-start <archive> <commit>`. Its gate applies the CentralDb migration `AddYemeksepetiRestaurantLinks`: two new tables, nothing else changed.
4. Read the plan, which writes nothing:

   ```bash
   sudo wasla-cli -- adopt-yemeksepeti-connection --slug <test-tenant-slug> --restaurant <yemeksepeti-link-or-code>
   ```

   It must name Remote ID `wasla-test-hb-54` and the test restaurant's Yemeksepeti code. The setup is `Connected` when orders are stored, with the first one's time; otherwise `AwaitingFirstOrder`. `Stored credentials: cleared`. It prints no credential.
5. Apply it: the same command with `--apply`. Run it again without `--apply`: the plan now says `exists already` and `Stored credentials: none`.
6. Remove the `YemeksepetiDirect__Vendors__*` lines from `/etc/wasla/wasla.env`. Nothing reads them any more.
7. Start the services: `sudo systemctl start wasla-web wasla-api wasla-worker`, and wait for `/health/ready`.
8. Verify:
   - Without the middleware token, `POST https://api.wasla.tr/webhooks/yemeksepeti/order/wasla-test-hb-54` answers 401.
   - `/admin/yemeksepeti` lists the test restaurant as "Hazır", or "Sipariş bekleniyor" before its first order.
   - The test tenant's Platform connections list shows Yemeksepeti with its state and no store id.
   - Accept and reject are checked only with a real test order and the owner's approval.

**Going back.** The release before WAS-328 needs the `Vendors` lines and the credentials in the connection row. The migration of step 3 also stops it from starting ([Update](#update): `migration-status --require-current`). So going back means:

- restoring the `PRE` backups of step 1 ([Restore](#restore)), which also hold the credentials;
- and putting the `Vendors` lines back in `wasla.env`.

The `Platform__Yemeksepeti__Plugin*` lines may stay: the older release does not read them.

## TLS certificate

The DNS provider has no API for DNS-01 validation, so the certificate is issued over HTTP-01 from `/var/www/letsencrypt` and names each host: `wasla.tr`, `www.wasla.tr`, `app.wasla.tr` and every tenant host. Issue, or extend for a new tenant, with the full list:

```bash
sudo certbot certonly --webroot -w /var/www/letsencrypt --cert-name wasla.tr -d wasla.tr -d www.wasla.tr -d app.wasla.tr -d <slug>.app.wasla.tr --deploy-hook "systemctl reload nginx"
```

Renewal runs from the certbot timer and reloads Nginx. Unknown tenant names under `app.wasla.tr` are not on the certificate, so browsers show a certificate error instead of the tenant-not-found page. Moving DNS to a provider with an API and a `*.app.wasla.tr` wildcard removes the per-tenant step.

## Order page site

Optional (WAS-429). It moves the restaurants' order pages from `https://{slug}.app.wasla.tr/order` to `https://{slug}.wasla.tr`. Without it, and without the setting in step 4, nothing changes. Do the steps in this order: once the setting is on, every old link leads to the new name, so the name must already answer with a valid certificate.

1. **DNS.** Add an `A` record `*.wasla.tr` to the server. It answers only for names without a record of their own: `wasla.tr`, `www`, `app`, `*.app`, `api` and the mail and verification records keep theirs. Check `mail.wasla.tr` and the MX record before and after.
2. **HTTP site.** Install `deploy/linux/nginx/wasla-order-pages-http.conf` as `/etc/nginx/sites-available/wasla-order-pages-http`, enable it, run `sudo nginx -t` and reload. Check that `http://wasla.tr`, `http://app.wasla.tr`, a tenant host and `http://api.wasla.tr` still answer as before.
3. **Certificate**, separate from the panel's:
   - With a DNS provider that has an API for certbot, one wildcard for every restaurant:

     ```bash
     sudo certbot certonly --dns-<provider> --cert-name order-pages.wasla.tr -d "*.wasla.tr" --deploy-hook "systemctl reload nginx"
     ```

     A wildcard covers one label, so it includes neither `wasla.tr` nor `*.app.wasla.tr`, which stay on the panel's certificate. A wildcard issued with a hand-made TXT record (`--manual`) does not renew by itself; do not use it.
   - Without one, as on today's server, name each restaurant that has a page. A new restaurant is added with the full list before its page is published:

     ```bash
     sudo certbot certonly --webroot -w /var/www/letsencrypt --cert-name order-pages.wasla.tr -d <slug>.wasla.tr --deploy-hook "systemctl reload nginx"
     ```

     A restaurant that is missing here gets a certificate error on its page **and** on its old link, because the setting of step 4 is for all of them.

   Then `sudo certbot renew --cert-name order-pages.wasla.tr --dry-run`, install `deploy/linux/nginx/wasla-order-pages-https.conf` in the same way, `sudo nginx -t`, reload. `https://<slug>.wasla.tr` now answers with tenant-not-found and a valid certificate.
4. **Setting.** In `/etc/wasla/wasla.env` add `Wasla__TenantOnboarding__OrderPageBaseDomain="wasla.tr"` and restart Web. Api reads the same file and only checks the value.
5. **Check.** `https://<slug>.wasla.tr` shows the order page; `https://<slug>.app.wasla.tr/order` leads there; `https://<slug>.wasla.tr/auth/login` and `/admin` are 404; the panel still opens at `https://<slug>.app.wasla.tr`; `https://nobody.wasla.tr` leads to tenant-not-found (or a certificate error without the wildcard); the setup page and its QR code show the new address.

**Going back.** Remove the line and restart Web: the pages are at `/order` again. Addresses and QR codes restaurants shared in the meantime then lead nowhere, so this is only for the first hours.

## Provider webhook site

Public ingress for provider callbacks is `https://api.wasla.tr/webhooks/{provider}/...`. That path is also the
receiver's route in Wasla.Api, so Nginx forwards the request URI unchanged to `http://127.0.0.1:5201` (`proxy_pass`
without a URI). Install the site file only with a release whose receivers are under `/webhooks/`. The Yemeksepeti
plugin's base URL itself, exactly `/webhooks/yemeksepeti`, is answered by Nginx for a reachability check: `GET` and
`HEAD` get 200 with a plain `OK` (`HEAD` without a body), any other method 405; the routes below it go to the Api.
`/courier/v1/` goes to the Api too, for the couriers' phone app ([courier-app-api.md](../orders/courier-app-api.md),
WAS-428), with bodies up to 16 KB. Without a phone's token, `GET /courier/v1/packages` answers 403 `app_too_old`, and
with the header `X-Courier-App-Version: 1.0.0` 401 `not_connected`.
Other HTTPS paths receive a plain 404. The HTTP site serves the ACME challenge and returns 404 for other requests. The proxy allows bodies up to
1 MiB, and each receiver applies its own limit. The Trendyol GO receiver takes up to 1 MiB too. In Development use
`api.wasla.local` for a local reverse proxy with a trusted development certificate. API tests can call the internal
routes directly.

Install the two site files during the approved server window. The existing panel and tenant certificate
(`wasla.tr`) and sites have their own files.

1. Confirm that the DNS records for `api.wasla.tr` point to this server and check `nginx -T` for an existing
   server block for that host. From the extracted release, install
   `deploy/linux/nginx/wasla-webhooks-http.conf` as `/etc/nginx/sites-available/wasla-webhooks-http`.
   Enable its symlink under `sites-enabled`, then run `sudo nginx -t` and reload Nginx.
2. Issue the separate certificate, then verify that the certbot timer is active and the certificate passes a
   renewal dry run.

   ```bash
   sudo certbot certonly --webroot -w /var/www/letsencrypt --cert-name api.wasla.tr -d api.wasla.tr --deploy-hook "systemctl reload nginx"
   sudo certbot renew --cert-name api.wasla.tr --dry-run
   ```

3. Install `deploy/linux/nginx/wasla-webhooks-https.conf` as `/etc/nginx/sites-available/wasla-webhooks-https`
   and enable its symlink. Check `sudo nginx -t` before reloading. Record the active site files and renewal
   result in the release ticket.
4. Verify HTTPS with normal certificate validation. `GET https://api.wasla.tr/webhooks/yemeksepeti` answers 200
   `OK` and `HEAD` 200 without a body, both without an `X-Trace-Id` (Nginx answers), and `POST` to the same path
   405. Until the Yemeksepeti receiver (WAS-306) ships, `POST /webhooks/yemeksepeti/order/<remote-id>` answers the
   Api's 404 with no redirect. With a release that has it, an unauthenticated
   `POST /webhooks/yemeksepeti/order/<remote-id>` answers 401 (404 while `YemeksepetiDirect:Enabled` is false); never
   a redirect or a 200. With a release that has WAS-344, `GET /webhooks/yemeksepeti/ready` answers 204 (404 while it is off). Check the plain 404 on `/`, `/health/ready` and `/api/webhooks/trendyol-go/meal/created`,
   and check that the panel and a tenant login page still open.
5. For Trendyol GO, move the test shop's integrator as in [Moving the Trendyol GO pilot receiver](#moving-the-trendyol-go-pilot-receiver).

To remove public webhook ingress, disable the webhook HTTPS symlink, run `sudo nginx -t` and reload.
Keep the HTTP challenge site enabled while managing renewal for the certificate. Coordinate the provider change
before disabling ingress for any integrator that is accepting deliveries.

### The release that processes Trendyol GO webhook events (WAS-175)

The first release with step 2 of [the design](../integrations/provider-webhooks.md#trendyol-go-meal-webhook-for-every-restaurant-was-175) takes the stage pilot's own receiver and processor out. **Nothing has to change for the services to start**, and polling is untouched. Its gate applies the CentralDb migration `AddTrendyolGoWebhook` (two new tables) and no tenant migration for this feature.

In `/etc/wasla/wasla.env`, while the services are stopped:

| Lines | Do |
| --- | --- |
| `TrendyolGoMealWebhookPilot__PlatformConnectionId`, `__SellerId`, `__StoreId`, `__ProviderApiBaseUrl` | **Keep them exactly.** They hold the test shop on the stage API. Without the last one, polling would send the stage seller's credentials to the production API |
| `TrendyolGoMealWebhookPilot__TenantId`, `__ReceiverBaseUrl` | Delete them. Nothing reads them since the registration command (step 3); a forgotten line stops nothing |
| `TrendyolGoMealWebhookPilot__Enabled`, `__HeaderName`, `__SecretSha256`, `__MaxBodyBytes` | Delete them, after noting the `SecretSha256` value in the release ticket (a hash, not the secret; the step below uses it). Nothing reads these lines any more, so a forgotten one stops nothing |

After the start, without any new line, the webhook is off: `POST https://api.wasla.tr/webhooks/trendyol-go/meal/created` answers 404 (it answered 401 while the pilot was on), and the stage integrator's events are refused. The test shop's orders still come by polling. Trendyol GO may switch off a stage integrator that is refused for some time; `meal-webhook-registration --stage` tells, and `--enable` turns it on again.

**To take the test shop's stage events again**, as its own step with its own approval, add these two lines and restart Api and Worker. This switches the webhook on for every restaurant, but only sellers of a registration send events, and until [the live registration](#registering-the-trendyol-go-webhook-was-175) that is the stage seller alone:

```text
TrendyolGoMealWebhook__Enabled="true"
TrendyolGoMealWebhook__SecretSha256__0="<the noted value>"
```

Then the address answers 401 without the secret, the Worker's log says `Trendyol GO Meal webhook events are processed` and `Trendyol GO webhook routes are kept current`, and a test order shows up in `meal-webhook-inbox` ([Trying a webhook on stage](../integrations/trendyol-go-meal-webhook-stage-pilot.md#trying-a-webhook-on-stage)). To switch it off again, set `Enabled` to `"false"` and restart both.

### Registering the Trendyol GO webhook (WAS-175)

The webhook reaches every restaurant through one live registration at Trendyol GO. It is made once; afterwards only its sellers change. **Every step that asks Trendyol GO something needs the owner's yes**, and polling brings the orders at every moment, whatever happens here. The command never prints a key, a token or a secret ([cli.md](cli.md#trendyol-go-webhook)).

These steps were tried against a fake Trendyol GO only, not on the server and not against the real one.

**Before.** A release with the command is installed, `https://api.wasla.tr/webhooks/trendyol-go/meal` reaches the Api, and the first restaurant has its active Trendyol GO connection. For the whole procedure, with the chosen name (letters and digits only):

```bash
reg() { sudo wasla-cli -- meal-webhook-registration --name <name> --token-file /var/lib/wasla/trendyol-go/live.token "$@"; }
```

1. **The test shop's stage registration goes off and stays off while the live one is on**: the same command with `--stage --disable` and that registration's own name and token file. There is one place for the secret in use and one for the next, not for two registrations.
2. **A header secret**, in a folder only the `wasla` account can read. The second line prints its SHA-256:

   ```bash
   sudo install -d -o wasla -g wasla -m 0700 /var/lib/wasla/trendyol-go
   sudo wasla-cli -- meal-webhook-registration --new-secret /var/lib/wasla/trendyol-go/live.secret
   ```

3. **Wasla's side on.** In `/etc/wasla/wasla.env`, in place of the stage registration's hash, then restart Api and Worker:

   ```text
   TrendyolGoMealWebhook__Enabled="true"
   TrendyolGoMealWebhook__SecretSha256__0="<the printed value>"
   TrendyolGoMealWebhook__PublicBaseUrl="https://api.wasla.tr/webhooks/trendyol-go/meal"
   ```

   `POST https://api.wasla.tr/webhooks/trendyol-go/meal/created` answers 401, and the Worker logs `Trendyol GO webhook routes are kept current`. A minute later the command knows the sellers.
4. **The text for Trendyol GO:** `reg --print-request <slug of the first restaurant>`. It holds no secret, so it may go by ordinary mail. Ask them to make the registration from the seller number alone. If they need the key, it does not go through Wasla or by mail: the restaurant gives it to them through its own Trendyol panel, and renews it afterwards on the panel and in Wasla.
5. **Their answer holds the registration's token.** Store it without showing it, and replace it at once:

   ```bash
   read -rs token && printf %s "$token" | sudo sh -c 'umask 077; cat > /var/lib/wasla/trendyol-go/live.token; chown wasla:wasla /var/lib/wasla/trendyol-go/live.token'; unset token
   reg --refresh-token
   ```

6. **The real secret:** `reg --send-secret /var/lib/wasla/trendyol-go/live.secret`. It sends address, timeout, events and secret, shows what Trendyol GO then reports, and deletes the file. Without an answer the file stays: run it again. Until this step the registration holds the placeholder, and `--enable` refuses it.
7. **The sellers:** `reg` prints what is to be added and removed. Read it, then `reg --apply`, then `reg` again: only `OFF` may be left.
8. **On:** `reg --enable`, then `reg` exits 0.
9. **The first real order** appears in `sudo wasla-cli -- meal-webhook-inbox` within seconds as `created`, and ends as Processed with `Reconciled` (or `AlreadyKnown` when polling was faster). No event although orders arrive: look for 401 answers in the Api's log, which mean that step 3 or 6 was missed.

**Going back:** `reg --disable`. To stop Wasla's side as well, set `Enabled` to `"false"` afterwards and restart both.

**Later:**

| When | Do |
| --- | --- |
| A restaurant connected Trendyol GO or left | `reg`, read it, `reg --apply`. Until then a new one gets its orders by polling, and the events of one that left are answered and not used |
| `reg` says `OFF` | Trendyol GO does not say who switched it off. Check that the address answers 401, then `reg --enable`. Events of at most one day come again and do no harm |
| A seller was NOT added | The line gives the reason. A refused key is the restaurant's: it enters the current one in Wasla. The others are added meanwhile |
| The last restaurant left | Its seller stays, because without one Trendyol GO switches the registration off. `reg --disable` |
| The header secret changes | `--new-secret <new file>`, put the hash at `SecretSha256__1`, restart Api and Worker, `reg --send-secret <that file>`. After the next event, move the hash to `__0`, delete `__1`, restart |
| `reg` answers 401 | The token is not the current one, for example because `--refresh-token` got no answer. Trendyol GO gives out a new one; store it as in step 5 |

**For an alarm** (WAS-29), `reg` without an action changes nothing. Its exit code is 0 when the registration is on and as wanted, 3 when something differs or it is off, and anything else (2, 1) when it could not be read.

### Moving the Trendyol GO pilot receiver

The pilot's integrator was registered with `https://app.wasla.tr/api/webhooks/trendyol-go/meal`, served by a location
added by hand to the panel site, and Phase A of WAS-305 installed the webhook site with an extra block that answers
404 for `/webhooks/trendyol-go`. The move to `https://api.wasla.tr/webhooks/trendyol-go/meal` goes in two steps, each
with its own approval. The [pilot document](../integrations/trendyol-go-meal-webhook-stage-pilot.md#moving-the-receiver-to-apiwaslatr-was-305)
has the operator commands. `meal-webhook-integrator` below is that release's command; since step 3 of WAS-175 it is
`meal-webhook-registration --stage`, and the address is `TrendyolGoMealWebhook__PublicBaseUrl`.

**In the release window**, with the first release whose Trendyol GO route is `/webhooks/trendyol-go/meal`:

1. Before the change, record `sha256sum` of `/etc/nginx/sites-available/wasla-https` and
   `/etc/nginx/sites-available/wasla-webhooks-https`, copy both to `/root/`, and record the pilot's
   `ReceiverBaseUrl` line. `diff` each live file against the repository file of the release that serves: the only
   expected differences are the hand-added location and the Phase A block.
2. While Web, Api and Worker are stopped, set
   `TrendyolGoMealWebhookPilot__ReceiverBaseUrl="https://api.wasla.tr/webhooks/trendyol-go/meal"` in
   `/etc/wasla/wasla.env`.
3. While they are still stopped, install the release's `wasla-https.conf` and `wasla-webhooks-https.conf` over the
   two site files. This replaces the hand-added location with the transition location, which forwards the registered
   URL to `/webhooks/trendyol-go/meal/` without a redirect, and removes the Phase A block, so the webhook site
   forwards Trendyol GO too. Run `sudo nginx -t` and reload.
4. After the services are ready, check without the header secret: `POST https://api.wasla.tr/webhooks/trendyol-go/meal/created`
   and `POST https://app.wasla.tr/api/webhooks/trendyol-go/meal/created` each answer 401 with an `X-Trace-Id` and no
   `Location`, and the Api logs `HTTP POST /webhooks/trendyol-go/meal/created responded 401` with that trace id for
   both. Repeat the webhook site checks of step 4 above, and check that the panel and `tgo-test` login still open.
   `meal-webhook-integrator --action show` exits 3 with the registered base URL as its only difference.

**After the window**, with the provider approval: `--new-secret`, `SecretSha256` and a restart of Api and Worker,
`--send-secret`, `--test-order`. The `created` request must appear in `/var/log/nginx/access.log` (the webhook site has no log file of
its own) and not in `/var/log/nginx/wasla.access.log`.

**Going back.**

- Registration only, while the transition location exists: set `PublicBaseUrl` to
  `https://app.wasla.tr/api/webhooks/trendyol-go/meal`, then `--new-secret`, its hash and a restart of Api and Worker,
  `--send-secret`.
- To the release before the move: first return the registration as above, because that release cannot change one.
  Then, while the services are stopped, restore the two site files from `/root/`, `sudo nginx -t`, reload, and
  restore the previous `ReceiverBaseUrl` line before that release starts. Keep the latest `SecretSha256`.

Remove the transition location and the transition path in the code only after a test order has arrived through
`api.wasla.tr`, with their own approval.

## Update

1. On a workstation, from the exact commit merged into `master`: `pwsh deploy/linux/publish-release.ps1 -Commit <sha>` (a detached worktree, so local changes never reach the archive). On Windows it also runs in Windows PowerShell 5.1 (`powershell -File deploy/linux/publish-release.ps1 -Commit <sha>`), from any shell including Git Bash: the archive is always written with the Windows `tar.exe` (`%SystemRoot%\System32`), never with a GNU `tar` that comes first on `PATH`. Copy `artifacts/release/wasla-<sha>.tar.gz` to the server and compare its SHA-256. Write the full 40-character commit into the release ticket.
2. **Stop the services, then take the `PRE` backup.** Web, Api and the Worker are stopped before the backup and stay stopped until step 3 starts the new release, so the backup holds everything they wrote.
   1. `sudo systemctl stop wasla-worker wasla-api wasla-web`. `systemctl is-active wasla-web wasla-api wasla-worker` must print `inactive` three times. Start none of them again before step 3.
   2. `sudo wasla-backup PRE-<short-sha>`. It must exit 0 and print `backed up and verified <n> database(s)`. Copy its whole output into the release ticket: one `ok` line per database, with the full path of its file, and the time stamp `<yyyymmdd>_<hhmmss>` (server time) that ends every file name of that run. The label alone does not identify a backup: a second run with the same label writes other files, with another time stamp. At the floor's first install, the floor and status records are written next, after this backup and before step 3 ([The floor release](#the-floor-release)).
   3. **When the backup fails, do not install.** Write no record, and start the release that served before: `sudo systemctl start wasla-web wasla-api wasla-worker`, then wait for `/health/ready`. The failed run leaves the files of the databases it did back up, with the same label. Record them in the ticket as failed; they are never restored.

   This order was run in a container drill on 2026-12-15, with SQL Server 2025 Express. It has not been run on the production server.
   - After the stop, Web and Api answered nothing.
   - 30 seconds after the backup the services were still inactive, without a restart, and no row had changed before the install.
   - The script's own stop found them stopped.
   - A backup that failed for one tenant database wrote no record, and `94acc764` started again.
3. `sudo wasla-install-release <archive> <sha>`. It extracts the release beside the others, stops the services, which step 2 has already stopped, and runs the gate with the new release's CLI. Only after the gate has passed does it create `/opt/wasla/releases/<sha>`, switch `current` and start the services, waiting for `/health/ready`.
   - **A failed gate** leaves the services stopped, `current` unchanged and no release directory ([deployment.md](deployment.md#release-order-migrate-every-database-first)).
     - Migrations that already ran stay applied, in CentralDb and in every tenant the gate reached.
     - Fix the failed database, then run the same command again, with the same archive and commit. The gate applies only what is still pending, and the command then continues as above (WAS-278).
   - **A stop after the gate has passed**, such as a killed session, can leave `/opt/wasla/releases/<sha>` in place while `current` still names the previous release and the services are stopped. The same command then refuses with `already exists`. Never remove the directory to run it again. Finish the switch with the services still stopped. `<sha>` is the full commit, copied from the release ticket. Switch only after checks 1 to 3 have passed, and save their output in the ticket:
     1. **The three services are stopped:** `systemctl is-active wasla-web wasla-api wasla-worker` prints `inactive` three times. Stop a service that prints anything else (`sudo systemctl stop <unit>`, then `sudo systemctl reset-failed <unit>` if it prints `failed`), and check again.
     2. **The directory holds the release in the ticket:** `sudo grep -x 'commit=<sha>' /opt/wasla/releases/<sha>/RELEASE` prints that line. If it prints nothing, do not switch.
     3. **Its schema is complete:** `sudo wasla-cli --release /opt/wasla/releases/<sha> -- migration-status --require-current` exits 0. It migrates nothing. If it fails, do not switch.
     4. Switch as the script does. `<previous commit>` is the release that `current` names before the switch:

        ```bash
        sudo sh -c 'printf "%s\n" <previous commit> > /opt/wasla/previous-release'
        sudo ln -sfn releases/<sha> /opt/wasla/current.new
        sudo mv -T /opt/wasla/current.new /opt/wasla/current
        ```

     5. `readlink -e /opt/wasla/current` names `/opt/wasla/releases/<sha>`, and check 1 still prints `inactive` three times. Continue as the install would have: start them with `sudo systemctl start wasla-web wasla-api wasla-worker` and wait for `/health/ready`, or, as `--no-start` does, leave them stopped for the steps that come before the start.

     `sudo wasla-rollback <sha>` switches the same way but starts the services at once. Record the stop and the switch in the release ticket. These steps were run in a container drill on 2026-12-02, once after a stop before the script writes `previous-release` and once after a stop before it renames `current.new` to `current`. Both times the services stayed stopped. They have not been run on the production server.
   - **Whether the previous release can start again** is decided by its own check: `sudo wasla-cli -- migration-status --require-current`, with the CLI of the release `current` names.
     - The check exits 0 only while none of the new release's migrations is applied. Then start it: `sudo systemctl start wasla-web wasla-api wasla-worker`.
     - **Once it serves again, the `PRE` backup no longer holds everything.** What it writes from then on, such as new and accepted orders, is in no backup yet, and a return to that `PRE` after a later stop would lose it. Record the start in the release ticket. Before the command runs again, stop the services and take a new backup as in step 2, while this check still exits 0, and copy its whole output into the ticket. A return after the next run restores that backup's files, never an older backup's ([The floor release](#the-floor-release)).
     - When the check reports migrations unknown to that build, the previous release cannot start. Finish forward as above, or restore the pre-release backups ([Restore](#restore)).
   - **The script that runs is the one in `/opt/wasla/bin`**, installed by the host setup, not the one in the archive. When a release changes `deploy/linux/bin/wasla-install-release`, install that one file from the archive before this step (see [Installing one operator script from an archive](#installing-one-operator-script-from-an-archive)).
4. Verify, then read the logs for a few minutes.
5. Record the commit and the UTC time of the install in the release ticket ([Release history](#release-history)).

### Installing one operator script from an archive

Install just that one file. `wasla-install-host` would install it too, but it also reinstalls every other operator script, the unit files and the Nginx site files, and would replace any change made to them on the server.

```bash
dir=$(mktemp -d)
tar -xzf <archive> -C "$dir" ./deploy/linux/bin/wasla-install-release
sudo install -o root -g root -m 0755 "$dir/deploy/linux/bin/wasla-install-release" /opt/wasla/bin/wasla-install-release
rm -rf -- "$dir"
```

## Rollback

```bash
sudo wasla-rollback <commit>   # to any installed release: the full 40-character commit
sudo wasla-rollback            # to /opt/wasla/previous-release
```

**Pass the full commit.** The script accepts only a full 40-character commit in lowercase hexadecimal, as in `/opt/wasla/releases/` and the release ticket. It refuses an abbreviated commit (`no target release: pass a commit SHA or record one in previous-release.`, exit 2), and a commit with no installed release (`release <commit> is not installed.`, exit 2). Copy the commit from the release ticket.

**Name the target after a failed install.** Without an argument the script takes `/opt/wasla/previous-release`, which `wasla-install-release` writes only after its gate has passed. After a failed or stopped install the file still names the release that came before the running one, not the running one. Never run `wasla-rollback` without an argument then.

**A target that is already current is refused.** `release <commit> is already current.` (exit 2): the script stops nothing and switches nothing, and `current`, `previous-release` and the services stay as they were. The refusals of an abbreviated commit and of the current release were run in a container drill on 2026-12-15 (SQL Server 2025 Express), as was the argument-less target after a stopped install. They have not been run on the production server.

It switches `current` back and restarts the services. **It does not roll back database migrations.** Each unit runs the target release's `migration-status --require-current` before it starts, so a release older than the applied schema refuses to start (unknown migrations). Then either keep the target and restore the pre-release backups ([Restore](#restore)), or switch forward again (`sudo wasla-rollback <newer commit>`). Never remove that check to make an old release start. Record the target commit and the UTC time in the release ticket ([Release history](#release-history)).

**When a service does not start**, `wasla-rollback` exits 1 after it has switched: `current` names the target and `previous-release` the release it left. The services keep retrying their start (`Restart=on-failure`, about every 12 seconds in the drill) until systemd's start limit ends the retries with `Start request repeated too quickly` in the journal, and the backup timer keeps running. Before any backup is restored, [Restore](#restore) stops the services and, in cases 2 and 3, holds them: a service that is still retrying starts by itself as soon as the restored schema matches the target, before any restore check. A service stopped by its start limit refuses `systemctl start`, even after `systemctl stop`, until `sudo systemctl reset-failed <unit>`, and `systemctl` then reports only its last failure.

After the first assignment other than Orders, the rollback targets and the backups that may be restored are narrower: see [Product floor and restore reconciliation](#product-floor-and-restore-reconciliation-was-236).

## Backups and restore

`wasla-backup` takes a full backup with `CHECKSUM` of `WaslaProd_Central` and every database owned by `waslaprod_tenant`, verifies each with `RESTORE VERIFYONLY`, and deletes its nightly files older than 14 days. A failure leaves `wasla-backup.service` failed (`systemctl --failed`). SQL Server Express has no Agent and no backup compression, hence a systemd timer (03:30) and plain `.bak` files.

**Backups hold the personal data of the people who ordered,** also after Wasla removed it from the database (WAS-369). A nightly file is gone after 14 days. A backup taken by hand (`PRE-*`, also one moved to `pre-floor/`) is deleted by nothing, so **delete it by hand at the latest 30 days after it was taken** (owner's decision of 2026-12-27). Look once a week: `sudo find /var/opt/mssql/backup/wasla-prod -name '*.bak' -mtime +22` lists every file that reaches 30 days before the next look. Check that no running release or restore needs one of them, then delete them. A restored backup brings removed data back; the next night removes it again while the removal is on.

**The backups are local.** They do not survive the loss of the server. Encrypted off-site copies and a restore drill are still open (WAS-79).

Every restore of CentralDb or of a tenant database follows [Restore](#restore). Its case decides whether the units are held and what is checked before they start.

## Removing order customer data (WAS-369)

The rule is in [lifecycle.md](../orders/lifecycle.md#customer-data-is-removed-30-days-after-the-end-was-369). The removal is final and off by default. Before it is turned on in production, in this order:

1. **The legal look** at the 30 days and at what a restaurant has to keep itself is done.
2. **The databases are ready.** The release with `AddOrderCustomerDataRemovedAt` is installed, and the database of each inactive restaurant is migrated: `sudo wasla-cli -- migrate-tenant --slug <slug> --include-inactive`.
3. **Count:** `sudo wasla-cli -- count-order-customer-data`. It changes nothing. Every restaurant must be counted (exit 0). Give the numbers to the owner, with the orders that never ended apart.
4. **Back up:** `sudo wasla-backup PRE-CUSTOMER-DATA`. It must exit 0. It follows the 30-day rule of [Backups and restore](#backups-and-restore) like every backup taken by hand.
5. **The owner's yes,** for the numbers of step 3.
6. Set `OrderCustomerDataRemoval__Enabled="true"` in `/etc/wasla/wasla.env` and restart `wasla-worker`. Its log names the next run; the first removal is at the next 05:00 Turkey time, not at the restart.
7. The next morning read the Worker's `Order customer data removal finished` line ([observability.md](observability.md#removal-of-order-customer-data-was-369)) and count again.

To stop it, set the value to `false` and restart the Worker. What was removed does not come back.

## Product floor and restore reconciliation (WAS-236)

A tenant assigned to anything but Orders ([Product assignment](../architecture/tenancy.md#product-assignment-was-235)) must not be processed by Wasla Orders again. Two things could make Orders process it: a release that predates WAS-235, which treats every active tenant as its own, or a restore that brings back an older assignment.

### The floor release

- The floor is the first production release whose commit contains WAS-235, the `dev` merge `530e2ccde3d0f77739489991aff263da02b0657b`. That merge adds the CentralDb migration `20261125185955_AddTenantProduct`. A commit is the floor or later when `git merge-base --is-ancestor 530e2ccde3d0f77739489991aff263da02b0657b <commit>` succeeds.
- When the floor is installed for the first time, and only then, between [Update](#update) step 2 and step 3:
  - check that it is the first time: the [release history](#release-history) names no earlier install of the floor or of a later release, the release ticket names no floor, and neither `/opt/wasla/product-floor` nor `/opt/wasla/product-assignment-status` exists. If any of them says otherwise, write neither record and note the conflict in the ticket;
  - once `PRE-<short-sha>` has been backed up and verified (Update step 2), record its commit in the release ticket and on the server: `sudo sh -c 'set -C; echo <commit> > /opt/wasla/product-floor'` (`set -C` refuses to overwrite an existing file). When the backup failed, write neither record and do not install, and start the services again ([Update](#update) step 2);
  - right after it, start the status record with `none` ([Assignment records](#assignment-records));
  - then install (Update step 3). Once the install has completed, check that `/opt/wasla/releases/<commit>/RELEASE` names the commit, and that `__EFMigrationsHistory` in `WaslaProd_Central` holds `20261125185955_AddTenantProduct`.
- **That run of `wasla-install-release` is the floor's first install, also when it stops part-way.** Record the stop in the release ticket as an entry of its own, before anything else runs: the commit, the UTC time, where it stopped, which of the release's migrations each database holds, whether `/opt/wasla/releases/<commit>` exists and what `current` names. That entry never says the floor was installed. Running the same command again, or finishing the switch ([Update](#update) step 3), continues the same first install and writes neither record again. The install entry ([Update](#update) step 5) follows once the install has completed.
- **A return to `PRE-<short-sha>` after that stop** is [case 2](#case-2-no-assignment-other-than-orders-was-ever-made) only when all of these hold:
  - `PRE-<short-sha>` was backed up and verified before the records were written, and the release ticket holds the full list of its files and their time stamp ([Update](#update) step 2). Every listed file still exists with the listed size. **When the release older than the floor served again after an earlier run of this first install**, the backup is instead the `PRE-<short-sha>` taken last before the run that stopped, after that release had served ([Update](#update) step 3). It was taken while that release's check exited 0, and the ticket holds its list in the same way. The backup taken before the records holds nothing that release wrote since;
  - `/opt/wasla/product-floor` names the stopped commit, and the status record says `none since <that commit> <time>`, the same line on the server and in the release ticket;
  - the [release history](#release-history) is trusted and names the stopped run as the floor's first install.

  The restore then restores exactly the listed files ([Held restore](#held-restore-cases-2-and-3) step 6), and the release older than the floor serves again only as [case 2](#case-2-no-assignment-other-than-orders-was-ever-made) step 2 allows. Otherwise the restore is case 3, which stops before anything is restored while `current` names a release older than the floor: the way out is forward. The return to `PRE-<short-sha>` after a first install that stopped with migrations partly applied was run in a container drill on 2026-12-02, not on the production server.

  **A second run after the older release served again** was run in a container drill on 2026-12-15, with SQL Server 2025 Express. It has not been run on the production server.
  - **Run 1** of the first install of `8826f937` stopped before its gate. `94acc764` served again, and wrote five orders, one accepted order and one Print Bridge device.
  - **A second `PRE-8826f93`** was taken while the `94acc764` check exited 0. It wrote three new files with another time stamp, and the records stayed as written before run 1.
  - **Run 2** stopped with migrations partly applied. The held restore from the second backup, as case 2, kept everything `94acc764` had written. The first backup, restored beside it, held none of it.
  - **Run 3**, after a third backup, completed.
  - **The same sequence, with the services stopped before each backup** as [Update](#update) step 2 orders it, was run with run 2 completing. It kept everything `94acc764` had written.
- A later install, a reinstall of the floor or a rollback to it writes neither record again. A rebuilt server gets the floor commit back from the ticket, and the status record only as [Assignment records](#assignment-records) allows.
- The floor runs with every tenant still on Orders before the first assignment other than Orders.

### Allowed versions, rollback targets and backups

| | Until the first assignment other than Orders | From then on |
|---|---|---|
| Releases that may run | Any release the migration gate accepts | The floor and later releases only |
| Rollback target | As in [Rollback](#rollback) | A release that is the floor or later. If the gate refuses it, fix forward, or restore backups taken at or after the floor and reconcile ([Restore](#restore)) |
| Backups that may be restored | Any, followed by the gate | Only backups whose CentralDb holds `AddTenantProduct`. The `PRE-<floor>` backup and every older backup are prohibited |

- **The gate already stops older releases.** Every unit runs the current release's own `migration-status --require-current` before it starts. Every CLI older than the floor reports `AddTenantProduct` as unknown and refuses. This holds while CentralDb is at or after the floor. A pre-floor CentralDb would let an old release start again, which is why those backups are prohibited.
- **Start Web, Api and the Worker only through their units.** A DLL started by hand skips the gate and the restore hold.
- **Keep exactly one Worker** ([Topology](#topology)). No lease enforces it.

### Before the first assignment other than Orders

The cutover (WAS-240) may change an assignment for the first time only when all of these hold:

1. The floor is installed, recorded and has run with every tenant on Orders.
2. The assignment register exists and has been verified, and the status record says `assigned`, on the server and in the release ticket, before the first assignment changes ([Assignment records](#assignment-records)).
3. No release older than the floor can be selected:
   - every pre-floor `/opt/wasla/releases/<commit>` is moved to `/opt/wasla/retired-releases/`, so `wasla-rollback` reports it as not installed;
   - `/opt/wasla/previous-release` names a release that is the floor or later.
4. Every backup taken before the floor is moved out of `/var/opt/mssql/backup/wasla-prod/` into a quarantine folder there (`pre-floor/`, `mssql:mssql 0700`). `wasla-backup` deletes only its `*_FULL_*` files after 14 days, so `PRE-*` files stay until someone moves or deletes them.

### Release history

The release history is the [baseline ticket](#baseline-for-the-installs-before-was-236) for the installs made before WAS-236, followed by one release ticket for every later production install and every rollback, each naming the commit and the UTC time ([Update](#update), [Rollback](#rollback)). It lives outside the server, so a rebuilt server does not lose it. It is trusted only when the baseline has no gap, a ticket exists for every install and rollback since, and every ticket can be read. A gap, a ticket that cannot be read, or a ticket that disagrees with another ticket or with the server makes it untrusted.

#### Baseline for the installs before WAS-236

The installs made before this section existed have no release tickets. They are recorded once, in a baseline ticket, before the floor is installed.

**The baseline was recorded on 2026-11-28** in a [WAS-236 comment](https://linear.app/wasla-food/issue/WAS-236#comment-492e4308), read only, with its raw evidence attached to WAS-236. It finds no gap against the conditions in step 3 and concludes that the floor had not been installed in production as of 2026-11-28T16:22:09Z.

The baseline was recorded with these steps:

1. **Collect the existing evidence, read only**, and keep each source's output in the ticket:
   - every directory in `/opt/wasla/releases/` and `/opt/wasla/retired-releases/`, with its `RELEASE` file (`commit=`, `published_utc=`);
   - the target of `/opt/wasla/current` and the commit in `/opt/wasla/previous-release`;
   - the `PRE-<short-sha>` and other named backups in `/var/opt/mssql/backup/wasla-prod/`, with their times;
   - the release notes, tickets, pull requests and deployment messages that name a production install;
   - whether `/opt/wasla/product-floor` and `/opt/wasla/product-assignment-status` exist;
   - the `AddTenantProduct` query from [step 4 of the held restore](#held-restore-cases-2-and-3) in `WaslaProd_Central`.
2. **List every install** that any source names, with its full commit, its time when a source shows it, and the sources. For each commit, record the exit code of `git merge-base --is-ancestor 530e2ccde3d0f77739489991aff263da02b0657b <commit>`.
3. **Record the conclusion with its grounds.** The baseline confirms that the floor was never installed in production only when all of these hold:
   - every listed commit resolves to a full commit and exits 1;
   - the sources do not contradict one another: each `RELEASE` file names its directory's commit, `current` and `previous-release` name listed commits, and no backup or note names a commit missing from the list;
   - neither record file exists, and the query returns 0.

   Then write: "The floor has not been installed in production as of `<UTC time>`", with who checked and the grounds.
4. **A gap stays a gap.** Do not close it by assumption, for example that every install was built from `master`. Record what is missing. The history stays untrusted, so restores fall in case 3, until evidence closes the gap.

### Assignment records

Two records say what the assignments should be. Both live outside CentralDb and outside every backup restored with it, so a restore that rolls back CentralDb does not roll them back. Copy every change to them into the release ticket. A server restored from an image, or rebuilt, loses or rolls back the server copy.

- **The status record**, `/opt/wasla/product-assignment-status`, says whether any tenant has ever been assigned to anything but Orders.
  - `none` is decided once, at the floor's first install ([The floor release](#the-floor-release)), and written then, on the server and in the ticket: `sudo sh -c 'set -C; echo "none since <floor commit> $(date -u +%FT%TZ)" > /opt/wasla/product-assignment-status'`. `set -C` refuses to overwrite an existing record.
  - The cutover (WAS-240) writes `assigned <UTC time>` there, and in the ticket, before it changes the first assignment.
  - A rollback, a restore, a reinstall, a rebuilt server or an image restore never resets `assigned`. When either copy says `assigned`, write `assigned` into the other one too.
  - A rebuild, reinstall, rollback or restore never makes a new `none` decision. A lost server copy of the existing `none` record may be put back only when all of these can be verified:
    - the ticket holds that record, `none since <floor commit> <time>`, written at the floor's first install;
    - the [release history](#release-history) is trusted and names that first install of the same floor commit;
    - no record says `assigned`: not the ticket, not a server copy, not a server image.

    Then copy the ticket's line unchanged, with `set -C` as above, and note in the ticket where it came from. When anything is unclear, the server copy stays missing and restores fall in case 3 ([Restore](#restore)).
- **The assignment register** lists every tenant whose assignment is not Orders, with its value. WAS-165 and WAS-240 define its form and who writes it. It must exist and be verified before the first assignment other than Orders.

The restored CentralDb is what gets checked, never the reference. An expected list is never taken as empty because the restored CentralDb shows every tenant on Orders.

### Restore

Before anything else, decide which case applies, from the release history, the floor record and the status record, on the server and in the release ticket. Never decide it from the backup that is about to be restored. The operator who runs the restore does every step as root and as the SQL administrator, and records the case and each step's output in the incident or release ticket.

**Nothing runs beside a restore.** From the moment the restore starts until the migration check has completed and, in cases 2 and 3, the assignment verification has passed, nobody runs a deploy (`wasla-install-release`), a rollback (`wasla-rollback`), a product cutover or a manual migration. The restore operator runs only what the runbook allows at the current step, such as the migrations in case 2 step 2 and case 3 step 6 and the correction through the cutover procedure (WAS-240) in case 3 step 5. A rollback that belongs to the incident, as in [Rollback](#rollback), is finished before the restore starts: `wasla-rollback` has exited, also when it exited 1, and `current` names its target. The restore's checks then run with that release ([Which release runs the checks](#which-release-runs-the-checks)).

| Case | When | Procedure |
|---|---|---|
| 1. Before the floor | The trusted [release history](#release-history) confirms that the floor was never installed in production, and nothing contradicts it (below) | [Case 1](#case-1-before-the-floor) |
| 2. Floor installed, no assignment other than Orders ever made | The trusted release history names the floor's first install, `/opt/wasla/product-floor` names the same commit, and the status record says `none` both on the server and in the release ticket. After a first install of the floor that stopped part-way, only as [The floor release](#the-floor-release) allows | [Held restore](#held-restore-cases-2-and-3), then [Case 2](#case-2-no-assignment-other-than-orders-was-ever-made) |
| 3. An assignment was made, or the case is unclear | Every other state: the status record says `assigned`; the release history is untrusted; or the floor record or the status record is missing, cannot be read, or disagrees with another record or with the server | [Held restore](#held-restore-cases-2-and-3), then [Case 3](#case-3-an-assignment-was-made-or-the-case-is-unclear) |

The release history confirms case 1 only when all of these hold:

- It is trusted, and none of the commits it names is the floor or later: `git merge-base --is-ancestor 530e2ccde3d0f77739489991aff263da02b0657b <commit>` exits 1 for each. An exit code above 1, such as for an unknown commit, confirms nothing.
- `/opt/wasla/product-floor` and `/opt/wasla/product-assignment-status` do not exist, and no release ticket names a floor.
- No directory in `/opt/wasla/releases/` or `/opt/wasla/retired-releases/` is named after a commit that is the floor or later.
- When the CentralDb that the restore replaces can still be read, its `__EFMigrationsHistory` has no `20261125185955_AddTenantProduct` row. This reads the migration history, not the `Product` column.

When any of them fails or cannot be checked, the restore is case 3.

#### Which release runs the checks

The migration check and the gate of every case run with the release that serves after the restore. That is the release `current` names; after a rollback, its target ([Rollback](#rollback)). With the services stopped:

1. `readlink -e /opt/wasla/current` names `/opt/wasla/releases/<commit>`, and `<commit>` is the release the ticket says will serve.
2. The check names that release: `sudo wasla-cli --release /opt/wasla/releases/<commit> -- migration-status --require-current`. Where the case applies pending migrations, it does so with `sudo wasla-cli --operator --release /opt/wasla/releases/<commit> --gate`.
3. **No `--gate` over unknown migrations.** When the check reports `has migrations unknown to this build`, the restored databases are newer than that release. Do not run `--gate`: it runs `migrate-central` and `migrate-all-tenants` before its own check, and a release older than the floor migrates every active tenant's database, whatever its assignment. Stop: the units and the backup timer stay stopped and, in cases 2 and 3, held. Record the output in the ticket.

A check run with another release answers for that release. In the drill, after a failed rollback from `578a279c` to `94acc764` and a restore of the `PRE-578a279c` backups, the `94acc764` check exited 0, while the `578a279c` CLI listed five pending migrations and failed with `Invalid column name 'Product'`.

#### Stopping the backups

Every restore stops the backup timer first, then waits for an automatic backup that has already started to finish. A running backup is never stopped.

```bash
sudo systemctl stop wasla-backup.timer
until systemctl show -p ActiveState --value wasla-backup.service | grep -qxE 'inactive|failed'; do sleep 30; done
systemctl status --no-pager wasla-backup.service
```

Save that status in the ticket. The timer starts again only after the migration check has completed and, in cases 2 and 3, the assignment verification has passed. In cases 2 and 3 the hold also keeps it stopped across a reboot.

#### Case 1: before the floor

The existing restore and migration check apply. The `Product` column does not exist yet and is not queried. The units are not held.

1. Stop: `sudo systemctl stop wasla-worker wasla-api wasla-web`.
2. Stop the backups ([Stopping the backups](#stopping-the-backups)).
3. Restore as the SQL administrator: `RESTORE DATABASE [<db>] FROM DISK = N'<file>' WITH REPLACE, CHECKSUM;`. Restore CentralDb the same way. A tenant database restored from an older backup than CentralDb keeps working only while its schema matches.
4. Run the check before starting, with the release that serves ([Which release runs the checks](#which-release-runs-the-checks)): `sudo wasla-cli --release /opt/wasla/releases/<commit> -- migration-status --require-current`. Only when it exits 0: `sudo systemctl start wasla-web wasla-api wasla-worker`, then `sudo systemctl start wasla-backup.timer`. A service stopped by its start limit needs `sudo systemctl reset-failed <unit>` first ([Rollback](#rollback)).

#### Held restore: cases 2 and 3

1. **Hold every unit and the backup timer**, before anything is stopped. A held unit does not start: not after a reboot, not from `wasla-install-release`, `wasla-rollback`, `Restart=`, the timer or a manual `systemctl start`. The drop-ins extend the installed unit files without editing them; the hold files keep the hold on disk.

   ```bash
   sudo install -d -m 0700 /etc/wasla/hold
   for u in wasla-web.service wasla-api.service wasla-worker.service wasla-backup.service wasla-backup.timer; do
     sudo install -d -m 0755 /etc/systemd/system/$u.d
     printf '[Unit]\nAssertPathExists=!/etc/wasla/hold/%s\n' "$u" | sudo tee /etc/systemd/system/$u.d/50-restore-hold.conf >/dev/null
     sudo touch /etc/wasla/hold/$u
   done
   sudo systemctl daemon-reload
   systemctl show -p DropInPaths wasla-web.service wasla-api.service wasla-worker.service wasla-backup.service wasla-backup.timer
   ```

   Hold the POS integration host the same way once it exists. Do not use `systemctl mask`: it refuses a unit whose file `wasla-install-host` installed in `/etc/systemd/system`, and `mask --runtime` does not survive a reboot. The hold has been verified with systemd 249 in an Ubuntu 22.04 container and across a reboot of an Ubuntu 22.04.5 test VM, not on the production server ([Known gaps](#known-gaps)).
2. **Stop the services**, the Worker first: `wasla-worker` (and the POS integration host, once it exists), then `wasla-api`, then `wasla-web`. `systemctl is-active` reports `inactive` for each.
3. **Stop the backups** ([Stopping the backups](#stopping-the-backups)).
4. **Record the current state** while the databases are still readable. This is evidence of what the restore replaces; it never decides the case or the expected assignments.
   - Back up with `sudo wasla-backup PRE-RESTORE`. The script runs directly; only its unit is held.
   - In `WaslaProd_Central`, check the migration first: `SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261125185955_AddTenantProduct';`.
   - When it returns 1, save the output of `SELECT Slug, IsActive, Product FROM dbo.Tenants WHERE Product <> 1 ORDER BY Slug;`.
   - When it returns 0, or CentralDb cannot be read, write that in the ticket and run no `Product` query. A missing column shows nothing about the assignments.
5. **Check the release that serves, before anything is restored**, and save the output:
   - item 1 of [Which release runs the checks](#which-release-runs-the-checks) holds, and `/opt/wasla/releases/<commit>/RELEASE` names `commit=<commit>`;
   - `git merge-base --is-ancestor 530e2ccde3d0f77739489991aff263da02b0657b <commit>`, in a clone of the repository: 0 means the floor or later, 1 a release older than the floor.

   Any other exit code, or a check above that fails, means the release cannot be checked: stop, in both cases. **Case 3 needs the floor or later.** When `current` names an older release, stop as well. Stopping means: restore nothing, do not run `--gate`, keep the units and the backup timer held, and record why in the ticket. Case 2 continues with an older release only as [Case 2](#case-2-no-assignment-other-than-orders-was-ever-made) step 2 allows.
6. **Restore** as the SQL administrator: `RESTORE DATABASE [<db>] FROM DISK = N'<file>' WITH REPLACE, CHECKSUM;`, for CentralDb and each tenant database the incident needs. For a `PRE` backup, take each `<file>` from the list in the release ticket ([Update](#update) step 2), never by its label, and write the restored files into the ticket: a later backup with the same label can already hold the new migrations. A tenant database restored from an older backup than CentralDb keeps working only while its schema matches.
7. **Check the restored CentralDb before any migration**, and save the result: the `AddTenantProduct` query from step 4. 1 means the backup was taken at or after the floor, 0 before it.
8. **Continue with case 2 or case 3.** Every unit and the backup timer stay held until [Start after a held restore](#start-after-a-held-restore) allows them.

**No tenant migration before the assignments are verified.** `sudo wasla-cli --operator --gate` and `migrate-all-tenants` choose the tenant databases to migrate by the assignments in the restored CentralDb, so cases 2 and 3 check those assignments first.

#### Case 2: no assignment other than Orders was ever made

1. **Assignment check before any migration**, when step 7 of the held restore returned 1, so the `Product` column exists:
   - the status record still says `none`, both on the server and in the release ticket;
   - `SELECT Slug, IsActive, Product FROM dbo.Tenants WHERE Product <> 1 ORDER BY Slug;` in the restored `WaslaProd_Central` returns no row.

   When step 7 returned 0, the backup predates the floor and has no `Product` column. Check only the status record here, on the server and in the release ticket; the migrations add the column with every tenant on Orders.
2. **Migration check**, with the release that serves ([Which release runs the checks](#which-release-runs-the-checks)).

   **A release older than the floor** may serve until the first assignment other than Orders, for example after a rollback ([Allowed versions](#allowed-versions-rollback-targets-and-backups)). When the `merge-base` check in step 5 of the held restore exited 1, continue only when both of these hold:
   - step 1 verified the status record `none`, on the server and in the release ticket;
   - step 7 of the held restore returned 0, so the restored CentralDb is from before the floor.

   Otherwise stop: do not run `--gate`, keep the units and the backup timer held, and record why in the ticket.

   Then run `sudo wasla-cli --release /opt/wasla/releases/<commit> -- migration-status --require-current`. A backup taken before that release's migrations shows them as pending: apply them with `sudo wasla-cli --operator --release /opt/wasla/releases/<commit> --gate`, then run the check again. When the check reports migrations unknown to that release, do not run `--gate` ([Which release runs the checks](#which-release-runs-the-checks) item 3). The check has completed only when it exits 0. Save that output.
3. **Assignment verification**, after the check has completed: the status record still says `none`, the `Product` query from step 1 returns no row, and the completed check's output has no `Not assigned to Wasla Orders` line. Then the expected list is empty and the restored CentralDb matches it. When the release that serves is older than the floor, the restored CentralDb has no `Product` column and the check prints no such line; the status record is then the whole verification.
4. **When a row or that line appears,** the records and the database disagree. Continue with case 3, from its first check, which checks the release that serves again. A row found in step 1 leaves the tenant databases unmigrated.
5. **Start** only as [Start after a held restore](#start-after-a-held-restore) allows.

#### Case 3: an assignment was made, or the case is unclear

Web, Api, the Worker, the POS integration host and the backup timer stay held until step 8 has passed. When the register, or the cutover procedure that a difference needs, does not exist yet, the restore waits with everything held.

1. **The release that serves is the floor or later**, checked again before anything else, however case 3 was reached: from the case table, or from case 2 step 4. Repeat the checks of step 5 of the held restore and save their output. When `current` names a release older than the floor, or the release cannot be checked, stop: do not run `--gate`, keep every unit and the backup timer held, and record why in the ticket.
2. **The backup holds `AddTenantProduct`:** step 7 of the held restore, run before any migration, returned 1. A 0 means a prohibited pre-floor backup: do not migrate it; restore a backup taken at or after the floor instead.
3. **The register exists and has been verified.** Without it, wait.
4. **Compare the assignments with the register, before any tenant migration.** The `Product` query from case 2, run on the restored CentralDb, lists the same tenants with the same values as the register, in both directions. Check 2 shows that the column exists, so the comparison needs no migration.
5. **Correct a difference only through the cutover procedure (WAS-240),** never by editing `Tenants.Product`. If that procedure does not exist yet, wait. Then repeat check 4, until the assignments match.
6. **Only then, the migration check**, with the release that serves ([Which release runs the checks](#which-release-runs-the-checks)): `sudo wasla-cli --release /opt/wasla/releases/<commit> -- migration-status --require-current`. That release is the floor or later (step 1). Pending migrations are applied with `sudo wasla-cli --operator --release /opt/wasla/releases/<commit> --gate`, which in such a release migrates only the Orders databases of tenants assigned to Orders; then the check runs again. The check has completed only when it exits 0.
7. **Verify the assignments again** after the migrations: check 4 on the migrated CentralDb, and the completed check's `Not assigned to Wasla Orders` line names the same active tenants as the register.
8. **Start** only as [Start after a held restore](#start-after-a-held-restore) allows.

#### Start after a held restore

A unit starts only when both of these have passed, with their output in the ticket:

- **the migration check:** `migration-status --require-current` exited 0 on the restored databases, after every migration applied to them (case 2 step 2, case 3 step 6);
- **the assignment verification** of the case, after that check: case 2 step 3, or case 3 step 7.

Until then every unit and the backup timer stay held. Then remove each hold file just before starting its unit:

1. Web, then Api, each answering `/health/ready`, then the Worker, then the POS integration host once it exists: `sudo rm /etc/wasla/hold/wasla-web.service && sudo systemctl start wasla-web`, and so on. A service stopped by its start limit before it was held needs `sudo systemctl reset-failed <unit>` first ([Rollback](#rollback)).
2. The backups: `sudo rm /etc/wasla/hold/wasla-backup.service /etc/wasla/hold/wasla-backup.timer && sudo systemctl start wasla-backup.timer`.
3. When no hold file is left, delete the `50-restore-hold.conf` drop-ins and run `systemctl daemon-reload`.

## Verification

- `systemctl status wasla-web wasla-api wasla-worker`, `journalctl -u wasla-web -u wasla-api -u wasla-worker --since -10min`
- `curl -fsS http://127.0.0.1:5200/health/ready`, the same on 5201
- `sudo wasla-cli -- migration-status --require-current`
- `ss -tlnp`: only Nginx on 80/443 and SSH publicly; Kestrel and SQL Server on loopback or blocked by UFW (`ufw status`)
- From outside: `https://wasla.tr`, `https://www.wasla.tr` (redirect), `https://app.wasla.tr`, each tenant host, HTTP to HTTPS redirects, an unknown name under `app.wasla.tr`, sign-in for Central Admin and the tenant owner, static files and notification sounds, the SignalR hub (`/hubs/tenant-events`) upgrading to WebSocket
- The server's other sites on their own names, unchanged

## Known gaps

- Off-site backups and a restore drill (WAS-79).
- **The restore hold has been verified on test systems only (WAS-236).**
  - The drill of 2026-11-28 ran in an Ubuntu 22.04 container with systemd 249, SQL Server 2022 Express and the units installed by `wasla-install-host`:
    - a held service and the held backup timer refused `systemctl start` (`Assertion failed`);
    - `systemctl mask` refused the installed unit file;
    - removing the hold files let them start;
    - they stayed stopped across a restart of the container, which starts systemd again, not the kernel.
  - The reboot test of 2026-11-29 ([evidence on WAS-236](https://linear.app/wasla-food/issue/WAS-236#comment-e69f2852)) ran on an Ubuntu 22.04.5 Hyper-V VM with systemd 249 (249.11-0ubuntu3.23). The units from `deploy/linux/systemd` were installed unchanged, and test programs stood in for Wasla, .NET and SQL Server:
    - after `systemctl reboot` the `boot_id` changed; Web, Api, the Worker, `wasla-backup.service` and the backup timer stayed `inactive`, and `systemctl start` was still refused;
    - released in the order of [Start after a held restore](#start-after-a-held-restore), each of them started.
  - Neither test checked the VDS's systemd version or its installed unit files. Only a clean reboot was tested, not a hard reset or a power loss.
- **The assignment register does not exist yet (WAS-165, WAS-240).** The first assignment other than Orders waits for it. Until it exists, a restore that falls in case 3 keeps Web, Api, the Worker and the backup timer held ([Restore](#restore)).
- `Email:Provider` is `Log`: no email is sent (welcome, password reset, contact form notifications) until SMTP credentials are configured ([email.md](email.md): sender profiles, Google Workspace SMTP and the real delivery check). Contact form messages are still stored in CentralDb and listed in Central Admin (`/admin/contact-messages`), marked as not notified.
- Payment and billing are not implemented, so public signup stays closed; tenants are added with the CLI.
- One certificate names each tenant host (no wildcard yet).
- Worker has no health endpoint; its state is in the journal and its log files.
