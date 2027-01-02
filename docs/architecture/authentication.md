# Authentication

## Purpose and scope

This document describes Wasla cookie authentication for tenant operators and central admins: scheme/cookie contract, login/logout, password reset, API differences, and when a Web session reaches the API.

Role and policy matrices are documented in [roles-and-permissions.md](../product/roles-and-permissions.md) — this file only summarizes how schemes feed authorization.

Wasla does **not** use JWT for this auth contract.

## Canonical contract names

**Source:** `src/Wasla.Application/Security/WaslaAuthContracts.cs`

| Constant | Value |
|----------|--------|
| `TenantScheme` | `WaslaTenant` |
| `CentralAdminScheme` | `WaslaCentralAdmin` |
| `TenantCookieName` | `.Wasla.TenantAuth` |
| `CentralAdminCookieName` | `.Wasla.CentralAdminAuth` |
| `TenantIdClaim` | `TenantId` |
| `TenantSessionIdClaim` | `Wasla.TenantSessionId` |
| `CentralAdminSecurityStampClaim` | `Wasla.CentralAdminSecurityStamp` |

Web wrappers alias the same values:

- `src/Wasla.Web/Security/AuthSchemes.cs` → `AuthSchemes.Tenant` / `AuthSchemes.CentralAdmin`
- `src/Wasla.Web/Security/TenantAuthCookieNames.cs`
- `src/Wasla.Web/Security/CentralAdminAuthCookieNames.cs`

Each of these exposes only the active Wasla names; see [Cookie inventory](#cookie-inventory).

`WaslaAuthContracts.cs` is the only place these scheme and cookie names are defined; the Web cookie-name and scheme files and the API auth setup reference it.

## Scheme isolation

Current implementation keeps two independent cookie schemes:

| Audience | Scheme | Cookie | `TenantId` claim |
|----------|--------|--------|------------------|
| Tenant panel users | `WaslaTenant` | `.Wasla.TenantAuth` | Required; must match resolved tenant |
| Central admin | `WaslaCentralAdmin` | `.Wasla.CentralAdminAuth` | Not issued |

Controllers select schemes explicitly (for example `[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, ...)]` vs `AuthSchemes.CentralAdmin`). A central-admin cookie must not authorize tenant endpoints; a tenant cookie must not authorize central-admin endpoints.

## Web setup

**Source:** `src/Wasla.Web/Program.cs`

- Default authenticate/challenge scheme: tenant (`WaslaTenant`)
- Tenant cookie: HttpOnly, Path `/`, SameSite Lax, SecurePolicy Development=`SameAsRequest` / Production=`Always`. Registered by `AddWaslaTenantCookie` (`src/Wasla.Web/Security/TenantCookieAuthentication.cs`), which also attaches the per-request session check (see [Tenant session revalidation](#tenant-session-revalidation))
- Central admin cookie: same cookie flags; separate login/logout/access-denied paths under `/admin`. Registered by `AddWaslaCentralAdminCookie` (`src/Wasla.Web/Security/CentralAdminCookieAuthentication.cs`), which also attaches the per-request account check (see [Central admin session revalidation](#central-admin-session-revalidation))
- **No cookie `Domain` is set** (host-only cookies)
- Data Protection: `SetApplicationName("Wasla")`; optional `DataProtection:KeyPath` from configuration (Web has no default key folder; the API's default is described under [When a Web session reaches the API](#when-a-web-session-reaches-the-api))
- Authorization policies registered here; handler: `TenantRoleAuthorizationHandler` (`src/Wasla.Web/Security/TenantRoleRequirement.cs`)

### Tenant login / logout

**Source:** `src/Wasla.Web/Areas/Tenant/Controllers/AuthController.cs`

- Routes under `/auth`
- Validates credentials via `IAuthValidationService` against the resolved tenant
- Signs in with scheme `WaslaTenant`, after storing a new login session for the user in the tenant database (`ITenantSessionRegistry`, see [Tenant login sessions and logout](#tenant-login-sessions-and-logout)). The password login and the signup welcome link share this sign-in; if the session cannot be stored, no cookie is issued
- After `SignInAsync` succeeds, `ITenantLoginRecorder` (`TenantLoginRecorder`) stores the UTC time in `AppUsers.LastLoginAt` for that user in that tenant database. It uses one conditional `UPDATE` that only moves the value forward, so a slower concurrent login cannot overwrite a newer time, and it does not change `UpdatedAt`. If that database write fails, the login still succeeds and a warning with only the tenant id, user id and exception type is logged; cancellation and non-database errors are not swallowed. Failed or cancelled logins, the signup welcome link (`/auth/welcome`) and requests authenticated by an existing cookie do not record a login. `AuthValidationService` only checks credentials and reads only the columns it needs
- Claims include `TenantId` (value from `AuthSessionResult.TenantId`), `UserId` (also `ClaimTypes.NameIdentifier`), email, role (`ClaimTypes.Role` and `"Role"`), name, the user's security stamp (`Wasla.TenantSecurityStamp`, `WaslaAuthContracts.TenantSecurityStampClaim`) and the id of the stored login session (`Wasla.TenantSessionId`, `WaslaAuthContracts.TenantSessionIdClaim`)
- The signup welcome link (`/auth/welcome`) builds the session from the user's current row (`IAuthValidationService.GetActiveSessionAsync`): current role and stamp, and no session for a user who is inactive or gone
- Logout (`POST /auth/logout`, signed in, antiforgery token required): revokes this cookie's login session in the tenant database, then `SignOutAsync(WaslaTenant)` and expires `.Wasla.TenantAuth` only, and redirects to `/auth/login` on the same host. Other sessions of the user are kept. `GET /auth/logout` only shows the logout page with the same form. A logout that cannot complete because the tenant database fails gets the logout failure page (HTTP 503, WAS-186). Details and failure behavior: [Tenant login sessions and logout](#tenant-login-sessions-and-logout)

### Where a tenant user goes after signing in

**Source:** `src/Wasla.Web/Security/TenantLandingPages.cs` (`ITenantLandingPageResolver`, `TenantReturnUrl`), used by the tenant `AuthController`. Added in WAS-113.

The login POST, the login page opened with a session that is already valid on this host, and the signup welcome link all ask one resolver where to go. The answer is always a page the signed-in principal may open on this host:

1. **A return URL**, only when all of the following hold:
   - It is a plain path on this host (`/path` or `/path?query`). Everything else is refused: another host or scheme (`https://…`, `//host`, `/\host`, `javascript:`), backslashes, control and white-space characters, fragments, non-ASCII text, encoded slashes, backslashes and percent signs (`%2F`, `%5C`, `%25`, so double encoding), malformed escapes, dot segments, and anything under `/auth` (login, logout, Access denied), which would loop.
   - A GET for that path reaches a controller action through the application's own route matcher (the same endpoints, constraints and precedence as a real request). Unknown and POST-only paths, anonymous pages, Central Admin pages and non-MVC endpoints (hubs, health) are refused.
   - The action's own `[Authorize]` metadata, combined as the authorization middleware combines it, admits the principal for the tenant resolved for this request.

   The query string of an accepted return URL is kept unchanged.
2. **Otherwise the user's landing page:** the first of `/dashboard`, `/orders/live-display` (Live Screen) and `/orders` that the same check admits. With the current policies this is the Dashboard for Owner, Manager and Viewer (`CanViewReports`), and the Live Screen for Kitchen and Cashier. The full list is in [roles-and-permissions.md](../product/roles-and-permissions.md#landing-page-after-sign-in).
3. **A session that may open none of them** goes to `/auth/login`. Only obsolete `Staff` can reach this, and its session is rejected there, so the login form renders. The login page redirects a signed-in user only when there is a destination, so it never redirects to itself.

The resolver reads no data. It does not open another tenant's resources or disclose whether they exist. A return URL naming another tenant's order is decided by route and role alone, and that page then answers as it does for any unknown id. Endpoint authorization is unchanged: the destination still runs its own policy check when the browser opens it.

### Access denied

`GET /auth/access-denied` is where the tenant cookie scheme sends a signed-in user who lacks a page's policy. It requires a tenant session. An anonymous request goes to the login page, and signing in from there does not return to Access denied, because `/auth` is never a destination.

The page tells a signed-in user that they are signed in but lack permission. It offers one recovery link, `Auth.AccessDenied.GoToStartPage`, to their landing page, and no login link. The layout keeps its logout control. The denied path (`ReturnUrl`) is neither shown on the card nor followed. Copy is localized in TR, EN, AR and RU, and Arabic renders right to left through the tenant layout.

### Tenant session revalidation

**Source:** `src/Wasla.Infrastructure/Services/TenantSessionValidator.cs` (the rules, behind `ITenantSessionValidator`), `src/Wasla.Infrastructure/Security/TenantSessionCookieEvents.cs` (the cookie events), `src/Wasla.Application/Security/TenantSessionClaims.cs` (the claims). Web's `TenantCookieEvents` (`src/Wasla.Web/Security/TenantCookieEvents.cs`) and the API's `ApiTenantCookieEvents` (`src/Wasla.Api/Security/ApiTenantAuthenticationExtensions.cs`) derive from the shared events and differ only in how they answer a challenge or a forbid.

Every request that presents `.Wasla.TenantAuth` to Wasla.Web or Wasla.Api is checked against the user's row and the cookie's login session in the tenant database before any role claim is used. Both use the same validator, so the rules below are identical in both. Tenant resolution runs before authentication, and the tenant database is chosen from the resolved host, never from the cookie.

| Situation | Result |
|-----------|--------|
| Cookie `TenantId` differs from the resolved tenant | Rejected and signed out on that host. No database is opened. The session is not revoked, so it keeps working on its own host |
| `TenantId`, user id, role, stamp or session id claim missing, malformed or empty (including cookies issued before stamps or login sessions existed) | Rejected and signed out. No database is opened |
| A security claim repeated (even with an identical value), the two role claims or the two user id claims disagreeing, a role that is not exactly the name the login writes for an assignable role (for example lower case, padded, numeric, comma-combined, or obsolete `Staff`), or an id, stamp or session id not in the issued lowercase GUID form | Rejected and signed out. No database is opened |
| User no longer exists | Rejected and signed out |
| User inactive | Rejected and signed out |
| Stored security stamp differs from the cookie's | Rejected and signed out |
| Stored role differs from the cookie's role (for example a role edited directly in the database) | Rejected and signed out |
| No stored login session with the cookie's session id for the cookie's user (unknown id, or another user's session) | Rejected and signed out (`SessionNotFound`). Nothing is created |
| The cookie's login session was revoked by logout | Rejected and signed out (`SessionRevoked`). Nothing is reactivated |
| No tenant resolved for the request (a central host, or a path that skips tenant resolution such as `/culture` or `/error`) | The session does not authenticate that request. The cookie is not deleted and not renewed |
| The tenant database cannot be read | The request fails closed before any controller runs: Wasla.Web answers HTTP 500, Wasla.Api answers HTTP 503 with `{"error":"tenant_session_unavailable"}` (`TenantSessionUnavailableMiddleware`). Web's 500 has no body: the error page re-runs the request, and the tenant cookie's cached authentication fails again. A tenant logout request instead gets the logout failure page (HTTP 503, see [When logout cannot complete](#when-logout-cannot-complete)). Only the exception type is logged; the session is neither accepted, renewed nor deleted, and is checked again on the next request |

A rejected session is anonymous for that request. On Web, protected pages redirect to `/auth/login` on the same host (no `ReturnUrl` from another host is followed, see [Where a tenant user goes after signing in](#where-a-tenant-user-goes-after-signing-in)), and the login page itself renders, so there is no redirect loop. On the API, a protected endpoint answers 401 without a redirect; the rejected cookie is deleted on that host as well.

`TenantCookieEvents.RedirectToLogin` treats two requests differently. A page script's request (`X-Requested-With: fetch` or `XMLHttpRequest`) is answered 401, never with the sign-in page. A form sent as a whole page gets a `ReturnUrl` of the page it is on: the nearest signed-in GET page from the posted address upwards, with `?notSaved=1`. After signing in, the tenant layout says there that the last change was not saved, and the page script removes the mark from the address. What was typed is not kept. The user's own password change (`EndsOwnSessionsAttribute`) is different: its success ends the session, so a second press may follow a change that was made. The mark is then `?notSaved=password`, the sign-in page says that the password may have changed, and nothing is called unsaved.

Which changes end existing sessions: `AppUsers.SecurityStamp` is replaced whenever a user's role, active state or password changes (user management, the user's own password change in Account settings, the Web password reset and `reset-password --scope tenant`). Deleting a user or deactivating them also fails the check directly. A name-only edit keeps the stamp. A user who changes their own name in Account settings gets the request's cookie re-issued with the new name claim and nothing else changed (same session, stamp, lifetime and persistence), so the sidebar shows it at once; their other browsers show it after their next sign-in. A user who changes their own password in Account settings is signed out in that browser at once and sent to the login page; see [Own name and password](#own-name-and-password-account-settings). A role change is not refreshed into the cookie: the old session is rejected and the user signs in again with the new role. A reactivated user's old cookie stays rejected, because deactivation already replaced the stamp; they sign in again with their password. An Owner who changes their own password on the Users page is signed out on the next request. Logout ends only the logged-out session (see [Tenant login sessions and logout](#tenant-login-sessions-and-logout)); there is no "log out everywhere".

Cost and timing: one query per authenticated tenant request, through the existing per-tenant `ITenantDbContextFactory`: a primary-key read of `AppUsers` (active flag, role, stamp) with two primary-key existence checks on `TenantSessions` for the cookie's session and user. Nothing is cached and nothing is written, so a change or a logout applies from the next request. Sliding renewal is decided by the cookie handler before validation; it is deferred and only a session that has just passed validation is re-issued. Web's logout itself (`POST /auth/logout`) never renews (see [When logout cannot complete](#when-logout-cannot-complete)).

Deployment: the `AddAppUserSecurityStamp` tenant migration gives every existing user a new stamp. Cookies issued before it carry no stamp, so every tenant user signs in again once after the release. A tenant database without the column fails closed (see [../operations/deployment.md](../operations/deployment.md#release-order-migrate-every-database-first)). The `AddTenantSessions` migration (WAS-114) has the same effect for cookies without a session id; see [Tenant login sessions and logout](#tenant-login-sessions-and-logout).

Wasla.Api runs the same check on the same cookie (WAS-94). It has no endpoint that issues a tenant cookie, so the only tenant sessions it can see are Web sessions; see [When a Web session reaches the API](#when-a-web-session-reaches-the-api).

### Own name and password (Account settings)

**Source:** `ITenantOwnAccountService` (`src/Wasla.Application/Abstractions/Auth/`), `TenantOwnAccountService` (`src/Wasla.Infrastructure/Services/`), `AccountSettingsController` (`ChangeName`, `ChangePassword`), `TenantSessionDisplayName` (`src/Wasla.Web/Security/`). Added in WAS-301.

The signed-in user changes their own full name and their own password in the Profile and Security sections of Account settings (`POST /settings/account/name`, `POST /settings/account/password`, antiforgery token required). The account is always the session's user (`TenantUserActor` from the validated session), never one named by the request, and the role and active state are never changed. Every role opens the page (`AuthenticatedTenantUser`) and makes both changes there.

- **One conditional update.** Each change is a single `UPDATE` of the user's own row that applies only while the user is active with the session's security stamp; a password change also requires the password hash that was verified to still be the stored one. A session that ended, or a password changed by another request, between the check and the write changes nothing (`SessionNotCurrent`): the browser is signed out and sent to `/auth/login`. No transaction is held across the bcrypt work.
- **Name.** Trimmed, 1–200 characters (`TenantOwnAccount.MaxFullNameLength`, the `AppUsers.FullName` column). The stamp is kept.
- **Password.** The form needs the current password and the new one twice. The new password is checked against `IPasswordPolicy` before the current one is verified, so a refused new password says nothing about the current one and uses no failure of either limit. A right current password stores the new hash and a new security stamp, which ends every session of the user, this one included: the browser is signed out, its cookie deleted, and the login page shows `Settings.Password.Changed`. A wrong current password, a refused form and a limit show the page again with the password form open and the error at its field; the passwords are never sent back.
- **Limits.** As at the login: the per-network limit `auth-tenant-password-change` ([Credential rate limiting](#credential-rate-limiting)) and the [account backoff](#account-backoff) of the tenant account (the resolved tenant and the session's email). The backoff is the login's own account, because both check the same password: wrong current passwords cool the login down too, and the reverse. Over either limit the page answers `429` with `Retry-After` and `Settings.Password.TooManyAttempts` in the form; nothing is checked or changed, and the session is kept.

### Tenant login sessions and logout

**Source:** `src/Wasla.Domain/Entities/TenantDb/TenantSession.cs` (the row), `src/Wasla.Application/Abstractions/Auth/ITenantSessionRegistry.cs` and `src/Wasla.Infrastructure/Services/TenantSessionRegistry.cs` (create and revoke), `TenantSessionValidator` (the check), the tenant `AuthController` (`SignInSessionAsync`, the logout page and `Logout`), `src/Wasla.Web/Middleware/TenantLogoutFailureMiddleware.cs` and `Areas/Tenant/Views/Auth/Logout.cshtml` (a logout that cannot complete). Added in WAS-114, the failure page in WAS-186; tenant migration `AddTenantSessions`.

Every tenant sign-in is stored as one row of `TenantSessions` in the tenant's own database:

| Column | Meaning |
|--------|---------|
| `Id` | The session id: 128 bits from a cryptographic random source, generated by the server at sign-in. The cookie carries it in `Wasla.TenantSessionId`; it is never logged |
| `UserId` | The signed-in user (`AppUsers.Id`); the user's rows are deleted with the user |
| `CreatedAtUtc` | When the session was signed in |
| `RevokedAtUtc` | When logout ended the session; null while it may authenticate |

There is no tenant column: the tenant is the database the row is in, chosen by server-side tenant resolution.

**Sign-in.** The password login and the signup welcome link share one sign-in: it stores a new row, then issues the cookie naming it. Every sign-in gets its own id, so a user's browsers and devices are separate sessions. If the row cannot be stored, no cookie is issued (see the failures below).

**What the row decides.** Only whether that login session exists for the cookie's user and has not been revoked. Time expiry stays with the cookie ticket: the 7-day sliding default and the 14-day remember-me lifetime ([Remember-me / lifetimes](#remember-me--lifetimes-confirmed-in-source)) are unchanged, and an expired ticket is rejected even when its row is not revoked. The row has no expiry, last-seen time or renewal counter, so an ordinary request writes nothing and there is no second expiry clock to keep in step with sliding renewal. Sliding renewal re-issues the same claims, so the renewed cookie names the same session. Validation and renewal never create, extend or reactivate a row.

**Logout.** `POST /auth/logout` requires a signed-in session and a valid antiforgery token. `GET /auth/logout` is only the logout page: the same form, for the signed-in session; opening it revokes and deletes nothing. It is an ordinary authenticated page, so it renews a cookie whose sliding renewal is due, for the same session. The POST revokes the session the authenticated cookie names, for the tenant resolved from the host and the cookie's user, with one conditional `UPDATE … WHERE Id = @session AND UserId = @user AND RevokedAtUtc IS NULL`. No request value names the session. The revocation is stored before the response; only then is the cookie deleted and the browser sent to `/auth/login` on the same host. The update is idempotent: repeating it changes nothing, never clears `RevokedAtUtc`, never creates a row and never touches another session. Logout ends only that session; there is no "log out everywhere" (a password, role or active-state change still ends all of a user's sessions through the stamp).

**Guarantee.** Once a logout's revocation has committed, every later authentication check against that tenant database rejects every copy of that session's cookie, the original and any renewed copy, on every Web and Api instance and after a restart. A request that passed its check before the commit may still finish afterwards and may even return a renewed cookie; that cookie is already unusable. No lock prevents that response, by design.

What logout is not:

- Logout is the only revocation. A cookie rejected for any other reason, for example replayed on another tenant's host, is signed out (deleted) on that host only; its session is not revoked and keeps working on its own host. `SignOutAsync` itself never revokes.
- Signing in again in a browser that still holds an earlier session replaces that browser's cookie but does not revoke the earlier session; a copy of the earlier cookie stays valid until it expires or is logged out.
- A second logout with a copy of an already logged-out cookie is not authenticated, so it is challenged like any anonymous request (redirect to `/auth/login` with a `ReturnUrl`, which the login never follows to `/auth`). The first revocation time is kept.

#### When logout cannot complete

WAS-186. If the tenant database fails while a logout request's session is checked or while its revocation is stored (`TenantSessionUnavailableException`), `TenantLogoutFailureMiddleware` answers instead of the error page. It sits before authentication and handles only the actions marked `[TenantLogout]` (the logout page and the logout), so it covers a failure before the action and inside it. The answer is HTTP 503 with `Cache-Control: no-store` and the logout failure page: the alert `Auth.Logout.Failed` (`role="alert"`; Turkish "Çıkış tamamlanamadı. Oturumunuz açık kalmış olabilir. Lütfen tekrar deneyin.") and one action, `Auth.Logout.TryAgain`, a link to the logout page.

- Nothing is signed out, and the cookie is kept as it was: neither deleted nor renewed. The page claims neither outcome, because a storage exception does not prove that the `UPDATE` was not stored.
- The logout itself never requests sliding renewal (`TenantCookieEvents`). The cookie handler writes a requested renewal when the response starts, and clearing the response does not cancel it. Without this, the failure page for a session due for renewal carried a renewed cookie: it re-issued a session whose logout was unconfirmed and possibly already stored, and the handler's own cache headers replaced the page's. A logout that succeeds signs out, which cancels renewal anyway. Every other request renews as before, the logout page included, and Wasla.Api, which has no logout, is unchanged.
- A failed session check never authorizes the logout: the request is not authenticated, so the action does not run.
- The middleware renders the page itself instead of running the request again, so the page reads no tenant database and does not repeat the failed check. It has no form: while the session cannot be checked, no antiforgery token for it can be issued.
- "Try again" opens the logout page, a GET that ends no session. While the database still fails, it gets the failure page again, not a redirect. Once the database works, a valid session gets the logout form and logs out normally. A session that has already ended (the earlier revocation was stored after all) is signed out by the cookie scheme and redirected to `/auth/login` with a `ReturnUrl` that the login never follows to `/auth`, so nothing loops.
- The page is standalone and light like the sign-in pages (no tenant layout, so no theme script, and a stored dark choice is left alone), localized in TR, EN, AR and RU, and right to left in Arabic.
- The middleware logs nothing; the registry or the validator has logged the exception type.

**Failures.**

| Situation | Result |
|-----------|--------|
| The row cannot be stored at sign-in | No cookie is issued; Web shows the error page (HTTP 500). Log: `Tenant session could not be created in the tenant database ({ExceptionType}).` |
| The revocation cannot be stored at logout | No success response: the logout failure page (HTTP 503), and the cookie is kept, neither deleted nor renewed. Usually the session stays valid and "Try again" logs out once the database works; if the database stored the revocation before failing, the session has ended and "Try again" leads to the login page. Log: `Tenant session could not be revoked in the tenant database ({ExceptionType}).` |
| The session cannot be read during a logout request (the logout page or the logout) | The logout failure page (HTTP 503); the logout does not run; the session is neither accepted, renewed nor deleted. Log: `Tenant session could not be validated against the tenant database ({ExceptionType}).` |
| The session cannot be read during any other request | As any tenant database failure above: Web 500 without a body, Api 503; the session is neither accepted, renewed nor deleted |
| The session is already invalid (logged out, unknown, another user's) | The request is not authenticated: the cookie is deleted on that host and Web redirects to the login page, Api answers 401 |

Only the exception type is logged, never an id, cookie or SQL detail (`TenantSessionUnavailableException` carries no inner exception). Cancellation propagates unchanged.

**Several instances.** The rows live in the tenant database, so a logout on one Web instance is seen by every Web and Api instance that reads that tenant database, and by a restarted process. A cookie is usable on another instance at all only when the instances share one Data Protection key ring and the same tenant databases; that is the deployment prerequisite for moving a session between instances, not something logout adds.

**Live connections.** An open live connection learns of the logout at its next periodic check ([Long-lived live connections](#long-lived-live-connections), default every 60 seconds) and is closed; its reconnect is refused at negotiate. There is no immediate disconnect.

**Storage growth (not solved).** Rows are kept: one per sign-in, revoked rows and rows whose cookies have expired accumulate in every tenant database, and nothing deletes them yet. Retention and cleanup are deferred. A future cleanup must keep rejecting a cookie whose row is missing (deleting a row already makes its cookies fail closed) and must not shorten the existing cookie lifetimes. A revoked row can be deleted without changing any outcome. An unrevoked row cannot be told apart from an active sliding session, because renewal writes nothing, so deleting one would sign that user out; cleaning those up needs a design decision first (for example a last-renewed time or an absolute lifetime).

**Rollout.** Run `migrate-all-tenants` before the new Web and Api start ([release order](../operations/deployment.md#release-order-migrate-every-database-first)); a tenant without the table cannot sign in and fails closed on every signed-in request. Cookies issued before the release have no session id and are rejected, so every tenant user signs in again once; an old cookie is never upgraded during authentication or renewal. Previous-version instances neither store nor check sessions, so none may keep serving tenant traffic next to the new version while logout is meant to end sessions. Rolling back makes the previous version accept this version's cookies again, logged-out ones included, until they expire.

### Central admin login / logout

**Source:** `src/Wasla.Web/Areas/Admin/Controllers/AuthController.cs`

- Routes under `/admin`
- Claims: name identifier (the admin id), email, display name, role `CentralAdmin`, and the admin's security stamp (`Wasla.CentralAdminSecurityStamp`). They are built by `CentralAdminSessionClaims.Create` (`src/Wasla.Application/Security/CentralAdminSessionClaims.cs`), and the stamp is read in the same query as the verified password hash
- **No `TenantId` claim**
- Logout expires `.Wasla.CentralAdminAuth` only; the tenant cookie is untouched
- An unknown email, an inactive account and a wrong password get the same result and the same page: `Admin.InvalidCredentials`, status 200, nothing else different (WAS-90; there is no separate "inactive" message any more). Every attempt verifies one bcrypt hash: the account's own (also for an inactive account), or for an unknown email the static dummy hash `AuthValidationService.DummyHash` (default work factor), so an unknown email does not answer measurably faster. A stored hash that cannot be read fails the same way. `CentralAdminAuthService`
- Signing in with an inactive admin is refused as above, and the attempt is not recorded as a login. There is no supported command that deactivates or reactivates a central admin; see [Central admin session revalidation](#central-admin-session-revalidation) for the CentralDb statement

Tenant and Central Admin login POSTs are rate limited; see [Credential rate limiting](#credential-rate-limiting).

### Central admin session revalidation

**Source:** `src/Wasla.Infrastructure/Services/CentralAdminSessionValidator.cs` (the rules, behind `ICentralAdminSessionValidator`), `src/Wasla.Web/Security/CentralAdminCookieEvents.cs` (the cookie events), `src/Wasla.Application/Security/CentralAdminSessionClaims.cs` (the claims). Added in WAS-37.

Every request that authenticates `.Wasla.CentralAdminAuth` is checked against the admin's row in CentralDb before it is accepted: every Admin page and action, the authenticated logout, and the "already signed in" check of the Admin login page. No tenant database is opened.

| Situation | Result |
|-----------|--------|
| Admin id, role or stamp claim missing, repeated, malformed or empty, a role other than exactly `CentralAdmin`, or an id or stamp not in the issued lowercase GUID form. This includes every cookie issued before WAS-37, which has no stamp | Rejected and signed out. CentralDb is not read |
| Admin no longer exists | Rejected and signed out |
| Admin inactive | Rejected and signed out |
| Stored security stamp differs from the cookie's | Rejected and signed out |
| CentralDb cannot be read | The request fails closed before any controller runs: the global exception handler answers with the HTTP 500 error page, as for a tenant session on Web. Only the exception type is logged; the session is neither accepted, renewed nor deleted, and is checked again on the next request |

"Signed out" applies to the Central Admin scheme only: `.Wasla.CentralAdminAuth` is deleted, and a tenant cookie in the same browser is left alone. A rejected session is anonymous for that request, so Admin pages redirect to `/admin/login` and the login page renders.

Which changes end existing sessions: `CentralAdminUsers.SecurityStamp` is replaced by both central password commands, `reset-password --scope central` and `reset-central-admin-password`. Deactivating (`IsActive = 0`) or deleting the admin fails the check directly. Signing in again does not change the stamp, so it does not end the admin's other sessions.

There is no supported command to deactivate or reactivate a central admin. Until there is, deactivate in CentralDb and replace the stamp in the same statement:

```sql
UPDATE [CentralAdminUsers]
SET [IsActive] = 0, [SecurityStamp] = NEWID(), [UpdatedAt] = SYSUTCDATETIME()
WHERE [NormalizedEmail] = N'ADMIN@EXAMPLE.COM';
```

Reactivating then only sets `[IsActive] = 1`; cookies issued before the deactivation stay rejected because of the new stamp, and the admin signs in again. A deactivation that does not replace the stamp still rejects every request while the account is inactive, but a copy of an old cookie that was not presented during that time becomes valid again when the account is reactivated, until it expires. Any other direct write of `PasswordHash` must also set a new `SecurityStamp`.

Remember-me and sliding expiration do not bypass the check. A remember-me (persistent) cookie is validated like any other. Sliding renewal is decided by the cookie handler before validation; it is deferred, and only a session that has just passed validation is re-issued, so a rejected session, a pre-WAS-37 cookie or a request whose validation could not complete never gets a renewed cookie.

Cost and timing: one primary-key read of `CentralAdminUsers` (active flag and stamp only) per authenticated Central Admin request. Nothing is cached, so a change applies from the next request.

Logs: `Central admin session rejected: {Reason}.` (Information; the reason is the state name, for example `AccountInactive` or `StampChanged`) and `Central admin session could not be validated against CentralDb ({ExceptionType}).` (Error). Neither contains the admin id, email, stamp or cookie.

Deployment: the `AddCentralAdminSecurityStamp` CentralDb migration gives every existing admin a new stamp. Cookies issued before it carry no stamp, so every central admin signs in again once after the release. Admin login reads the column, so run `migrate-central` before the new Web starts (see [../operations/deployment.md](../operations/deployment.md#release-order-migrate-every-database-first)). An admin row inserted directly with the column's all-zero default gets a new stamp on its first login; a session is never issued or accepted with the empty stamp.

Wasla.Api does not register the Central Admin scheme, so it neither accepts nor validates this cookie.

## Credential rate limiting

**Sources:** `src/Wasla.Infrastructure/Security/RateLimiting/` (options, validation, partitions, `Retry-After`, rejection logs, `CredentialAttemptLimiter`, the account backoff), `src/Wasla.Application/Abstractions/Auth/IAccountAuthenticationBackoff.cs` (account backoff contract), `src/Wasla.Web/Security/AuthenticationRateLimit.cs` (Web filters), `src/Wasla.Api/Security/ApiAuthenticationRateLimiting.cs` (Api middleware), `src/Wasla.Infrastructure/Security/TrustedProxies.cs` (client address). Added in WAS-90; the failure limit and the account backoff in WAS-99.

Every endpoint that checks a password has two protections: a limit per client network, and a cooldown per account ([Account backoff](#account-backoff)).

| Endpoint | Policy | Partition | Default limit |
|----------|--------|-----------|---------------|
| Web `POST /auth/login` | `auth-tenant-login` | Resolved tenant + client network | 60 attempts per 5 minutes, at most 10 of them failed |
| Web `POST /admin/login` | `auth-central-admin-login` | Client network (on any host) | 20 attempts per 5 minutes, at most 5 of them failed |
| Api `POST /api/auth/validate` | `auth-api-credential-validation` | Resolved tenant + client network | 60 attempts per 5 minutes, at most 10 of them failed |
| Web `POST /settings/account/password` (the user's own password change, WAS-301) | `auth-tenant-password-change` | Resolved tenant + client network | 20 attempts per 5 minutes, at most 5 of them failed |
| Web and Api `/api/print-bridge/*` and the Web device hub, with a missing or wrong device token (WAS-299) | `auth-print-bridge-device` | Client network (on any host) | 30 failures per 5 minutes; a registered device is never limited ([Print Bridge device tokens](#print-bridge-device-tokens-was-299)) |
| Api `POST /courier/v1/connection/preview` and `/connection`, a courier's code shown and used (WAS-428) | `auth-courier-connect` | Client network | 60 attempts and 20 failures per 10 minutes; typed codes have a stricter limit in CentralDb ([couriers.md](../orders/couriers.md#the-connection-code)). One count for both |
| Api `/courier/v1/*` with a missing or wrong phone token (WAS-428) | `auth-courier-phone` | Client network | 60 failures per minute; a token that worked before in the process is never limited by its address. Each such token has 120 requests per minute of its own (`CourierPhoneRequests`, [courier-app-api.md](../orders/courier-app-api.md#limits)) |

The same mechanism and configuration section also limit anonymous signup, per client network ([tenancy.md](tenancy.md#signup-abuse-limits), [signup-registration.md](signup-registration.md#limits)):

| Endpoint | Policy (`AuthenticationRateLimiting:` key) | Default limit |
|----------|--------------------------------------------|---------------|
| Web `PUT /signup/draft/plan`, `/restaurant`, `/owner` and `PUT /signup/draft/phone` | `signup-draft-save` (`SignupDraftSave`) | 60 per 10 minutes |
| A draft write without a draft cookie, which creates a draft | `signup-draft-creation` (`SignupDraftCreation`), on top of the above | 20 per hour |
| Web `POST /signup/draft/phone/send` | `signup-phone-send` (`SignupPhoneSend`) | 10 per hour |
| Web `POST /signup/draft/phone/verify` | `signup-phone-verify` (`SignupPhoneVerify`) | 30 per 10 minutes |
| Web `GET /signup/address-availability` | `signup-address-availability` (`SignupAddressAvailability`) | 60 per 5 minutes |
| Web `POST /signup/draft/submit` | `signup-submission` (`SignupSubmission`) | 10 per hour |
| The checkout POSTs that change a registration | `signup-checkout` (`SignupCheckout`) | 20 per 10 minutes |

Over a draft API limit the answer is `429` with `Retry-After` and the JSON error `Signup.TooManyAttempts`; nothing is read or written. The phone verification limits per draft, per number and for the global SMS volume are counted in CentralDb instead ([signup-registration.md](signup-registration.md#limits)). The public contact form uses it too: `contact-submission` (`POST /contact`, 5 per hour per client network, `AuthenticationRateLimiting:ContactSubmission`); over the limit the form is shown again with status 429 and `Contact.TooManyAttempts`, and nothing is stored or sent. The pilot application form (WAS-217) uses two: `pilot-application` counts every `POST /pilot` (30 per hour per client network, `AuthenticationRateLimiting:PilotApplication`), and `pilot-application-store` counts only valid applications about to be stored and emailed (10 per hour, `AuthenticationRateLimiting:PilotApplicationStore`, taken in the action after validation), so correcting validation errors never uses up the store limit; both answer with the form and `Pilot.TooManyAttempts` ([pilot-applications.md](../operations/pilot-applications.md#abuse-protection)). The tenant forgot-password form uses it too (WAS-298): `auth-tenant-forgot-password` counts every `POST /auth/forgot-password` per resolved tenant and client network (5 per 10 minutes, `AuthenticationRateLimiting:TenantForgotPassword`); over the limit the form is shown again with status 429, `Retry-After` and `Auth.ForgotPassword.TooManyAttempts`, the same for every email, and nothing is queued. Before WAS-298 that form had its own fixed policy, partitioned by the raw `Host` header and the full client address, so every IPv6 address of one network had its own allowance. The emails one account gets are limited separately, in the background ([Web token flow](#web-token-flow)). The tenant new-password form uses it too (WAS-296): `auth-tenant-reset-password` counts every `POST /auth/reset-password`, valid or not, per resolved tenant and client network (10 per 10 minutes, `AuthenticationRateLimiting:TenantResetPassword`); over the limit the form is shown again with status 429, `Retry-After` and `Auth.ForgotPassword.TooManyAttempts`, without the typed password, and the token is not looked up, used or invalidated and no password changes. Before WAS-296 that form had no limit. It has no account cooldown: a reset needs a one-time 256-bit token from the account's own email, so there is no password to guess.

**How it counts.** Each policy is a fixed window per partition. For the three password checks, every attempt uses one of the window's attempts, but only a failed one uses one of its failures: a wrong password, an unknown or inactive email, an invalid form or an error. A successful login uses no failure, so the staff of a restaurant signing in behind one router at a shift change do not use up each other's allowance, while wrong passwords from that network are limited as before (WAS-99; in WAS-90 every attempt counted against one limit of 10, and about ten logins in five minutes, successful ones included, locked the whole restaurant network out for five minutes). Checks still running and confirmed failures are counted apart. A check runs only while the confirmed failures plus the checks still running stay below the failure limit, so even if every running check fails, concurrent attempts never get more failures than the limit. An attempt that finds no room only because other checks are still running is not refused: it waits, in arrival order, for one of them to end, and a check that succeeds hands its place to the next attempt. So thirty people of one restaurant signing in at the same moment all get in, at most ten checks at a time. An attempt still waiting after 10 seconds is refused with `Retry-After: 1`; no more attempts wait than the window has attempts left, and the waiting ones are refused as soon as the window's failures or attempts are used up. An attempt the [account backoff](#account-backoff) refused uses no failure, because no password was checked. The forgot-password, reset-password, signup, contact and pilot policies count every attempt against their one limit and do not wait. When the window ends the partition starts again from zero; nothing is stored.

**Partitions.** Built only from server-side values:

- *Tenant:* the tenant `TenantResolutionMiddleware` resolved from the `Host` header, never a value from the body or query. Tenant A's attempts never use tenant B's allowance. A Web request that reaches `/auth/login`, `/auth/forgot-password` or `/auth/reset-password` without a tenant shares one "no tenant" bucket per client network and policy. On the Api an unknown host is answered `404` by tenant resolution before the limiter, so it never counts and never sees `429`.
- *Client network:* `HttpContext.Connection.RemoteIpAddress` after the trusted-proxy step ([deployment.md](../operations/deployment.md#reverse-proxy-and-client-address)). An `X-Forwarded-For` value is used only when the connecting peer is a configured trusted proxy. IPv4 and IPv4-mapped IPv6 (`::ffff:a.b.c.d`) count as the same client; IPv6 is grouped per `/64`; a request without an address shares one bucket.
- *Policy:* each policy has its own limiter, so an exhausted tenant login does not limit the Central Admin login or the Api, and the reverse.

Partition keys are never sent to the client or logged.

**Where it runs.**

- *Api:* `ApiCredentialAttemptLimitMiddleware` for endpoints marked `[ApiCredentialAttemptLimit]`, placed after tenant resolution and before Print Bridge device authentication, session revalidation and authorization (where the ASP.NET Core rate-limiting middleware was before WAS-99). A rejected request reaches no controller, its JSON body is not read, and no tenant database is opened, even when it carries a session cookie. The action reports a successful check to it.
- *Web:* an MVC action filter (`[CredentialAttemptLimit]`) on the two login POST actions and the own password change of Account settings. It runs after antiforgery validation and model binding and before the action, so a rejected attempt performs no database read and no password verification. A POST with a missing or invalid antiforgery token is still answered `400` first and does not use an attempt. The forgot-password, reset-password, signup, contact and pilot actions use `[AuthenticationRateLimit]`.

**Responses over the limit.**

- *Api:* `429 Too Many Requests` with `Retry-After`, `Cache-Control: no-store` and `{"error":"too_many_requests"}` as `application/json`. No redirect, no `Location`, no cookie, no HTML. The API configures no CORS, and the `429` adds none.
- *Web:* `429` with `Retry-After` and `Cache-Control: no-store`, showing the same login page again with the localized `Auth.Login.TooManyAttempts` message (TR, EN, AR, RU) in a `role="alert"` box, so screen readers announce it. The page keeps the submitted email and the return URL, never echoes the password, and is the same for every email, so it reveals nothing about whether an account exists. The return URL is only followed after a successful sign-in, and only when it is a local page the new session may open ([Where a tenant user goes after signing in](#where-a-tenant-user-goes-after-signing-in)).
- *`Retry-After`:* whole seconds, rounded up: the time until the partition's window resets (an upper bound), 1 second for an attempt that waited 10 seconds for checks still running or whose account has checks running that could start a cooldown or is busy, or the rest of the account's cooldown.
- *Account cooldown:* exactly the same status, headers, page or JSON body as the network limit, so the answer does not say which protection applied.

Below the limit nothing changes: Web redirects after a successful login and shows the same page for invalid credentials; the Api answers `200`, `401` or `404`. The Api's `401`, `403` and `503` for other endpoints, session revalidation, the login GET pages, `/` and the health endpoints are not rate limited.

`AuthValidationService` verifies an unknown email against a dummy hash computed once per process, not a new bcrypt hash per attempt, so each tenant attempt costs one verification.

**Configuration.** Section `AuthenticationRateLimiting`, also settable through environment variables such as `AuthenticationRateLimiting__TenantLogin__PermitLimit`:

```json
"AuthenticationRateLimiting": {
  "TenantLogin": { "PermitLimit": 60, "FailureLimit": 10, "Window": "00:05:00" },
  "CentralAdminLogin": { "PermitLimit": 20, "FailureLimit": 5, "Window": "00:05:00" },
  "ApiCredentialValidation": { "PermitLimit": 60, "FailureLimit": 10, "Window": "00:05:00" },
  "TenantPasswordChange": { "PermitLimit": 20, "FailureLimit": 5, "Window": "00:05:00" },
  "PrintBridgeDevice": { "PermitLimit": 600, "FailureLimit": 30, "Window": "00:05:00" },
  "CourierConnect": { "PermitLimit": 60, "FailureLimit": 20, "Window": "00:10:00" },
  "CourierPhone": { "PermitLimit": 600, "FailureLimit": 60, "Window": "00:01:00" },
  "CourierPhoneRequests": { "PermitLimit": 120, "Window": "00:01:00" }
}
```

These are the defaults in code; the committed appsettings do not repeat them. `PermitLimit` and `FailureLimit` must be 1–10000 and `Window` between `00:00:01` and `1.00:00:00`, except that the `TenantPasswordResetEmails` window may be at most `01:00:00`, a reset link's lifetime ([Web token flow](#web-token-flow)). Web and Api refuse to start with any other value, so a typo cannot silently disable the limit. A change takes effect after a restart.

**Environments that set only `PermitLimit`.** `PermitLimit` keeps its WAS-90 meaning: every attempt, successful or not. An environment that sets it (for example `AuthenticationRateLimiting__TenantLogin__PermitLimit=10`) and no `FailureLimit` gets the default `FailureLimit`, so failures stop at the smaller of the two, and successful logins still count against its `PermitLimit`: with 10, the eleventh login in five minutes from one restaurant network is refused even when every one succeeded, exactly as before WAS-99. To get the shift-change behaviour, remove the override, or raise `PermitLimit` (default 60) and set `FailureLimit` with it. The same holds for `CentralAdminLogin` and `ApiCredentialValidation`. `AccountLoginBackoffTests` covers both cases.

Why these defaults: 10 failures per 5 minutes allows at most 120 password guesses per hour per tenant and network, as WAS-90's 10 attempts did. WAS-99 added the separate attempt limit of 60 for successful logins: enough for a restaurant's staff at a shift change, and still a bound on the password verifications and stored login sessions one network can cause with valid credentials. Central Admin has few accounts and more power, so it gets 20 and 5.

**Limitations.**

- *Process-local network limits.* The per-network counters are in each process's memory. Web and Api count separately, a restart clears them, and with several instances of one process behind a load balancer each instance has its own allowance. Up to that many times the limit can then be used. Today Wasla runs one instance of each on one server. The [account backoff](#account-backoff) is shared by every process and survives restarts.
- *One network for a restaurant.* All users behind one router share the network's failures: a wrong-password flood from inside the restaurant, or ten mistyped passwords in five minutes, refuses that network's logins until the window ends. Successful logins no longer count against it.
- *Fixed window.* Up to twice the limit can pass in a short burst around a window boundary.
- *Reverse proxy.* Behind a proxy that is not listed in `TrustedProxies`, every client has the proxy's address, so all users of a tenant share one allowance. See [deployment.md](../operations/deployment.md#reverse-proxy-and-client-address).

**Monitoring:** see [observability.md](../operations/observability.md#authentication-rate-limit-rejections). **Rollback:** raise `PermitLimit`, `FailureLimit` or `AuthenticationBackoff:FreeFailures`, or shorten `Window`, and restart, or deploy the previous release. A limit cannot be set to 0. The network limits persist nothing; the account backoff's tables are described under [Deployment](#deployment-of-the-account-backoff).

#### Print Bridge device tokens (WAS-299)

`PrintBridgeAuthMiddleware` of Web and Api authenticates a device through the same class, `PrintBridgeDeviceAttempts`, which counts failed device tokens per client network with the limiter above. A token is 256 random bits, so the limit is not against guessing; it bounds the CentralDb reads and log lines an anonymous client can cause.

- **What counts.** A missing token and a token that belongs to no device. A removed device's old token is such a token, because removal replaces the stored hash. A disabled device, a device of an inactive tenant or one answering another installation keeps its answer and uses no failure, and neither does a request that failed on CentralDb or was cancelled. `PermitLimit` bounds the checks that end without a failure.
- **Over the limit.** `429` with `Retry-After`, `Cache-Control: no-store` and `{"error":"too_many_requests"}`, before any CentralDb read.
- **A registered device is never refused for its network.** The devices of a restaurant share one address, so each process keeps the token hashes of the registered devices in memory, and a request with one of them skips the limiter. Being known accepts nothing: that request is authenticated in CentralDb like every other, so a removal, a disabled device or a replaced token applies to the next request, and nothing has to be invalidated. A hash that CentralDb no longer finds is forgotten, which puts that token under the limit.
- **How a device becomes known.** When CentralDb finds its token; and, because a restart clears the memory, by one read of all stored token hashes when a wrong token arrives, at most twice per window for the whole process. That read belongs to a request that was let through, never to a refused one, and uses the token index alone. The devices are therefore known before a flood can use up the limit.
- **What remains.** A device set up, or given a new token, while its network is already over the limit may get `429` until that window ends, at most 5 minutes; the next window's first wrong token makes it known. If the read of the hashes fails, a Warning says so, and until the next one only devices this process has already seen skip the limiter.
- **Logs.** [observability.md](../operations/observability.md#authentication-rate-limit-rejections). Never a token, a hash or part of one.

What Print Bridge does with a `429` is in [print-bridge.md](../integrations/print-bridge.md#authentication). `PrintBridgeDeviceTokenLimitTests` covers both hosts.

### Account backoff

**Sources:** `IAccountAuthenticationBackoff` (`src/Wasla.Application/Abstractions/Auth/`); `CentralDbAccountAuthenticationBackoff`, `AccountAuthenticationBackoffOptions` and `AuthenticationBackoffCleanup` (`src/Wasla.Infrastructure/Security/RateLimiting/`); the CentralDb tables of migration `AddAuthenticationBackoff`. Called by the tenant and Central Admin login actions, by `POST /api/auth/validate` and by the own password change of Account settings (WAS-301, the tenant login's account). Added in WAS-99.

**The account** is the tenant `TenantResolutionMiddleware` resolved from the host (or Central Admin) and the submitted email, trimmed and upper-cased. It never comes from a tenant id in the body. Web tenant login and the Api credential check use the same account for the same tenant and email, on every instance. An email that belongs to no user, to an inactive user or to a user who typed the wrong password is counted in exactly the same way, so the cooldown says nothing about the account's state.

**How it counts.** A password check first asks the backoff, which keeps the check as running until it ends. Only a verified failure counts: a wrong password, or an email that belongs to no user or to an inactive one. Only a failure sets the time the failures are forgotten from. A verified password ends the check without a failure and moves no time, and so does a check that ends without a verdict, because the request was cancelled or the tenant database failed. A new check runs only if the account would not be cooling down even when every check of it still running failed; otherwise it is refused like a cooldown, for 1 second. So concurrent checks never pass more wrong passwords than the cooldown allows. Each running check counts until its own end, 2 minutes after it started, whatever newer checks of the account do; so a check whose process stopped stops counting then. A check's verdict removes only its own entry: a verdict that arrives after that end still counts its failure but cannot end a newer check, and once every check has ended nothing counts as running. At most 32 checks of one record run at once; more are refused like a cooldown, for 1 second. Every failure is counted twice: for the account (on every network) and for the account on the client network.

| Failures of the account | Cooldown after the last one |
|-------------------------|-----------------------------|
| 1–4 | none |
| 5 | 30 seconds |
| 6, 7, 8, 9 | 1, 2, 4, 8 minutes |
| 10 and more | 15 minutes (the maximum) |

During a cooldown every check of that account is refused before any tenant database read or password verification, also with the right password, and the refusal does not count. A count is forgotten one hour after the account's last failure; a successful sign-in does not move that time. There is no lockout: a cooldown is never longer than 15 minutes after the last failure.

**Known networks.** A client network the account signed in from successfully is known for it for 30 days. On a known network the account-wide count does not apply, only the account's own count on that network. Someone who knows an email can therefore keep the account cooling down on networks it never used, but cannot keep its users out at the restaurant they sign in from. A user on a new network (a phone, a new router) waits at most 15 minutes after the attacker's last failure; that is the trade-off for slowing a password guess spread over many networks down to a few per hour.

**Storage.** Two CentralDb tables, shared by every Web and Api process and kept across restarts:

| Table | Columns | A row applies until |
|-------|---------|---------------------|
| `AuthenticationFailureCounters` | `KeyHash binary(32)` (primary key), `Failures int`, `LastFailureUtc` (null while the row only has running checks), `ExpiresAtUtc` (index), `Pending int`, `PendingExpiresAtUtc` (nullable), `RunningChecks varbinary(512)` (nullable: per running check its end and a random token, 16 bytes each; `Pending` and `PendingExpiresAtUtc` are their number and latest end when the row was last written) | its failures one hour (`FailureMemory`) after the last one, its running checks 2 minutes after the last one started; the row until both have passed |
| `AuthenticationKnownNetworks` | `KeyHash binary(32)` (primary key), `LastSignInUtc`, `ExpiresAtUtc` (index) | 30 days (`KnownNetworkLifetime`) after its last sign-in |

`KeyHash` is HMAC-SHA256 over the audience, the tenant, the normalized email and, for a network record, the client network. Its key is derived from `ENCRYPTION_MASTER_KEY` with HKDF-SHA256 for this purpose only (`AccountAuthenticationBackoffKey`), so every Web and Api process derives the same key, no new secret is needed and the encryption key itself is never used. Replacing the master key only starts every count again. No row holds an email, an address or a tenant id, and none is logged.

**Concurrency.** Each step of a check (its start, then its verdict) is one short transaction on its own context, under a transaction-owned SQL Server application lock (`sp_getapplock`) on the account's key, so the steps of one account are serialized across every process and concurrent checks never get more than the free failures. A transaction that adds a record, or rewrites an expired one, first takes its table's insert lock and counts the table under it, so concurrent inserts never exceed `MaxFailureRecords` or `MaxKnownNetworkRecords` (50,000 each). When a table is full, up to 100 expired rows are deleted to make room; if none has expired, the new record is not kept. The same happens when the insert lock stays busy for half a second, as in a flood of new records: refusing those logins would let a flood of random emails lock everyone out. Such an attempt is still limited per network, and a Warning is logged at most every 5 minutes per process.

**Cleanup.** Web deletes expired rows every `CleanupInterval` (15 minutes), 500 per transaction under the table's insert lock (waiting for it up to 10 seconds; a run that does not get it ends early and the next one goes on), 5 minutes after their expiry so that a process whose clock is slightly behind still sees its live rows. Several Web instances may run it; reads already ignore expired rows.

**When the records cannot be used in time: the network limit applies.** A check's start has 2 seconds for its locks and statements. If the backoff cannot read or write its records within that time (the counter query is blocked or times out, CentralDb is unreachable, or the tables are missing because `migrate-central` has not run), the check runs without the account cooldown:

- The password is checked as usual and the [per-network limit](#credential-rate-limiting) applies to the attempt unchanged: it uses an attempt, and a failure unless the password is right.
- The answer is the normal one (Web redirect or invalid-credentials page, Api `200` or `401`), the same for every email.
- The check's verdict is not written to the backoff. The step is logged as an Error with the account tag and the reason only.
- A login waits at most about 2 seconds longer than usual while the records are slow.

The trade-off: while the records cannot be used, a password guess spread over many networks is limited only per network, 10 failures per 5 minutes per tenant and network in each process. The Error log shows when that happens.

**A busy account is refused, not let through.** The account's lock is held only by other checks of the same account. When a check's start does not get it within 1.5 seconds, many checks of that account run at once, as in an attack on it, and letting the check run unrecorded would let anyone switch the account's cooldown off by sending enough checks at once. Such a check gets the cooldown's answer with `Retry-After: 1`, no password is checked, and it uses none of the network's failures. A user signs in alone, so in practice only an attacked account sees this, and that account is cooling down anyway. A wait for the lock ends in one of four ways, kept apart:

| The wait ends because | Answer |
|-----------------------|--------|
| the lock is granted | the check goes on |
| other checks still hold the lock after 1.5 seconds, or the check's 2-second limit ends while it waits | busy: the cooldown's answer, `Retry-After: 1` |
| the request is cancelled (the browser or client went away) | cancelled: no answer, nothing recorded, nothing refused |
| the store fails (a lost connection, an error of the lock call) | the store cannot be used: the network limit applies, as above |

Recording a verdict has 5 seconds (the account's lock 4, an insert lock 2), so that verdicts are not lost while an account is busy. A failure while recording a verdict is logged as a Warning and the sign-in goes on; a failure is then limited per network only, and a running check that could not be ended counts for at most 2 minutes. In practice a full CentralDb outage fails earlier, because tenant resolution reads CentralDb on every request.

**Configuration.** Section `AuthenticationBackoff`, validated when Web and Api start:

```json
"AuthenticationBackoff": {
  "FreeFailures": 5,
  "FirstCooldown": "00:00:30",
  "MaxCooldown": "00:15:00",
  "FailureMemory": "01:00:00",
  "KnownNetworkLifetime": "30.00:00:00",
  "MaxFailureRecords": 50000,
  "MaxKnownNetworkRecords": 50000,
  "CleanupInterval": "00:15:00"
}
```

`FreeFailures` 1–1000, `FirstCooldown` 1 second–1 hour, `MaxCooldown` from `FirstCooldown` to 1 day, `FailureMemory` longer than `MaxCooldown` and at most 7 days, `KnownNetworkLifetime` 1 hour–365 days, each record limit 100–10,000,000, `CleanupInterval` 1 minute–1 day. These values are operational defaults, not a product decision; tune them against real traffic. A change takes effect after a restart and applies to existing rows from then on.

#### Deployment of the account backoff

The `AddAuthenticationBackoff` CentralDb migration adds the two tables and their indexes and changes no data; no tenant database changes. Run `migrate-central` before the new Web and Api start ([deployment.md](../operations/deployment.md#release-order-migrate-every-database-first)): a Web or Api of this release on a CentralDb without the tables checks every password under the network limit only and logs an Error for each login, as described above. The previous release does not use the tables, so rolling the application back is enough; the tables can stay, since their rows expire, or the migration's `Down` drops them.

## Remember-me / lifetimes (confirmed in source)

Scheme defaults in Web `Program.cs`:

| Scheme | `ExpireTimeSpan` | Sliding |
|--------|------------------|---------|
| Tenant | 7 days | yes |
| Central admin | 8 hours | yes |

Remember-me persistence (`src/Wasla.Web/Security/AuthCookiePersistence.cs`):

| Audience | Remember-me off | Remember-me on |
|----------|-----------------|----------------|
| Tenant | session cookie (`IsPersistent = false`) | persistent **14 days** |
| Central admin | session cookie | persistent **1 day** |

API tenant cookie registration also sets `ExpireTimeSpan = 7 days` with sliding expiration (`ApiTenantAuthenticationExtensions`), but API `POST /api/auth/validate` does not sign in (see below).

## API differences

**Sources:**

- `src/Wasla.Api/Program.cs`, `src/Wasla.Api/WaslaApiPipeline.cs` (pipeline order and endpoint mapping)
- `src/Wasla.Api/Security/ApiTenantAuthenticationExtensions.cs` (cookie scheme, `ApiTenantCookieEvents`, policies)
- `src/Wasla.Api/Middleware/TenantSessionUnavailableMiddleware.cs`
- `src/Wasla.Api/Controllers/AuthController.cs`
- `src/Wasla.Api/Security/ApiDataProtection.cs` (Data Protection key ring)

Current API behavior:

- Registers the **tenant** cookie scheme only (`WaslaTenant` / `.Wasla.TenantAuth`), with the same cookie contract as Web, via `AddWaslaApiTenantAuthentication`
- Pipeline: tenant resolution from the host → the couriers' phone app, by its own host, version and token ([courier-app-api.md](../orders/courier-app-api.md)) → rate limiter ([Credential rate limiting](#credential-rate-limiting); only `POST /api/auth/validate` and the two calls with a courier's code have a policy) → Print Bridge device-token middleware → `TenantSessionUnavailableMiddleware` → authentication (session revalidation) → authorization
- Every request that presents the tenant cookie is revalidated exactly as on Web ([Tenant session revalidation](#tenant-session-revalidation))
- Authorization uses the shared tenant role policies; every tenant endpoint names one. The default and fallback policies admit only a current Owner, so an endpoint without a named policy, or with a bare `[Authorize]`, is Owner-only. The endpoint matrix is in [roles-and-permissions.md](../product/roles-and-permissions.md#api-endpoints)
- Status codes, never redirects: no session, or a rejected session → `401`; a current session without the required role → `403` (the session is kept); tenant database unreadable during validation → `503` with `{"error":"tenant_session_unavailable"}`. Responses for 401 and 403 have no body and no `Location`. A request to a route the API does not map is also answered by the Owner-only fallback (401 or 403) rather than 404
- `POST /api/auth/validate`: credentials check only (`AllowAnonymous`); returns `200`/`401`/`404`, and `429` over its rate limit or during the account's cooldown ([Credential rate limiting](#credential-rate-limiting)); **does not** `SignInAsync` and does not record `LastLoginAt`, because no session is established
- `GET /api/auth/me`: any current tenant user with an assignable role (`AuthenticatedTenantUser`); returns the current user DTO from the validated claims
- `/api/print-bridge/*` authenticates with the `X-PrintBridge-Token` device token only (`PrintBridgeAuthMiddleware`); those routes skip tenant resolution, so a tenant cookie on them is neither used nor deleted

## When a Web session reaches the API

Web and API use the **same scheme, cookie name and cookie settings** (`WaslaTenant`, `.Wasla.TenantAuth`, host-only, path `/`, SameSite Lax, HttpOnly, 7-day sliding expiration) and the same Data Protection application name (`Wasla`). The cookie's ticket is protected for that scheme name, so **any** API process that has Web's Data Protection keys can read a Web session cookie. Whether it gets one depends on deployment:

- **Keys.** By default they are not shared: the API persists keys to `DataProtection:KeyPath`; when that is unset it uses `C:\Wasla-keys` on Windows and the framework's default key store on other operating systems (`ApiDataProtection`; no committed configuration sets the path). Web uses `DataProtection:KeyPath` only when it is set, otherwise the default store. An operator who points both at one folder shares the key ring; [deployment.md](../operations/deployment.md#auth-nuance-for-deployers) allows that when Web and API must share protected payloads.
- **Host.** The cookie is host-only. A browser sends it to the API only when the API is served on the tenant's own host (for example behind a reverse proxy under the tenant domain). Anyone who has the cookie value can still present it with the tenant's `Host` header.

Since WAS-94 a shared key ring is safe for tenant sessions in the sense that matters: a Web session presented to the API gets exactly the Web checks (current user, active, stamp, role, stored login session, tenant from the host) and the same role policies, so a deactivated, deleted, demoted or password-reset user's old cookie, and a cookie whose session was logged out on Web (WAS-114), is rejected by the API as it is by Web, and a lower role cannot use an API write that its Web policy forbids. Sharing is still a deployment choice, not a requirement; in local development Web (`{slug}.app.wasla.local`) and API (`localhost`) are different hosts with different keys, so a Web login does **not** authenticate API calls there.

What sharing does not change: the Central Admin cookie is not registered by the API at all; Web revalidates it against CentralDb (WAS-37, [Central admin session revalidation](#central-admin-session-revalidation)). Provider HTTP clients and their cookie containers are unrelated to these sessions (WAS-95).

### Cross-site requests to the API

The API accepts a browser cookie and has state-changing endpoints, so it was checked for cross-site request forgery (WAS-94). With the current code, a cross-site or sibling-subdomain page cannot make a browser perform an authenticated API write:

- **SameSite Lax.** A different site's page cannot get the browser to attach the cookie to a cross-site `POST` or `PATCH`; Lax only sends it on top-level `GET` navigations, and no API `GET` changes state.
- **Same-site but cross-origin requests.** These come from another tenant's subdomain, or from a compromised sibling host, and SameSite does not stop them. They still cannot write:
  - The API configures no CORS, so it answers no preflight. A `PATCH` and a `POST` with `Content-Type: application/json` both need a preflight, so the browser never sends them.
  - The only requests a browser sends without a preflight are "simple" ones: a form-encoded, multipart or `text/plain` body. Every API write binds a JSON body (`[FromBody]`), so the API answers those with `415` before the action runs.
  - Responses are not readable cross-origin either, since there is no `Access-Control-Allow-Origin`.
- **Tests.** `ApiTenantSessionTests.OwnerSession_SimpleCrossSiteRequestBodies_CannotMutate` sends all five simple-body shapes with a valid Owner session and gets `415` with no change, and checks that a `PATCH` preflight gets no CORS headers.

This protection holds only while the API keeps these properties. Adding CORS with credentials, a write that accepts form or text bodies, or a `GET` that mutates would reopen the question. An antiforgery or custom-header requirement on cookie-authenticated writes would be defence in depth; it is not implemented.

## Long-lived live connections

**Source:** `src/Wasla.Web/Realtime/` (`TenantEventsHub`, `RealtimeSessionRevalidator`, `RealtimeOriginMiddleware`). Added in WAS-23; the channel itself is described in [realtime.md](realtime.md).

The live hub (`/hubs/tenant-events`) is one long request per browser tab, so the per-request check above would run only when it opens. Wasla.Web therefore checks it at connect and again while it is open:

- **Connect.** The negotiate and connect requests are normal Web requests: tenant resolution from the host, the tenant cookie (`WaslaTenant`) with its revalidation, and policy `CanReceiveLiveTenantUpdates` (the roles of `CanViewLiveScreen` and `CanManualPrint` together). A rejected or missing session is not connected; a central-admin cookie is not accepted. The groups joined come from the resolved tenant and the role, never from the client: `live-screen` for `CanViewLiveScreen`, `print-status` for `CanManualPrint`.
- **While open.** Every `Realtime:SessionRevalidationSeconds` (default 60, 1–600) each connection's principal is checked again with the same `ITenantSessionValidator` the cookie scheme uses, for the tenant the connection was resolved for, its role again against every stream the connection joined, and the connection's host is resolved again (the same `ITenantResolver` and 5-minute host cache HTTP requests use). The connection is closed when the tenant is no longer the active tenant of that host, the user was deleted or deactivated, their role, password or security stamp changed, the connection's login session was logged out (WAS-114), or the role no longer admits it. When the tenant database cannot be read the connection is closed too (fail closed). One primary-key read of `AppUsers` per open connection per interval.
- **Expiry.** The hub closes a connection when its cookie's authentication ticket expires (`CloseOnAuthenticationExpiration`).
- **After a close** the browser reconnects through negotiate, where the cookie scheme decides again, so a revoked session gets no new connection; its next page request goes to sign-in.

So a revoked session can keep an already open connection for at most one interval. In that time it can receive only its own tenant's notifications of the streams it joined (order and job ids, a print status and versions); every state it then reads goes through `GET /orders/{id}/print-state` or `GET /orders/live-data`, which are revalidated per request like any page.

**Cross-site WebSockets.** Browsers do not apply CORS to WebSockets, and the tenant cookie is sent from any same-site page (for example another tenant's subdomain). Every request under `/hubs` that carries an `Origin` header for another host is refused with 403 before tenant resolution and authentication. Only the host (and the port when the `Host` header names one) is compared, because TLS ends at the proxy. The hub has no client-callable methods, so even an admitted connection cannot write anything.

**Print Bridge devices.** Their hub (`/hubs/print-bridge`, WAS-364) uses no cookie: the device token is checked by the device API's rules at connect and again at the same interval. See [realtime.md](realtime.md#print-bridge-device-hub-was-364).

**Internal channel.** Wasla.Worker and Wasla.Api reach the hub through a loopback-only listener authenticated by a shared secret (`Realtime:Internal`), not through any tenant or user session. See [realtime.md](realtime.md#the-internal-channel-worker-and-api-to-web).

## Cookie inventory

Wasla's own cookies (WAS-141). Nothing else is registered, read or deleted as an authentication cookie; `WaslaAuthCookieInventoryTests` checks the exact set.

| Cookie | Set by | Attributes |
|--------|--------|------------|
| `.Wasla.TenantAuth` | Web and API, scheme `WaslaTenant` | HttpOnly, SameSite Lax, Path `/`, host-only, 7-day sliding; Secure: API always, Web outside Development |
| `.Wasla.CentralAdminAuth` | Web, scheme `WaslaCentralAdmin` | HttpOnly, SameSite Lax, Path `/`, host-only, 8-hour sliding; Secure outside Development |
| `.Wasla.SignupRegistration` | Web, `SignupRegistrationOwnership` | HttpOnly, SameSite Strict, Path `/`, host-only, expires with the registration; Secure outside Development |

Sign-out deletes only that audience's active cookie: tenant logout deletes `.Wasla.TenantAuth` (after revoking its stored login session, see [Tenant login sessions and logout](#tenant-login-sessions-and-logout)), Central Admin logout deletes `.Wasla.CentralAdminAuth`. The cookie names and attributes are unchanged by WAS-114. The antiforgery, request-culture and TempData cookies keep their ASP.NET Core default names.

## Password reset

### Web token flow

**Service:** `src/Wasla.Infrastructure/Services/TenantPasswordResetService.cs`

**UI:** tenant `AuthController` forgot/reset actions

**Queue (WAS-99):** `src/Wasla.Infrastructure/Services/TenantPasswordResetRequestQueue.cs` (`TenantPasswordResetRequestQueue`, `TenantPasswordResetEmailService`), registered by `AddWaslaPasswordResetRequests` in Web `Program.cs` only

Current implementation:

- Raw token length 32 bytes; SHA-256 hash stored; expiry **60 minutes**
- Emails reset link via `IEmailSender`, as the Support sender ([../operations/email.md](../operations/email.md#sender-profiles))
- **The page does not wait (WAS-99).** A valid forgot-password POST (antiforgery and the `auth-tenant-forgot-password` network limit, [Credential rate limiting](#credential-rate-limiting)) puts the request in a bounded in-memory queue and answers with the confirmation at once. The background service `TenantPasswordResetEmailService` takes the requests one at a time, each in its own DI scope, and calls `TenantPasswordResetService.RequestResetAsync`: the account lookup, the eligibility check, the token and the email. The queued request holds the tenant the server resolved (`CurrentTenant`, never a posted value), the email and a link factory that took the scheme and port from the request when it was accepted; the link's host is the tenant's primary domain. The email is written in the email language saved on the account it goes to, else Turkish, never the page's language (WAS-300, [../operations/email.md](../operations/email.md#email-language)). Token lifetime, single use and the reset form are unchanged
- Only an active user of the resolved tenant gets a token and an email. The page is the same confirmation (`Auth.ForgotPassword.ConfirmationDescription`, "if you have an account with this email address, we will send a password reset link…") for an active, inactive or unknown email, a user of another tenant, and a failed delivery: same status (200), body, headers and cookies (WAS-90). The service still distinguishes these outcomes for its logs. Since nothing is looked up or sent during the request, its duration no longer depends on the account either
- **Reset emails per account (WAS-298):** one tenant user gets at most 3 reset emails per hour (`AuthenticationRateLimiting:TenantPasswordResetEmails`, `PermitLimit` and `Window`, validated at startup like the network limits). The background sender counts the user's own reset tokens created within the window, before it invalidates the user's earlier links, writes a token or sends anything; over the limit it does none of these, and the latest link the user got keeps working. A delivery the SMTP server refused counts too, because its token is kept (marked used), so a server that refuses mail is not retried without bound; a request that ran out of its 60 seconds or was cancelled by a stop is rolled back and does not count. The visitor sees the same confirmation as for every other email, and the page answered before the count, so neither the page nor its timing shows the limit. The count is per user, from the tenant database: it holds across restarts, the same address in another tenant is another account, and an email that belongs to no user stores nothing. Reset tokens are never deleted, so no new table or key is needed; a cleanup that deleted tokens younger than the window would weaken the limit. The window may be at most 60 minutes, the lifetime of a reset link: with a longer one, someone could use up a user's emails and leave the user without a working link once the latest expired. One Web process handles its queue one request at a time, so it never passes the limit; two Web processes handling one user's requests at the same moment could each send one more
- **Full queue:** at most 100 requests wait per Web process, at most 20 of them for one tenant (WAS-298), so a flood of one tenant's page leaves room for the others. A request the full queue or its tenant's full share refuses, whatever the email, gets the form again with `Auth.ForgotPassword.TryAgain` ("could not be accepted right now, try again in a few minutes"), status `503` and `Retry-After: 60`; nothing is looked up or written. With the network limit, one tenant fills its share only from at least four client networks; five or more tenants flooded at once can still fill the whole queue
- **SMTP failure:** as before, the token of a failed delivery is marked used and the failure is logged; the next request is handled normally. Each request has 60 seconds, its SMTP exchange included, so a hanging SMTP server holds the queue for at most that long; one that runs out is rolled back (no token kept) and logged
- **Stop and restart:** the queue is in memory. When Web stops, the request being sent is cancelled and its token write rolled back, and the requests still waiting are dropped and counted in one Warning; a restart does not send them, and their visitors have to ask again. None of them had a token yet. Requests queued in one Web process are handled only by that process
- **New-password limit (WAS-296):** the reset form's POST passes antiforgery and the `auth-tenant-reset-password` network limit ([Credential rate limiting](#credential-rate-limiting)) before the token is looked up
- Completing reset replaces the tenant `AppUser` password hash and security stamp, which ends that user's existing sessions
- The used token and other unused unexpired tokens for that user are marked used
- The Web action then redirects to the login page. It does not call `SignInAsync`

### CLI

**Command:** `reset-password` (`src/Wasla.Cli/Program.cs`, `src/Wasla.Cli/CliPasswordReset.cs`)

- `--scope central` or `--scope tenant`
- Tenant scope requires `--tenant` slug or id
- Interactive password entry; dry-run supported
- Central scope updates `CentralAdminUser.PasswordHash` and `SecurityStamp`, which ends that admin's existing Central Admin sessions. Central admins have no password-reset token table in this flow. The older `reset-central-admin-password` command replaces the stamp too
- Tenant scope updates the tenant user password hash and security stamp (ending that user's Web and API sessions) and marks unused unexpired `PasswordResetToken` rows for that user as used
- Opens the tenant DB by decrypting the central tenant connection string

### Sessions after a reset

Tenant sessions ([Tenant session revalidation](#tenant-session-revalidation)) and Central Admin sessions ([Central admin session revalidation](#central-admin-session-revalidation)) are both revalidated on every request, so a password reset of either kind ends the account's existing sessions on their next request.

### API testing

`POST /api/auth/validate` validates credentials only. Wasla.Api does not expose an endpoint that signs in a browser. Web login on `{slug}.app.wasla.local` does not authenticate `localhost` API requests. See [../operations/local-development.md](../operations/local-development.md).

## Authorization hook (high level)

Tenant policies are role-gated through `TenantRoleRequirement` / `TenantRoleAuthorizationHandler` (`src/Wasla.Infrastructure/Security/TenantRoleRequirement.cs`), used by Web and API alike. The handler sees only a session that has passed [revalidation](#tenant-session-revalidation) on this request, so the role it reads is the user's current role:

- Requires resolved `CurrentTenant`
- Requires claim `TenantId` matching that tenant
- Parses role from `ClaimTypes.Role` or `"Role"` (`TenantSessionClaims`, the same strict reader the validator uses): each at most once, equal when both are present, and exactly the issued name of an assignable role

Full Owner / Manager / Kitchen / Cashier / Viewer matrix: [roles-and-permissions.md](../product/roles-and-permissions.md).

## Related docs

- [tenancy.md](tenancy.md)
- [roles-and-permissions.md](../product/roles-and-permissions.md)
- [terminology.md](../product/terminology.md)
