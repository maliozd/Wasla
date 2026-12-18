using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.Web.Security;

public static class WebAuthenticationRateLimiting
{
    /// <summary>Set in ViewData when a login form is shown again because its attempt was rate limited.</summary>
    public const string RateLimitedViewDataKey = "Wasla.AuthenticationRateLimited";

    /// <summary>
    /// The tenant and Central Admin login limits (<see cref="CredentialAttemptLimitAttribute"/> and the account backoff)
    /// and the forgot-password, reset-password, signup, contact and pilot form limits (<see cref="AuthenticationRateLimitAttribute"/>).
    /// </summary>
    public static IServiceCollection AddWaslaWebAuthenticationRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddWaslaCredentialAttemptProtection(configuration);
        services.TryAddSingleton<WebAuthenticationRateLimiter>();
        // Web deletes the expired account backoff records; Api only reads and writes them.
        services.AddHostedService<AuthenticationBackoffCleanupService>();
        return services;
    }

    /// <summary>
    /// The form of a rate-limited action again, with status 429 and the rate-limited flag the views show their message
    /// for. The caller has already set <c>Retry-After</c> (<see cref="AuthenticationRateLimiting.ApplyRejection"/>).
    /// </summary>
    public static ViewResult RateLimitedView(Controller controller, object? model)
    {
        controller.ViewData[RateLimitedViewDataKey] = true;
        var result = controller.View(model);
        result.StatusCode = StatusCodes.Status429TooManyRequests;
        return result;
    }

    /// <summary>
    /// The answer to a login whose account is cooling down (<see cref="IAccountAuthenticationBackoff"/>): exactly the
    /// page and headers of the per-network limit, so neither the limit that applied nor anything about the account can
    /// be told from it. The attempt is reported as not checked, so it uses none of the network's failures.
    /// </summary>
    public static ViewResult AccountCoolingDown(Controller controller, object? model, string policy, AccountBackoffDecision decision)
    {
        RefuseCoolingDownAccount(controller, policy, decision);
        return RateLimitedView(controller, model);
    }

    /// <summary>
    /// What <see cref="AccountCoolingDown"/> does before it shows the page, for an action that builds its page itself:
    /// the attempt uses none of the network's failures, the response gets the status and headers of the per-network
    /// limit, the refusal is logged, and the rate-limited flag is set for the view.
    /// </summary>
    public static void RefuseCoolingDownAccount(Controller controller, string policy, AccountBackoffDecision decision)
    {
        var context = controller.HttpContext;
        CredentialAttempts.Complete(context, CredentialAttemptResult.NotChecked);
        AuthenticationRateLimiting.ApplyRejection(context.Response, decision.RetryAfter);
        AuthenticationRateLimiting.LogAccountCooldown(context, policy, decision);
        controller.ViewData[RateLimitedViewDataKey] = true;
    }
}

/// <summary>
/// One partitioned limiter per Web forgot-password, reset-password, signup, contact and pilot policy, for the life of the process. The
/// login policies use <see cref="CredentialAttemptLimiter"/> instead.
/// </summary>
public sealed class WebAuthenticationRateLimiter : IDisposable
{
    private readonly AuthenticationRateLimitOptions _options;
    private readonly Dictionary<string, PartitionedRateLimiter<HttpContext>> _limiters;

    public WebAuthenticationRateLimiter(IOptions<AuthenticationRateLimitOptions> options)
    {
        _options = options.Value;
        _limiters = new Dictionary<string, PartitionedRateLimiter<HttpContext>>(StringComparer.Ordinal)
        {
            [AuthenticationRateLimitPolicies.TenantForgotPassword] = Create(AuthenticationRateLimitPolicies.TenantForgotPassword),
            [AuthenticationRateLimitPolicies.TenantResetPassword] = Create(AuthenticationRateLimitPolicies.TenantResetPassword),
            [AuthenticationRateLimitPolicies.SignupSubmission] = Create(AuthenticationRateLimitPolicies.SignupSubmission),
            [AuthenticationRateLimitPolicies.SignupCheckout] = Create(AuthenticationRateLimitPolicies.SignupCheckout),
            [AuthenticationRateLimitPolicies.ContactSubmission] = Create(AuthenticationRateLimitPolicies.ContactSubmission),
            [AuthenticationRateLimitPolicies.PilotApplication] = Create(AuthenticationRateLimitPolicies.PilotApplication),
            [AuthenticationRateLimitPolicies.PilotApplicationStore] = Create(AuthenticationRateLimitPolicies.PilotApplicationStore),
            [AuthenticationRateLimitPolicies.SignupDraftSave] = Create(AuthenticationRateLimitPolicies.SignupDraftSave),
            [AuthenticationRateLimitPolicies.SignupDraftCreation] = Create(AuthenticationRateLimitPolicies.SignupDraftCreation),
            [AuthenticationRateLimitPolicies.SignupPhoneSend] = Create(AuthenticationRateLimitPolicies.SignupPhoneSend),
            [AuthenticationRateLimitPolicies.SignupPhoneVerify] = Create(AuthenticationRateLimitPolicies.SignupPhoneVerify),
            [AuthenticationRateLimitPolicies.SignupAddressAvailability] = Create(AuthenticationRateLimitPolicies.SignupAddressAvailability)
        };
    }

    public AuthenticationRateLimitRule Rule(string policy) => _options.For(policy);

    /// <summary>Takes one permit from the request's partition, or a failed lease when the window is used up.</summary>
    public RateLimitLease AttemptAcquire(string policy, HttpContext context) => _limiters[policy].AttemptAcquire(context);

    public void Dispose()
    {
        foreach (var limiter in _limiters.Values)
            limiter.Dispose();
    }

    private PartitionedRateLimiter<HttpContext> Create(string policy)
    {
        var rule = _options.For(policy);
        return PartitionedRateLimiter.Create<HttpContext, string>(
            context => AuthenticationRateLimiting.Partition(policy, rule, context));
    }
}

/// <summary>
/// Limits a login, signup or checkout POST action. It runs after antiforgery validation and model binding and before the
/// action, so an attempt over the limit never reaches the action's work (no credential check, no password hash, no
/// database write). By default that attempt gets the action's own view with status 429, <c>Retry-After</c> and the
/// rate-limited flag in ViewData, the submitted form kept and the password not echoed; a controller that implements
/// <see cref="IAuthenticationRateLimitResponder"/> builds the page itself. The answer is the same for every email, so
/// it does not reveal whether an account exists.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class AuthenticationRateLimitAttribute : TypeFilterAttribute
{
    public AuthenticationRateLimitAttribute(string policy)
        : base(typeof(AuthenticationRateLimitFilter))
    {
        Policy = policy;
        Arguments = [policy];
    }

    public string Policy { get; }
}

internal sealed class AuthenticationRateLimitFilter(string policy, WebAuthenticationRateLimiter limiter) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        using var lease = limiter.AttemptAcquire(policy, context.HttpContext);
        if (lease.IsAcquired)
        {
            await next();
            return;
        }

        if (context.Controller is not Controller controller)
            throw new InvalidOperationException($"{nameof(AuthenticationRateLimitAttribute)} applies to MVC view controllers only.");

        var retryAfter = AuthenticationRateLimiting.RetryAfter(lease, limiter.Rule(policy));
        AuthenticationRateLimiting.ApplyRejection(context.HttpContext.Response, retryAfter);
        AuthenticationRateLimiting.LogRejection(context.HttpContext, policy, retryAfter);

        controller.ViewData[WebAuthenticationRateLimiting.RateLimitedViewDataKey] = true;
        if (controller is IAuthenticationRateLimitResponder responder)
        {
            context.Result = await responder.RateLimitedAsync(context);
            return;
        }

        context.Result = WebAuthenticationRateLimiting.RateLimitedView(controller, BoundModel(context));
    }

    internal static object? BoundModel(ActionExecutingContext context) =>
        context.ActionArguments.Values.FirstOrDefault(value => value is not CancellationToken);
}

/// <summary>
/// Limits a login POST action per network (<see cref="CredentialAttemptLimiter"/>, WAS-99): a fixed number of attempts and
/// a smaller number of failed ones per window; an attempt that finds the failures taken up only by checks still running
/// waits for them. It runs after antiforgery validation and model binding and before the action. An attempt it lets
/// through counts as failed unless the action reports otherwise
/// (<see cref="CredentialAttempts.Complete"/>); an attempt over a limit gets the action's own view with status 429,
/// <c>Retry-After</c> and the rate-limited flag, the submitted form kept and the password not echoed, the same for
/// every email.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class CredentialAttemptLimitAttribute : TypeFilterAttribute
{
    public CredentialAttemptLimitAttribute(string policy)
        : base(typeof(CredentialAttemptLimitFilter))
    {
        if (!AuthenticationRateLimitPolicies.IsCredentialCheck(policy))
            throw new ArgumentOutOfRangeException(nameof(policy), policy, "Not a password-check policy.");
        Policy = policy;
        Arguments = [policy];
    }

    public string Policy { get; }
}

internal sealed class CredentialAttemptLimitFilter(string policy, CredentialAttemptLimiter limiter) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.Controller is not Controller controller)
            throw new InvalidOperationException($"{nameof(CredentialAttemptLimitAttribute)} applies to MVC view controllers only.");

        using var lease = await limiter.AcquireAsync(policy, context.HttpContext, context.HttpContext.RequestAborted);
        if (lease.IsAcquired)
        {
            await next();
            return;
        }

        AuthenticationRateLimiting.ApplyRejection(context.HttpContext.Response, lease.RetryAfter);
        AuthenticationRateLimiting.LogRejection(context.HttpContext, policy, lease.RetryAfter);
        controller.ViewData[WebAuthenticationRateLimiting.RateLimitedViewDataKey] = true;
        if (controller is IAuthenticationRateLimitResponder responder)
        {
            context.Result = await responder.RateLimitedAsync(context);
            return;
        }

        context.Result = WebAuthenticationRateLimiting.RateLimitedView(controller, AuthenticationRateLimitFilter.BoundModel(context));
    }
}

/// <summary>
/// Implemented by a controller whose rate-limited actions need more than their own view with the bound model, for
/// example a form that needs its option lists, or a POST action without a view. Both
/// <see cref="AuthenticationRateLimitAttribute"/> and <see cref="CredentialAttemptLimitAttribute"/> use it. The response status is already 429 and
/// <c>Retry-After</c> is set; the result must do no work the limit is meant to prevent. Implement it explicitly, so
/// that MVC does not treat it as an action.
/// </summary>
public interface IAuthenticationRateLimitResponder
{
    Task<IActionResult> RateLimitedAsync(ActionExecutingContext context);
}
