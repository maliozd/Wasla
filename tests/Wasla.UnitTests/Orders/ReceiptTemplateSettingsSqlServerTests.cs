using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Saves of different receipt settings at the same moment, on a real SQL Server and a connection pool each. The settings
/// are one JSON column: a save written over another one's result would undo it.
/// </summary>
public sealed class ReceiptTemplateSettingsSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SavesOfDifferentSettingsAtTheSameMoment_AllStay()
    {
        await using (var db = database.Open())
        {
            db.TenantOperationalSettings.Add(new TenantOperationalSettings
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }

        UpdateReceiptTemplateSettingsCommand[] changes =
        [
            new(ShowCustomerPhone: false),
            new(ShowDeliveryAddress: false),
            new(ShowProductNotes: false),
            new(ReceiptLanguage: "ar")
        ];

        // The settings as a receipt gets them: four people, each with one change, in ten rounds.
        for (var round = 0; round < 10; round++)
        {
            await Service("Reset").UpdateAsync(TenantId, null,
                new(ShowCustomerPhone: true, ShowDeliveryAddress: true, ShowProductNotes: true, ReceiptLanguage: "tr"), Ct);
            using var together = new Barrier(changes.Length);
            await Task.WhenAll(changes.Select((change, i) => Task.Run(async () =>
            {
                var service = Service($"Save-{i}");
                await service.GetAsync(TenantId, null, null, Ct);
                together.SignalAndWait(TimeSpan.FromSeconds(30), Ct);
                await service.UpdateAsync(TenantId, null, change, Ct);
            }, Ct)));

            var saved = await Service("Reader").GetAsync(TenantId, null, null, Ct);
            Assert.Equal((false, false, false, "ar"), (saved.ShowCustomerPhone, saved.ShowDeliveryAddress, saved.ShowProductNotes, saved.ReceiptLanguage));
        }
    }

    private Wasla.Infrastructure.Services.ReceiptTemplateSettingsService Service(string instance) =>
        ReceiptTemplateSettingsServiceTests.Service(database.Instance(instance));
}
