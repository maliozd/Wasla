using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Plans;

/// <summary>A part of Wasla Orders that not every package includes.</summary>
public enum PackageFeature
{
    /// <summary>New orders are approved without a person.</summary>
    AutomaticApproval = 1,

    /// <summary>The report pages, their Excel and PDF files and the report emails.</summary>
    Reports = 2,

    /// <summary>The platform's own menu and store: prices, taking products off sale, opening and closing the store.</summary>
    PlatformManagement = 3
}

/// <summary>What each package includes, the one place that says it (docs/architecture/billing.md, "Plans and packaging").</summary>
public static class TenantPackages
{
    public static bool Includes(this TenantPackage package, PackageFeature feature) => feature switch
    {
        PackageFeature.AutomaticApproval or PackageFeature.Reports or PackageFeature.PlatformManagement =>
            package is TenantPackage.Pro or TenantPackage.Enterprise,
        _ => false
    };

    /// <summary>The plan code of signup and of the plan prices for this package.</summary>
    public static string PlanCode(this TenantPackage package) => package switch
    {
        TenantPackage.Starter => WaslaPlanCodes.Starter,
        TenantPackage.Pro => WaslaPlanCodes.Pro,
        TenantPackage.Enterprise => WaslaPlanCodes.Enterprise,
        _ => throw new ArgumentOutOfRangeException(nameof(package), package, "Unknown package.")
    };

    /// <summary>The package a plan code stands for; null for any other value.</summary>
    public static TenantPackage? FromPlanCode(string? planCode) => planCode?.Trim() switch
    {
        WaslaPlanCodes.Starter => TenantPackage.Starter,
        WaslaPlanCodes.Pro => TenantPackage.Pro,
        WaslaPlanCodes.Enterprise => TenantPackage.Enterprise,
        _ => null
    };
}
