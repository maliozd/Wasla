using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Reports;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Web.Reports.Mail;

namespace Wasla.Web.Reports.Export;

public static class ReportExportServiceCollectionExtensions
{
    /// <summary>The services of the report export endpoint (WAS-184): the process-wide export gate.</summary>
    public static IServiceCollection AddWaslaReportExports(this IServiceCollection services)
    {
        services.TryAddSingleton<ReportExportGate>();
        return services;
    }

    /// <summary>The report emails (WAS-215): the users' settings, this host's file writers and the background sender.</summary>
    public static IServiceCollection AddWaslaScheduledReportMails(this IServiceCollection services)
    {
        services.TryAddSingleton<IReportMailComposer, ReportMailComposer>();
        return services.AddWaslaReportMails();
    }
}
