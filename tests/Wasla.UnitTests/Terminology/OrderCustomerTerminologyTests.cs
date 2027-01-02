using System.Reflection;
using System.Runtime.CompilerServices;

namespace Wasla.UnitTests.Terminology;

/// <summary>
/// WAS-139 / WAS-140 under the WAS-134 terminology policy: in the public surface of the Wasla assemblies (type names,
/// public and protected members, and their parameters) "Customer" names only the person who placed an order. The
/// assertion is on the exact set, so a new Customer name fails here until it is reviewed and added as an order-customer
/// concept; a tenant concept uses Tenant naming instead.
/// </summary>
public sealed class OrderCustomerTerminologyTests
{
    private static readonly string[] AssemblyNames =
        ["Wasla.Domain", "Wasla.Application", "Wasla.Contracts", "Wasla.Infrastructure", "Wasla.Integrations", "Wasla.Web", "Wasla.Api", "Wasla.Cli"];

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    /// <summary>Every public name that says Customer: the order's end customer, its receipt and Orders list visibility and demo name.</summary>
    private static readonly string[] OrderCustomerNames =
    [
        "Wasla.Application.Abstractions.Dashboard.DashboardResult+RecentOrderRow.CustomerName",
        "Wasla.Application.Abstractions.Dashboard.DashboardResult+RecentOrderRow.ctor(CustomerName)",
        "Wasla.Application.Abstractions.Deliveries.DeliveryOrder.CustomerCallCode",
        "Wasla.Application.Abstractions.Deliveries.DeliveryOrder.CustomerPhone",
        "Wasla.Application.Abstractions.Deliveries.DeliveryOrder.ctor(CustomerCallCode)",
        "Wasla.Application.Abstractions.Deliveries.DeliveryOrder.ctor(CustomerPhone)",
        "Wasla.Application.Abstractions.Orders.IOrderReadService.GetListAsync(searchCustomerFields)",
        "Wasla.Application.Abstractions.Orders.IOrderReadService.GetStatusCountsAsync(searchCustomerFields)",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.CustomerAddress",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.CustomerAddressDirections",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.CustomerDoorCode",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.CustomerName",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.CustomerNote",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.ctor(CustomerAddress)",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.ctor(CustomerName)",
        "Wasla.Application.Abstractions.Orders.LiveScreenOrderDto.ctor(CustomerNote)",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerAddress",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerAddressDirections",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerCallCode",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerDoorCode",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerName",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerNote",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerPhone",
        "Wasla.Application.Abstractions.Orders.OrderListResult+Row.CustomerName",
        "Wasla.Application.Abstractions.Orders.OrderListResult+Row.ctor(CustomerName)",
        // The restaurant's own order page (WAS-416): who orders there, what they read and the notice shown to them.
        "Wasla.Application.Abstractions.OwnChannel.StorefrontField.CustomerName",
        "Wasla.Application.Abstractions.OwnChannel.StorefrontField.CustomerPhone",
        "Wasla.Application.Abstractions.OwnChannel.StorefrontOrderRequest.CustomerName",
        "Wasla.Application.Abstractions.OwnChannel.StorefrontOrderRequest.CustomerPhone",
        "Wasla.Application.Abstractions.OwnChannel.StorefrontOrderRequest.ctor(CustomerName)",
        "Wasla.Application.Abstractions.OwnChannel.StorefrontOrderRequest.ctor(CustomerPhone)",
        "Wasla.Application.Orders.OrderRejectReasons.CustomerTextKey",
        "Wasla.Application.OwnChannel.OwnChannelLimits.CustomerName",
        "Wasla.Infrastructure.Options.OwnChannelOptions.CustomerPrivacyNoticeUrl",
        "Wasla.Web.Models.OwnChannel.StorefrontOrderInput.CustomerName",
        "Wasla.Web.Models.OwnChannel.StorefrontOrderInput.CustomerPhone",
        "Wasla.Application.Abstractions.Printing.PrintJobHistoryItemDto.OrderCustomerName",
        "Wasla.Application.Abstractions.Printing.PrintJobHistoryItemDto.ctor(OrderCustomerName)",
        "Wasla.Application.Abstractions.Printing.ReceiptFieldNames.CustomerName",
        "Wasla.Application.Abstractions.Printing.ReceiptFieldNames.CustomerPhone",
        "Wasla.Application.Abstractions.Printing.ReceiptTemplateSettings.ShowCustomerName",
        "Wasla.Application.Abstractions.Printing.ReceiptTemplateSettings.ShowCustomerPhone",
        "Wasla.Application.Abstractions.Printing.UpdateReceiptTemplateSettingsCommand.ShowCustomerName",
        "Wasla.Application.Abstractions.Printing.UpdateReceiptTemplateSettingsCommand.ShowCustomerPhone",
        "Wasla.Application.Abstractions.Printing.UpdateReceiptTemplateSettingsCommand.ctor(ShowCustomerName)",
        "Wasla.Application.Abstractions.Printing.UpdateReceiptTemplateSettingsCommand.ctor(ShowCustomerPhone)",
        "Wasla.Application.Orders.OrderRequestedTimeKind.CustomerPickup",
        "Wasla.Application.Printing.ReceiptLabelLocalizer.Customer",
        // The receipt's label for the time the order's customer collects a pre-order.
        "Wasla.Application.Printing.ReceiptLabelLocalizer.RequestedCustomerPickup",
        "Wasla.Contracts.Orders.OrderDetailDto.CustomerName",
        "Wasla.Contracts.Orders.OrderDetailDto.ctor(CustomerName)",
        "Wasla.Contracts.Orders.OrderListItemDto.CustomerName",
        "Wasla.Contracts.Orders.OrderListItemDto.ctor(CustomerName)",
        "Wasla.Domain.Entities.TenantDb.GuidedDemoSession.CustomerNameKey",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddress",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressDirections",
        // WAS-365: the parts of the order customer's address and its location.
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressArea",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressBuilding",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressCity",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressEntrance",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressFlat",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressFloor",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressHouseNumber",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressLatitude",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressLongitude",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressMainArea",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressMapUrl",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressPostcode",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerAddressStreet",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerCallCode",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerDoorCode",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerName",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerNote",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerPhone",
        // WAS-373: the order's customer took the package at the door, could not be reached, or did not want it.
        "Wasla.Domain.Enums.DeliveryRecipient.Customer",
        "Wasla.Domain.Enums.UndeliveredReason.CustomerDeclined",
        "Wasla.Domain.Enums.UndeliveredReason.CustomerUnreachable",
        // WAS-428: whom the courier brings the package to, as the couriers' phones get it.
        "Wasla.Application.Abstractions.Couriers.CarriedPackage.Customer",
        "Wasla.Application.Abstractions.Couriers.CarriedPackage.ctor(Customer)",
        "Wasla.Application.Abstractions.Couriers.CourierCustomer",
        "Wasla.Application.Orders.CustomerShortName",
        "Wasla.Contracts.Couriers.CourierCustomerDto",
        "Wasla.Contracts.Couriers.CourierPackageDto.Customer",
        "Wasla.Contracts.Couriers.CourierPackageDto.ctor(Customer)",
        // WAS-369: removing the order customer's data 30 days after the order ended.
        "Wasla.Application.Abstractions.Dashboard.DashboardResult+RecentOrderRow.CustomerDataRemoved",
        "Wasla.Application.Abstractions.Orders.OrderDetailResult.CustomerDataRemoved",
        "Wasla.Application.Orders.OrderCustomerDataRetention",
        "Wasla.Domain.Entities.TenantDb.Order.CustomerDataRemovedAt",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataDue",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataOptions",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataRemoved",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataRun",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataTenant`1",
        "Wasla.Infrastructure.CustomerData.OrderCustomerDataWorker",
        "Wasla.Infrastructure.DependencyInjection.OrderCustomerDataServiceCollectionExtensions",
        "Wasla.Infrastructure.DependencyInjection.OrderCustomerDataServiceCollectionExtensions.AddOrderCustomerDataRun",
        "Wasla.Infrastructure.DependencyInjection.OrderCustomerDataServiceCollectionExtensions.AddOrderCustomerDataWorker",
        "Wasla.Infrastructure.Persistence.Tenant.Migrations.AddOrderCustomerDataRemovedAt",
        // WAS-314: the step behind the 30 days that the legal texts promise for the order customer's data.
        "Wasla.Web.Legal.LegalTextConfirmations.OrderCustomerData30Days",
        "Wasla.Web.Models.Dashboard.DashboardViewModel+RecentOrderRow.CustomerDataRemoved",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerDataRemoved",
        // WAS-200: a cancellation not from the restaurant may be the order's customer, the courier or the provider.
        "Wasla.Domain.Enums.OrderCancellationOrigin.ProviderOrCustomer",
        // WAS-318: the order's customer collects the order at the restaurant ("Gel Al").
        "Wasla.Domain.Enums.OrderFulfillmentMode.CustomerPickup",
        // What the order's customer wants when an item is not available: a call before it is replaced.
        "Wasla.Domain.Enums.OrderItemUnavailabilityHandling.CallCustomerAndReplace",
        "Wasla.Infrastructure.Persistence.Tenant.Migrations.AddOrderCustomerNote",
        // WAS-375: somebody spoke to the order's customer before a product is taken out.
        "Wasla.Application.Abstractions.Orders.IOrderItemRemovalService.TryRemoveItemsAsync(customerAgreed)",
        "Wasla.Infrastructure.Services.OrderItemRemovalService.TryRemoveItemsAsync(customerAgreed)",
        "Wasla.Web.Areas.Tenant.Controllers.OrdersController.RemoveItems(customerAgreed)",
        // WAS-379: what the order's customer wrote in a refund request, and the photos they sent with it.
        "Wasla.Application.Abstractions.Orders.OrderRefundItemResult.CustomerNote",
        "Wasla.Application.Abstractions.Orders.OrderRefundItemResult.CustomerPhotos",
        "Wasla.Application.Abstractions.Orders.OrderRefundItemResult.ctor(CustomerNote)",
        "Wasla.Application.Abstractions.Orders.OrderRefundItemResult.ctor(CustomerPhotos)",
        "Wasla.Domain.Entities.TenantDb.OrderRefundItem.CustomerNote",
        "Wasla.Domain.Entities.TenantDb.OrderRefundItem.CustomerPhotosJson",
        "Wasla.Integrations.Platform.Refunds.PlatformRefundItem.CustomerNote",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerAddress",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerAddressDirections",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerCallCode",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerDoorCode",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerDoorCodeMaxLength",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerName",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerNote",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerPhone",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.ctor(CustomerAddress)",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.ctor(CustomerName)",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.ctor(CustomerNote)",
        "Wasla.Integrations.Platform.Dtos.ExternalOrderDto.ctor(CustomerPhone)",
        "Wasla.Integrations.Platform.ProviderFulfillmentMode.CustomerPickup",
        "Wasla.Integrations.Platform.ProviderItemUnavailabilityHandling.CallCustomerAndReplace",
        "Wasla.Infrastructure.Services.OrderReadService.GetListAsync(searchCustomerFields)",
        "Wasla.Infrastructure.Services.OrderReadService.GetStatusCountsAsync(searchCustomerFields)",
        "Wasla.Web.Models.Dashboard.DashboardViewModel+RecentOrderRow.CustomerName",
        // WAS-348: the order details page's step where the order customer collects a pickup, and the wait for them.
        "Wasla.Web.Models.Orders.OrderDetailStepKind.HandedToCustomer",
        "Wasla.Web.Models.Orders.OrderDetailStepNote.WaitingForCustomer",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerAddress",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerAddressDirections",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerCallCode",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerDoorCode",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerName",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerNote",
        "Wasla.Web.Models.Orders.OrderDetailViewModel.CustomerPhone",
        "Wasla.Web.Models.Orders.OrderListViewModel+Row.CustomerName",
        "Wasla.Web.Models.Orders.OrderListViewModel.CustomerNameHidden",
        "Wasla.Web.Models.PrintBridge.PrintJobHistoryRowViewModel.OrderCustomerName",
    ];

    [Fact]
    public void EveryCustomerNameInThePublicSurface_IsAnOrderCustomerConcept()
    {
        var names = AssemblyNames
            .Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetExportedTypes())
            .SelectMany(PublicNames)
            .Where(name => name.Own.Contains("customer", StringComparison.OrdinalIgnoreCase))
            .Select(name => name.Qualified)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        Assert.Equal(OrderCustomerNames.Order(StringComparer.Ordinal), names);
    }

    /// <summary>Each public name with its qualified form: the type, its members, and their parameters.</summary>
    private static IEnumerable<(string Own, string Qualified)> PublicNames(Type type)
    {
        var typeName = type.FullName!;
        yield return (type.Name, typeName);

        foreach (var member in type.GetMembers(Declared))
        {
            if (member is Type || member.IsDefined(typeof(CompilerGeneratedAttribute)) || !IsVisible(member))
                continue;
            if (member is MethodBase { IsSpecialName: true } and not ConstructorInfo)
                continue;

            var memberName = member is ConstructorInfo ? "ctor" : member.Name;
            if (member is not ConstructorInfo)
                yield return (member.Name, $"{typeName}.{memberName}");

            if (member is MethodBase method)
                foreach (var parameter in method.GetParameters())
                    yield return (parameter.Name ?? string.Empty, $"{typeName}.{memberName}({parameter.Name})");
        }
    }

    private static bool IsVisible(MemberInfo member) => member switch
    {
        MethodBase method => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly,
        FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
        PropertyInfo property => (property.GetMethod ?? property.SetMethod) is { } accessor && IsVisible(accessor),
        EventInfo @event => @event.AddMethod is { } add && IsVisible(add),
        _ => false,
    };
}
