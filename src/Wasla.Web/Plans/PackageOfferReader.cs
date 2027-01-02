using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Billing;
using Wasla.Application.Abstractions.Plans;
using Wasla.Infrastructure.Options;
using Wasla.Web.Formatting;
using Wasla.Web.Models.Plans;
using Wasla.Web.Security;

namespace Wasla.Web.Plans;

/// <summary>What a Starter business reads about Pro: the price a Central Admin set, and whom to ask.</summary>
public sealed class PackageOfferReader(
    IBillingPlanPriceReader prices,
    IAuthorizationService authorization,
    IOptions<SignupOptions> support,
    ILogger<PackageOfferReader> logger)
{
    public async Task<PackageOfferModel> ReadAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        BillingPriceQuote? price = null;
        try
        {
            price = PlanPriceText.Find(await prices.GetPricesInEffectAsync(ct), WaslaPlanCodes.Pro, PlanPriceText.Monthly);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The page says the rest without the price, never with a built-in amount.
            logger.LogWarning("The Pro price could not be read ({ExceptionType}).", ex.GetType().Name);
        }

        var mayDecide = (await authorization.AuthorizeAsync(user, TenantPolicies.CanManageTenantSettings)).Succeeded;
        return new PackageOfferModel(price, support.Value.SupportEmail, mayDecide);
    }
}
