using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

public class OrderNumberCounterConfiguration : IEntityTypeConfiguration<OrderNumberCounter>
{
    public void Configure(EntityTypeBuilder<OrderNumberCounter> builder)
    {
        builder.ToTable("OrderNumberCounters");
        builder.HasKey(c => c.Sequence);
        builder.Property(c => c.Sequence).ValueGeneratedNever();

        // Every assignment locks this row first (see OrderNumberAssigner), so it exists from the start.
        builder.HasData(new OrderNumberCounter { Sequence = OrderNumbering.CountingOnSequence, LastNumber = 0 });
    }
}
