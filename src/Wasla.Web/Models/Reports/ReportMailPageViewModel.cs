using Wasla.Application.Abstractions.Reports;

namespace Wasla.Web.Models.Reports;

/// <summary>The signed-in user's report emails (WAS-215). Times are in the restaurant's time zone.</summary>
public sealed record ReportMailPageViewModel(ReportMailSettings Settings, DateTime? NextLocal, DateTime? LastSentLocal);
