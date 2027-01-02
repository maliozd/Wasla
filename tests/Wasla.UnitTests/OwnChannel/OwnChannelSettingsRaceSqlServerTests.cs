using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.OwnChannel;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>WAS-410 on a real SQL Server: the first settings of a restaurant, saved by two people at the same moment.</summary>
public sealed class OwnChannelSettingsRaceSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Both make the one row. The second finds it there and adds its own step, so neither is lost.</summary>
    [Fact]
    public async Task TheFirstTwoSteps_SavedAtOnce_AreBothStored()
    {
        var tenantId = Guid.NewGuid();
        var input = OwnChannelSettingsService.ToInput(OwnChannelTestKit.Settings());
        for (var round = 0; round < 10; round++)
        {
            await using (var db = database.Open())
                await db.OwnChannelSettings.ExecuteDeleteAsync(Ct);

            using var start = new Barrier(3);
            OwnChannelSetupStep[] steps = [OwnChannelSetupStep.Delivery, OwnChannelSetupStep.Phone, OwnChannelSetupStep.Hours];
            var results = await Task.WhenAll(steps.Select(step => Task.Run(async () =>
            {
                var settings = new OwnChannelSettingsService(database.Instance($"web-{step}"), new OwnChannelRelease());
                start.SignalAndWait(Ct);
                return await settings.SaveAsync(tenantId, step, input, Ct);
            }, Ct)));

            Assert.All(results, result => Assert.Empty(result.Problems));
            await using var stored = database.Open();
            var row = await stored.OwnChannelSettings.AsNoTracking().SingleAsync(Ct);
            Assert.Equal((input.PickupAddress, input.ContactPhone, input.OpeningHours.ToString()), (row.PickupAddress, row.ContactPhone, row.OpeningHours));
        }
    }
}
