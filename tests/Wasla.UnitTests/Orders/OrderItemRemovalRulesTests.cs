using System.Net;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Orders;

/// <summary>What a failed request to take a product out means, and which notice the screens show (WAS-375).</summary>
public sealed class OrderItemRemovalRulesTests
{
    public static TheoryData<Exception, OrderItemRemovalState?> FailedCalls => new()
    {
        { new InvalidOperationException("refused before sending"), null },
        { new NotSupportedException(), null },
        { new HttpRequestException("", null, HttpStatusCode.Unauthorized), null },
        { new HttpRequestException("", null, HttpStatusCode.Forbidden), null },
        { new HttpRequestException("", null, HttpStatusCode.BadRequest), OrderItemRemovalState.Refused },
        { new HttpRequestException("", null, HttpStatusCode.Conflict), OrderItemRemovalState.Refused },
        { new HttpRequestException("", null, HttpStatusCode.RequestTimeout), OrderItemRemovalState.Unconfirmed },
        { new HttpRequestException("", null, HttpStatusCode.BadGateway), OrderItemRemovalState.Unconfirmed },
        { new HttpRequestException("no connection"), OrderItemRemovalState.Unconfirmed },
        { new TaskCanceledException(), OrderItemRemovalState.Unconfirmed }
    };

    [Theory]
    [MemberData(nameof(FailedCalls), DisableDiscoveryEnumeration = true)]
    public void AFailedCall_IsRefusedUnknownOrNeverSent(Exception failure, OrderItemRemovalState? expected) =>
        Assert.Equal(expected, OrderActionService.ItemRemovalAnswer(failure));

    [Theory]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 1, OrderItemChangeKind.Waiting)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Accepted, 1, OrderItemChangeKind.Accepted)]
    // Nothing came back for longer than an answer and the next polls take.
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 6, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Accepted, 6, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.Unconfirmed, 1, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.New, OrderItemRemovalState.Refused, 60, OrderItemChangeKind.Refused)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.Refused, 1, null)]
    [InlineData(OrderStatus.OnTheWay, OrderItemRemovalState.Unconfirmed, 1, null)]
    [InlineData(OrderStatus.Cancelled, OrderItemRemovalState.Accepted, 1, null)]
    public void TheNotice_FollowsTheRequest(OrderStatus status, OrderItemRemovalState state, int minutesAgo, OrderItemChangeKind? expected)
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, OrderItemChange.For(status, state, now.AddMinutes(-minutesAgo), null, null, now)?.Kind);
    }
}
