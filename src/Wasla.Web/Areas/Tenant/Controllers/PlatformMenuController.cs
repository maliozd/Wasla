using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.Models.Reports;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The menu screen of a platform connection (WAS-274): the live menu grouped by section, each product's sale status as
/// the provider reports it, and one product's sale status change at a time through <see cref="IPlatformCommandService"/>.
/// Owner and Manager only, for an active Orders tenant (WAS-268); every write also validates the antiforgery token. The
/// connection is the route's, looked up in the tenant's own database; another tenant's id is answered as not found.
/// Answers and badges use the shared pieces of WAS-273 (<see cref="PlatformCommandFeedback"/>,
/// <see cref="PlatformCommandBadges"/>), so a command reads the same as on the branch card. While a product's command is
/// under way, the screen asks <see cref="FollowProductStatus"/> again, which reads Wasla's database only (WAS-280).
/// One product's price is changed from its details through <see cref="IPlatformProductPriceCommandService"/> (WAS-295), with
/// the same policy, gate, antiforgery and connection checks, and followed with <see cref="FollowProductPrice"/>.
/// </summary>
/// <remarks>
/// The sidebar's "Menu and products" opens <see cref="Entry"/>, which takes no connection from the request: it shows the
/// menu of the tenant's active connection whose platform offers menu management, or an empty state when there is none.
/// With several such connections the screen offers each one's menu, at its own connection address; the connection a
/// menu read uses is always checked as the tenant's and as offering menu management before any provider call
/// (<see cref="IPlatformMenuQuery"/>). A tenant with an active Yemeksepeti connection is told that its Yemeksepeti menu is
/// edited in the Yemeksepeti Partner panel (<see cref="YemeksepetiPartnerPanel"/>, WAS-349): in place of the empty state, or
/// as a short note above a menu shown.
/// </remarks>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
[PlatformManagementRequired]
[Route("platform-management/connections/{connectionId:guid}/menu")]
public sealed class PlatformMenuController : BaseController
{
    private const string MenuPrefix = "PlatformMenu.";

    /// <summary>The menu entry's address: the sidebar's "Menu and products".</summary>
    public const string EntryPath = "/platform-management/menu";

    private const string ConnectionsPrefix = "/platform-management/connections/";

    private readonly ICurrentTenantService _currentTenant;
    private readonly IPlatformMenuQuery _menu;
    private readonly IPlatformBranchQuery _connections;
    private readonly IPlatformCommandService _commands;
    private readonly IPlatformProductPriceCommandService _prices;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _l;
    private readonly TimeProvider _time;

    public PlatformMenuController(
        ICurrentTenantService currentTenant,
        IPlatformMenuQuery menu,
        IPlatformBranchQuery connections,
        IPlatformCommandService commands,
        IPlatformProductPriceCommandService prices,
        IAuthorizationService authorization,
        IStringLocalizer<Wasla.Web.SharedResource> localizer,
        TimeProvider time)
    {
        _currentTenant = currentTenant;
        _menu = menu;
        _connections = connections;
        _commands = commands;
        _prices = prices;
        _authorization = authorization;
        _l = localizer;
        _time = time;
    }

    /// <summary>The menu screen of one connection. The branch card (WAS-273) and the screen's platform choice link to it.</summary>
    public static string MenuPath(Guid connectionId) => $"{ConnectionsPrefix}{connectionId:D}/menu";

    /// <summary>
    /// True for the menu entry and for a connection's menu screen, with whatever follows them: the sidebar marks
    /// "Menu and products" current there, and "Branches" on the rest of platform management.
    /// </summary>
    public static bool IsMenuPage(string path)
    {
        if (path.Equals(EntryPath, StringComparison.OrdinalIgnoreCase) || path.StartsWith(EntryPath + "/", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!path.StartsWith(ConnectionsPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        // {connectionId}/menu, then nothing or a sub-path.
        var rest = path[ConnectionsPrefix.Length..].Split('/');
        return rest.Length >= 2 && Guid.TryParse(rest[0], out _) && rest[1].Equals("menu", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The sidebar's entry. The connection is chosen here from the tenant's own connections, never from the request: the
    /// active ones whose platform offers menu management, in the platforms' order. None gives the empty state and reads
    /// nothing from a platform; one gives its menu; several give the first one's menu and a choice of the others.
    /// </summary>
    [HttpGet("~" + EntryPath)]
    public async Task<IActionResult> Entry(bool refresh, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();

        var list = await _connections.ListConnectionsAsync(tenant.Id, ct);
        if (!list.Available)
            return NotFound();

        var menus = MenuConnections(list);
        if (menus.Count == 0)
        {
            return View("Index", new PlatformMenuViewModel
            {
                NoMenuConnection = true,
                NoPlatform = list.Connections.Count == 0,
                // An active Yemeksepeti connection gets where its menu is edited in place of the generic empty state (WAS-349).
                YemeksepetiMenuInPartnerPanel = YemeksepetiPartnerPanel.AppliesToAny(list),
                // The link to the connections page is offered only to whom that page admits (Owner), as on the branch page.
                CanManagePlatformConnections = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings)).Succeeded
            });
        }

        return await MenuAsync(tenant.Id, menus[0].ConnectionId, refresh, EntryPath, list, ct);
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(Guid connectionId, bool refresh, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();

        return await MenuAsync(tenant.Id, connectionId, refresh, MenuPath(connectionId), connections: null, ct);
    }

    /// <summary>The tenant's active connections whose platform offers menu management, in the list's (the platforms') order.</summary>
    private static IReadOnlyList<PlatformManagedConnection> MenuConnections(PlatformManagedConnectionList list) =>
        list.Available ? list.Connections.Where(c => c.IsActive && c.SupportsMenu).ToList() : [];

    /// <param name="pagePath">The page's own address, which Refresh opens again.</param>
    /// <param name="connections">The tenant's connections when the caller has read them; null reads them here.</param>
    private async Task<IActionResult> MenuAsync(
        Guid tenantId, Guid connectionId, bool refresh, string pagePath, PlatformManagedConnectionList? connections, CancellationToken ct)
    {
        // The menu read checks the tenant, the connection (this tenant's, active) and the platform's menu capability before
        // any provider call.
        var result = await _menu.ReadMenuAsync(new PlatformMenuReadRequest(tenantId, connectionId, refresh), ct);
        if (result.Answer is PlatformMenuReadAnswer.NotAvailable or PlatformMenuReadAnswer.ConnectionNotFound)
            return NotFound();

        // The choice of platform and the Yemeksepeti note (WAS-349), from the tenant's own database only, for a page that
        // is shown: one list for both.
        connections ??= await _connections.ListConnectionsAsync(tenantId, ct);
        var menus = MenuConnections(connections);

        var notice = result.Answer switch
        {
            PlatformMenuReadAnswer.ConnectionInactive => Text(PlatformCommandText.ConnectionInactive),
            PlatformMenuReadAnswer.CapabilityNotSupported => Text(PlatformCommandText.CapabilityNotSupported),
            PlatformMenuReadAnswer.ReadFailed => Text(result.Failure switch
            {
                PlatformMenuReadFailure.Throttled => MenuPrefix + "ReadFailed.Throttled",
                PlatformMenuReadFailure.AuthFailed => MenuPrefix + "ReadFailed.AuthFailed",
                PlatformMenuReadFailure.NotSupported => MenuPrefix + "ReadFailed.NotSupported",
                PlatformMenuReadFailure.Rejected => MenuPrefix + "ReadFailed.Rejected",
                _ => MenuPrefix + "ReadFailed.Unknown"
            }),
            _ => null
        };

        var menu = result.Menu;
        var now = Now();
        var model = new PlatformMenuViewModel
        {
            ConnectionId = connectionId,
            PlatformName = result.Platform is { } platform ? Text(ReportFormat.PlatformKey(platform)) : string.Empty,
            Platforms = menus.Count > 1
                ? menus.Select(c => new PlatformMenuViewModel.PlatformChoice(
                        Text(ReportFormat.PlatformKey(c.Platform)), MenuPath(c.ConnectionId), c.ConnectionId == connectionId))
                    .ToList()
                : [],
            // A press always goes to the connection's own address, whichever page shows its menu.
            ProductStatusUrl = MenuPath(connectionId) + "/product-status",
            RefreshUrl = pagePath + "?refresh=true",
            SupportsPrice = result.SupportsPrice,
            ProductPriceUrl = result.SupportsPrice ? MenuPath(connectionId) + "/product-price" : string.Empty,
            // The branch a price request changes. Wasla stores no branch name and the menu read carries none, and opening the
            // menu makes no branch call for one: the dialog names the platform and "the connected branch". The branch
            // itself is confirmed at the provider when a price is sent (IPlatformProductPriceCommandService).
            BranchText = result.SupportsPrice && result.Platform is { } branchPlatform
                ? _l[PlatformPriceText.DialogBranchValue, Text(ReportFormat.PlatformKey(branchPlatform)), Text(PlatformPriceText.DialogBranchConnected)].Value
                : string.Empty,
            PriceExample = PlatformPriceInput.Format(ExamplePrice, CultureInfo.CurrentCulture),
            Notice = notice,
            HasMenu = menu is not null,
            YemeksepetiMenuInPartnerPanel = YemeksepetiPartnerPanel.AppliesToAny(connections),
            ReadAtIso = menu is null ? null : UtcTimestampPresentation.ToIso(menu.ReadAt),
            ReadAtText = menu is null
                ? null
                : _l[menu.FromCache ? MenuPrefix + "ReadAtCached" : MenuPrefix + "ReadAt", TimeText(menu.ReadAt)].Value,
            // The provider was not read because of the refresh interval (WAS-297): when it is read again, as a clock time
            // that stays true while the page is open. Not an error; a line of its own, which the script copies nowhere. The
            // time keeps its parts on one line ("12:32:43 م", "12:32:43 PM").
            RefreshNote = result.NextRefreshAt is { } next
                ? _l[
                    MenuPrefix + "RefreshAvailableAt",
                    PlatformBranchCardPresenter.Time(next).Local.ToString("T", CultureInfo.CurrentCulture).Replace(' ', '\u00A0')].Value
                : null,
            ProductCount = menu?.ProductCount ?? 0,
            Sections = menu is null ? [] : Sections(menu, now)
        };

        return View("Index", model);
    }

    /// <summary>
    /// One press: the product id and status from the form, the connection from the route, the tenant and user from the
    /// session. Answers JSON for the page's script; status codes as <see cref="PlatformCommandFeedback.StatusCodeFor"/>.
    /// </summary>
    [HttpPost("product-status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetProductStatus(Guid connectionId, [FromForm] PlatformProductStatusForm form, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();

        PlatformTargetStatus? target = form.Status switch
        {
            "active" => PlatformTargetStatus.Active,
            "passive" => PlatformTargetStatus.Passive,
            _ => null
        };
        if (target is null)
            return Invalid();

        // The command service checks the product id and the key itself (InvalidRequest) before anything is recorded.
        var result = await _commands.SetProductSaleStatusAsync(
            new PlatformProductCommandRequest(tenant.Id, connectionId, CurrentUserId, form.ProductId ?? string.Empty, target.Value, form.IdempotencyKey ?? string.Empty),
            ct);

        var status = PlatformCommandFeedback.StatusCodeFor(result.Answer);
        if (status == StatusCodes.Status404NotFound)
            return NotFound();
        if (status == StatusCodes.Status400BadRequest)
            return Invalid();

        return StatusCode(status, BuildResponse(result));
    }

    /// <summary>
    /// The screen's check while a product's command is under way (WAS-280): the product's stored state, answered as a press
    /// is. It sends nothing to the platform and reads nothing from it, nor from the menu cache; the Worker's verification
    /// reads keep the stored state current. The product's latest command counts; <c>inProgress</c> in the answer says
    /// whether to ask again.
    /// </summary>
    [HttpGet("product-status")]
    public async Task<IActionResult> FollowProductStatus(Guid connectionId, string? productId, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();
        if (!PlatformCommandRequestLimits.IsProductId(productId))
            return Invalid();

        var stored = await _menu.ReadStoredProductAsync(new PlatformStoredProductRequest(tenant.Id, connectionId, productId!), ct);
        Response.Headers.CacheControl = "no-store";
        return stored.Answer switch
        {
            PlatformMenuReadAnswer.Read => Ok(BuildFollowResponse(stored)),
            // The connection was deactivated or lost its menu management meanwhile: the screen stops asking and says so.
            PlatformMenuReadAnswer.ConnectionInactive => Ok(Stopped(PlatformCommandText.ConnectionInactive)),
            PlatformMenuReadAnswer.CapabilityNotSupported => Ok(Stopped(PlatformCommandText.CapabilityNotSupported)),
            _ => NotFound()
        };
    }

    /// <summary>
    /// One press of the price dialog (WAS-295): the product id, the price as typed in the page's language and the press's
    /// key from the form; the connection from the route; the tenant and user from the session. The price is read and
    /// checked here (<see cref="PlatformPriceInput"/>, <see cref="PlatformPriceLimits"/>) and again by the command service,
    /// which also checks the branch, the product and any earlier request of the product before anything is sent.
    /// </summary>
    [HttpPost("product-price")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetProductPrice(Guid connectionId, [FromForm] PlatformProductPriceForm form, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();

        if (!PlatformPriceInput.TryParse(form.Price, CultureInfo.CurrentCulture, out var price) || !PlatformPriceLimits.IsValidPrice(price))
        {
            return BadRequest(new PlatformProductPriceResponse
            {
                Tone = Tone(PlatformCommandTone.Danger),
                Message = InvalidPriceText(),
                FieldError = InvalidPriceText(),
                Refused = true
            });
        }

        var result = await _prices.SetProductPriceAsync(
            new PlatformProductPriceCommandRequest(tenant.Id, connectionId, CurrentUserId, form.ProductId ?? string.Empty, price, form.IdempotencyKey ?? string.Empty),
            ct);

        var status = PlatformPriceFeedback.StatusCodeFor(result.Answer);
        if (status == StatusCodes.Status404NotFound)
            return NotFound();
        if (status == StatusCodes.Status400BadRequest)
        {
            return BadRequest(new PlatformProductPriceResponse
            {
                Tone = Tone(PlatformCommandTone.Danger),
                Message = Text(PlatformCommandText.Invalid),
                Refused = true,
                NextKey = PlatformCommandIdempotencyKey.New()
            });
        }

        return Ok(BuildPriceResponse(result));
    }

    /// <summary>
    /// The screen's check while a product's price request is under way (WAS-295): the product's latest price command and
    /// the last price a provider read showed, from Wasla's database only. It sends nothing to the platform.
    /// </summary>
    [HttpGet("product-price")]
    public async Task<IActionResult> FollowProductPrice(Guid connectionId, string? productId, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();
        if (!PlatformCommandRequestLimits.IsProductId(productId))
            return BadRequest();

        var stored = await _menu.ReadStoredPriceAsync(new PlatformStoredProductRequest(tenant.Id, connectionId, productId!), ct);
        Response.Headers.CacheControl = "no-store";
        return stored.Answer switch
        {
            PlatformMenuReadAnswer.Read => Ok(PriceState(stored.Latest, stored.Latest?.Status == PlatformCommandStatus.Verified ? stored.Observed : null, nextKey: null)),
            PlatformMenuReadAnswer.ConnectionInactive => Ok(new PlatformProductPriceResponse { Tone = Tone(PlatformCommandTone.Danger), Message = Text(PlatformCommandText.ConnectionInactive) }),
            PlatformMenuReadAnswer.CapabilityNotSupported => Ok(new PlatformProductPriceResponse { Tone = Tone(PlatformCommandTone.Danger), Message = Text(PlatformCommandText.CapabilityNotSupported) }),
            _ => NotFound()
        };
    }

    private PlatformProductPriceResponse BuildPriceResponse(PlatformPriceCommandResult result)
    {
        // A refusal: nothing was recorded or sent for this press. The dialog says why and stays open; a request of the
        // product that answered (under way, unresolved, needing review) keeps the badges it has.
        if (PlatformPriceFeedback.Refusal(result.Answer) is { } refusal)
        {
            return new PlatformProductPriceResponse
            {
                Tone = Tone(refusal.Tone),
                Message = Text(refusal.ResourceKey),
                Refused = true,
                NextKey = PlatformCommandIdempotencyKey.New()
            };
        }

        if (result.Answer == PlatformCommandAnswer.AlreadyInTarget)
        {
            var observed = result.Observed;
            return new PlatformProductPriceResponse
            {
                Tone = Tone(PlatformCommandTone.Success),
                Message = Text(PlatformPriceText.Already),
                // Nothing was sent, but nothing needs to be: the dialog closes and the details say so, with the read.
                Price = observed is null ? null : OrderUiHelper.FormatMoney(observed.Price),
                PriceInput = observed is null ? null : PlatformPriceInput.Format(observed.Price, CultureInfo.CurrentCulture),
                PriceReadAt = observed is null ? null : UtcTimestampPresentation.ToIso(observed.ObservedAt),
                NextKey = PlatformCommandIdempotencyKey.New()
            };
        }

        // A recorded command (this press's, or the same price already under way): its state, and the price only from the
        // read that verified it. The price on screen stays the last one read until then.
        var command = result.Command;
        var verified = command is { Status: PlatformCommandStatus.Verified, ReadBackPrice: { } readPrice, ReadBackAt: { } readAt }
            ? new PlatformPriceObservation(readPrice, readAt)
            : null;
        return PriceState(command, verified, PlatformCommandIdempotencyKey.New());
    }

    /// <param name="verified">The provider read that verified the command, the only price the screen may apply.</param>
    private PlatformProductPriceResponse PriceState(PlatformPriceCommandSummary? command, PlatformPriceObservation? verified, string? nextKey)
    {
        var now = Now();
        var badges = PlatformPriceFeedback.Badges(command, now);
        var message = command is null ? null : PlatformPriceFeedback.ForCommand(command, now);
        return new PlatformProductPriceResponse
        {
            Tone = Tone(message?.Tone ?? PlatformCommandTone.Info),
            Message = message is null ? string.Empty : Text(message.ResourceKey),
            Price = verified is null ? null : OrderUiHelper.FormatMoney(verified.Price),
            PriceInput = verified is null ? null : PlatformPriceInput.Format(verified.Price, CultureInfo.CurrentCulture),
            PriceReadAt = verified is null ? null : UtcTimestampPresentation.ToIso(verified.ObservedAt),
            Badges = badges.Select(b => new PlatformProductStatusResponse.Badge(b.Kind.ToString(), Text(b.ResourceKey), b.CssClass)).ToList(),
            Request = badges.Count > 0 && command is not null ? PriceRequestText(command) : null,
            NextKey = nextKey,
            InProgress = PlatformPriceFeedback.IsInProgress(command, now)
        };
    }

    private string PriceRequestText(PlatformPriceCommandSummary command) =>
        _l[PlatformPriceText.Request, OrderUiHelper.FormatMoney(command.TargetPrice), TimeText(command.CreatedAt)].Value;

    private string InvalidPriceText() =>
        _l[PlatformPriceText.Invalid, OrderUiHelper.FormatMoney(PlatformPriceLimits.MaxPrice), PlatformPriceInput.Format(ExamplePrice, CultureInfo.CurrentCulture)].Value;

    /// <summary>The example price the dialog and its error show, in the page's language.</summary>
    private const decimal ExamplePrice = 154.90m;

    private IActionResult Invalid() => BadRequest(new PlatformProductStatusResponse
    {
        Tone = Tone(PlatformCommandTone.Danger),
        Message = Text(PlatformCommandText.Invalid),
        NextKey = PlatformCommandIdempotencyKey.New()
    });

    private PlatformProductStatusResponse BuildResponse(PlatformCommandResult result)
    {
        var now = Now();
        var message = PlatformCommandFeedback.ForAnswer(result, now)
                      ?? new PlatformCommandMessage(PlatformCommandTone.Warning, PlatformCommandText.ResultUncertain);
        var command = result.Command;

        // Only a provider read gives the status: this command's read-back, else the target's last observation, which the
        // script applies only when it is newer than the read the row shows.
        (PlatformTargetStatus Status, DateTime At)? read = command is { ReadBackStatus: { } readBack, ReadBackAt: { } readBackAt }
            ? (readBack, readBackAt)
            : result.Observed is { } observed
                ? (observed.Status, observed.ObservedAt)
                : null;

        // The badges as the target's stored request will show them on the next open. A refusal (busy, inactive) and a
        // superseded repeat leave them as they are.
        IReadOnlyList<PlatformCommandBadge>? badges = result.Answer switch
        {
            PlatformCommandAnswer.AlreadyInTarget => [],
            PlatformCommandAnswer.CommandRecorded when command is { Status: not PlatformCommandStatus.Superseded } => PlatformCommandBadges.For(
                new PlatformTargetRequestView(
                    Reconciliation: null,
                    command.TargetStatus,
                    command.CreatedAt,
                    new PlatformLatestCommandView(
                        command.Id, command.TargetStatus, command.Status, command.Outcome, command.CreatedAt, command.ReadBackAt, command.NextReadAt)),
                now),
            _ => null
        };

        // A command still under way is followed: the screen keeps the product's actions disabled and asks again (WAS-280).
        var inProgress = result.Answer == PlatformCommandAnswer.CommandRecorded
                         && command is not null
                         && PlatformCommandWindow.IsInProgress(command.Status, command.CreatedAt, command.NextReadAt, now);

        return new PlatformProductStatusResponse
        {
            Tone = Tone(message.Tone),
            Message = Text(message.ResourceKey),
            Status = read is { } s ? StatusToken(s.Status) : null,
            StatusLabel = read is { } l ? StatusLabel(l.Status) : null,
            StatusReadAt = read is { } i ? UtcTimestampPresentation.ToIso(i.At) : null,
            StatusReadAtText = read is { } t ? _l[MenuPrefix + "ReadAtShort", TimeText(t.At)].Value : null,
            Badges = badges?.Select(b => new PlatformProductStatusResponse.Badge(b.Kind.ToString(), Text(b.ResourceKey), b.CssClass)).ToList(),
            Request = badges is { Count: > 0 } && command is not null ? RequestText(command.TargetStatus, command.CreatedAt) : null,
            // A press that got an answer is finished: the next press is a new request.
            NextKey = PlatformCommandIdempotencyKey.New(),
            InProgress = inProgress
        };
    }

    /// <summary>
    /// The answer to a check (WAS-280), from the product's stored state: its latest command's message, the last provider
    /// read Wasla stored (the script applies it only when it is newer than the row's), and the badges.
    /// </summary>
    private PlatformProductStatusResponse BuildFollowResponse(PlatformStoredProductResult stored)
    {
        var now = Now();
        var request = stored.Request ?? PlatformTargetRequestView.None;
        var latest = request.LatestCommand;
        var message = latest is null
            ? null
            : PlatformCommandFeedback.ForCommand(latest.Status, latest.Outcome, latest.TargetStatus, latest.AwaitsVerification(now));
        var badges = PlatformCommandBadges.For(request, now);
        var inProgress = latest is not null && latest.IsInProgress(now);
        var observed = stored.Observed;

        return new PlatformProductStatusResponse
        {
            Tone = Tone(message?.Tone ?? PlatformCommandTone.Info),
            Message = message is null ? string.Empty : Text(message.ResourceKey),
            Status = observed is null ? null : StatusToken(observed.Status),
            StatusLabel = observed is null ? null : StatusLabel(observed.Status),
            StatusReadAt = observed is null ? null : UtcTimestampPresentation.ToIso(observed.ObservedAt),
            StatusReadAtText = observed is null ? null : _l[MenuPrefix + "ReadAtShort", TimeText(observed.ObservedAt)].Value,
            Badges = badges.Select(b => new PlatformProductStatusResponse.Badge(b.Kind.ToString(), Text(b.ResourceKey), b.CssClass)).ToList(),
            Request = badges.Count > 0 && request.DesiredStatus is { } desired ? RequestText(desired, request.DesiredAt) : null,
            // A check is not a press: the row keeps its key.
            NextKey = null,
            InProgress = inProgress
        };
    }

    private PlatformProductStatusResponse Stopped(string key) => new()
    {
        Tone = Tone(PlatformCommandTone.Danger),
        Message = Text(key),
        InProgress = false
    };

    private IReadOnlyList<PlatformMenuViewModel.MenuSection> Sections(PlatformMenuOverview menu, DateTime now)
    {
        var sections = new List<PlatformMenuViewModel.MenuSection>();
        var productIndex = 0;
        PlatformMenuViewModel.MenuSection Section(int index, string title, IReadOnlyList<PlatformMenuProductOverview> products) => new()
        {
            DomId = $"menu-section-{index}",
            Title = title,
            Products = products.Select(p => Product(p, productIndex++, menu.ReadAt, now)).ToList()
        };

        for (var i = 0; i < menu.Sections.Count; i++)
        {
            var section = menu.Sections[i];
            sections.Add(Section(i, string.IsNullOrWhiteSpace(section.Name) ? Text(MenuPrefix + "SectionUnnamed") : section.Name, section.Products));
        }

        if (menu.UnsectionedProducts.Count > 0)
            sections.Add(Section(menu.Sections.Count, Text(MenuPrefix + "OtherProducts"), menu.UnsectionedProducts));

        return sections;
    }

    private PlatformMenuViewModel.MenuProduct Product(PlatformMenuProductOverview product, int index, DateTime menuReadAt, DateTime now)
    {
        var badges = PlatformCommandBadges.For(product.Request, now);
        // A command still under way when the page opens is followed again (WAS-280), with its message shown.
        var latest = product.Request?.LatestCommand;
        var inProgress = latest is not null && latest.IsInProgress(now);
        // A result that stayed uncertain once its verification reads ended (Figma Ö1) keeps its message in the row, with the
        // time of the read the row's status comes from: the operator sees what the platform last showed, and when.
        var uncertain = !inProgress && latest is { Status: PlatformCommandStatus.Unknown };
        var progress = inProgress || uncertain
            ? PlatformCommandFeedback.ForCommand(latest!.Status, latest.Outcome, latest.TargetStatus, latest.AwaitsVerification(now))
            : null;
        var readAt = product.StatusReadAt is { } later ? later : uncertain ? menuReadAt : (DateTime?)null;
        // The price request's state beside the price (WAS-295); its message only while it has a badge.
        var priceBadges = PlatformPriceFeedback.Badges(product.PriceRequest, now);
        var priceMessage = priceBadges.Count > 0 && product.PriceRequest is { } pending ? PlatformPriceFeedback.ForCommand(pending, now) : null;
        string? warning = null;
        if (product.RequiredFreeOptionGroups.Count > 0)
        {
            var groups = string.Join(", ", product.RequiredFreeOptionGroups.Select(g =>
                string.IsNullOrWhiteSpace(g) ? Text(MenuPrefix + "RequiredChoiceUnnamed") : g));
            warning = _l[MenuPrefix + "FreeOptionWarning", groups].Value;
        }

        return new PlatformMenuViewModel.MenuProduct
        {
            DomId = $"menu-product-{index}",
            ProductId = product.Id,
            Name = string.IsNullOrWhiteSpace(product.Name) ? Text(MenuPrefix + "ProductUnnamed") : product.Name,
            Description = product.Description,
            Price = product.Price is { } price ? OrderUiHelper.FormatMoney(price) : null,
            PriceIsZero = product.Price == 0m,
            StatusToken = StatusToken(product.Status),
            StatusLabel = StatusLabel(product.Status),
            ReadAtIso = UtcTimestampPresentation.ToIso(product.StatusReadAt ?? menuReadAt),
            ReadAtText = readAt is { } shownRead ? _l[MenuPrefix + "ReadAtShort", TimeText(shownRead)].Value : null,
            // An unrecognized status offers both: the operator decides, and the provider's answer counts.
            OffersPutOnSale = product.Status != PlatformTargetStatus.Active,
            OffersTakeOffSale = product.Status != PlatformTargetStatus.Passive,
            FreeOptionWarning = warning,
            Badges = badges,
            RequestText = badges.Count > 0 && product.Request is { DesiredStatus: { } desired } request
                ? RequestText(desired, request.DesiredAt)
                : null,
            IdempotencyKey = PlatformCommandIdempotencyKey.New(),
            InProgress = inProgress,
            ProgressMessage = progress is null ? null : Text(progress.ResourceKey),
            ProgressTone = progress is null ? null : Tone(progress.Tone),
            PriceInput = product.Price is { } input ? PlatformPriceInput.Format(input, CultureInfo.CurrentCulture) : null,
            PriceBadges = priceBadges,
            PriceRequestText = priceBadges.Count > 0 && product.PriceRequest is { } priceRequest ? PriceRequestText(priceRequest) : null,
            PriceInProgress = PlatformPriceFeedback.IsInProgress(product.PriceRequest, now),
            PriceMessage = priceMessage is null ? null : Text(priceMessage.ResourceKey),
            PriceMessageTone = priceMessage is null ? null : Tone(priceMessage.Tone),
            PriceKey = PlatformCommandIdempotencyKey.New()
        };
    }

    private string? RequestText(PlatformTargetStatus desired, DateTime? at)
    {
        var key = desired switch
        {
            PlatformTargetStatus.Active => MenuPrefix + "Request.Active",
            PlatformTargetStatus.Passive => MenuPrefix + "Request.Passive",
            _ => null
        };
        return key is null || at is not { } time ? null : _l[key, TimeText(time)].Value;
    }

    /// <summary>A stored UTC time as the branch card shows it: Turkey local time, with the date only when it is not today.</summary>
    private static string TimeText(DateTime utc)
    {
        var time = PlatformBranchCardPresenter.Time(utc);
        return time.Local.ToString(DateOnly.FromDateTime(time.Local) == time.Today ? "t" : "g", CultureInfo.CurrentCulture);
    }

    private static string StatusToken(PlatformTargetStatus status) => status switch
    {
        PlatformTargetStatus.Active => "active",
        PlatformTargetStatus.Passive => "passive",
        _ => "unknown"
    };

    private string StatusLabel(PlatformTargetStatus status) => Text(status switch
    {
        PlatformTargetStatus.Active => MenuPrefix + "Status.Active",
        PlatformTargetStatus.Passive => MenuPrefix + "Status.Passive",
        _ => MenuPrefix + "Status.Unknown"
    });

    private static string Tone(PlatformCommandTone tone) => tone switch
    {
        PlatformCommandTone.Success => "success",
        PlatformCommandTone.Warning => "warning",
        PlatformCommandTone.Danger => "danger",
        _ => "info"
    };

    private string Text(string key) => _l[key].Value;

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
