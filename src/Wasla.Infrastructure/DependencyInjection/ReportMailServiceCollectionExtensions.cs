using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Reports;
using Wasla.Infrastructure.ReportMail;

namespace Wasla.Infrastructure.DependencyInjection;

public static class ReportMailServiceCollectionExtensions
{
    /// <summary>
    /// The report emails (WAS-215, Wasla.Web only): the users' settings and the background sender. Needs
    /// <c>AddWaslaInfrastructure</c> and an <see cref="IReportMailComposer"/>, which Web implements with its export writers.
    /// </summary>
    public static IServiceCollection AddWaslaReportMails(this IServiceCollection services)
    {
        services.AddScoped<IReportMailSettingsService, ReportMailSettingsService>();
        services.AddSingleton<ReportMailEmailFactory>();
        services.AddScoped<ReportMailRun>();
        services.AddHostedService<ReportMailWorker>();
        return services;
    }
}
