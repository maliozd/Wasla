using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Demos;
using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

public static class GuidedDemoLiveMapper
{
    /// <summary>
    /// The practice order's sample of the restaurant's own order number (WAS-358). It never comes from the restaurant's
    /// counter, so training uses up no number; the code below it says DEMO.
    /// </summary>
    private const int SampleOrderNumber = 47;

    public static LiveScreenOrderDto ToLiveOrder(IStringLocalizer localizer, GuidedDemoSessionState session)
    {
        var items = session.Lines
            .Select(line => new LiveScreenLineItemDto(localizer[line.NameKey].Value, line.Quantity, null))
            .ToArray();
        var total = session.Lines.Sum(line => line.UnitPrice * line.Quantity);
        return new LiveScreenOrderDto(
            session.Id,
            "DEMO",
            FoodPlatform.Yemeksepeti,
            session.Status,
            session.ReceivedAtUtc,
            session.DeliveredAtUtc,
            localizer[session.CustomerNameKey].Value,
            string.Empty,
            session.NoteKey is null ? null : localizer[session.NoteKey].Value,
            total,
            items,
            IsDemo: true)
        {
            WaslaOrderNumber = SampleOrderNumber,
            DemoAutomation = session.Automatic is { } step
                ? new LiveScreenDemoAutomation(step.Action, step.DueAtUtc, (int)GuidedDemoTiming.StageDuration.TotalSeconds)
                : null
        };
    }
}
