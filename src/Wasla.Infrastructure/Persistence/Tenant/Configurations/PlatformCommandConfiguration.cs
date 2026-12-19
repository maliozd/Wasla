using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>
/// Names, lengths and check constraints of the platform branch and menu tables (WAS-267). Unquoted column names keep
/// the checks valid on SQL Server and SQLite. A check passes on UNKNOWN, so a nullable column in a list is always
/// tested with an explicit IS NULL or IS NOT NULL first.
/// </summary>
internal static class PlatformCommandSchema
{
    /// <summary>The same lengths as <c>PlatformConnections.StoreId</c> and <c>SupplierId</c>, so every stored connection value fits.</summary>
    internal const int StoreIdLength = 128;
    internal const int SupplierIdLength = 64;
    internal const int ProviderTargetIdLength = 128;
    internal const int IdempotencyKeyLength = 88;
    internal const int OutcomeLength = 100;
    internal const int LastErrorLength = 500;
    internal const int ProviderRequestIdLength = 128;

    internal const string TargetStateTargetIndex = "IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId";
    internal const string CommandIdempotencyKeyIndex = "IX_PlatformCommands_IdempotencyKey";
    internal const string CommandStatusNextReadIndex = "IX_PlatformCommands_Status_NextReadAt";
    internal const string CommandTargetIndex = "IX_PlatformCommands_ConnectionId_TargetKind_ProviderTargetId";

    internal const string TargetStateTargetCheck = "CK_PlatformTargetStates_Target";
    internal const string TargetStateDesiredCheck = "CK_PlatformTargetStates_Desired";
    internal const string TargetStateObservedCheck = "CK_PlatformTargetStates_Observed";
    internal const string TargetStateReconciliationCheck = "CK_PlatformTargetStates_Reconciliation";
    internal const string CommandTargetCheck = "CK_PlatformCommands_Target";
    internal const string CommandStatusCheck = "CK_PlatformCommands_Status";
    internal const string CommandDesiredVersionCheck = "CK_PlatformCommands_DesiredVersion";
    internal const string CommandReadBackCheck = "CK_PlatformCommands_ReadBack";
    internal const string CommandVerificationAttemptsCheck = "CK_PlatformCommands_VerificationAttempts";

    private static readonly string Store = Number(PlatformTargetKind.Store);
    private static readonly string Product = Number(PlatformTargetKind.Product);
    private static readonly string ProductPrice = Number(PlatformTargetKind.ProductPrice);
    private static readonly string StoreStatuses = Numbers(PlatformTargetStatus.Open, PlatformTargetStatus.Closed);
    private static readonly string ProductStatuses = Numbers(PlatformTargetStatus.Active, PlatformTargetStatus.Passive);
    private static readonly string StoreReadStatuses = Numbers(PlatformTargetStatus.Open, PlatformTargetStatus.Closed, PlatformTargetStatus.Unrecognized);
    private static readonly string ProductReadStatuses = Numbers(PlatformTargetStatus.Active, PlatformTargetStatus.Passive, PlatformTargetStatus.Unrecognized);

    /// <summary>
    /// A store row asks for Open or Closed, or for nothing yet (observed only); a product row always has a request,
    /// Active or Passive, because it exists only once the product was changed. An observed value belongs to the same
    /// kind or is Unrecognized. A price row (WAS-295) has no status: it always asks for a price above 0, because it too
    /// exists only once the price was changed. Only a price row holds prices.
    /// </summary>
    internal static readonly string TargetStateTargetSql =
        $"(TargetKind = {Store} AND (DesiredStatus IS NULL OR DesiredStatus IN ({StoreStatuses})) " +
        $"AND (ObservedStatus IS NULL OR ObservedStatus IN ({StoreReadStatuses})) " +
        "AND DesiredPrice IS NULL AND ObservedPrice IS NULL) OR " +
        $"(TargetKind = {Product} AND DesiredStatus IS NOT NULL AND DesiredStatus IN ({ProductStatuses}) " +
        $"AND (ObservedStatus IS NULL OR ObservedStatus IN ({ProductReadStatuses})) " +
        "AND DesiredPrice IS NULL AND ObservedPrice IS NULL) OR " +
        $"(TargetKind = {ProductPrice} AND DesiredStatus IS NULL AND ObservedStatus IS NULL " +
        "AND DesiredPrice IS NOT NULL AND DesiredPrice > 0 AND (ObservedPrice IS NULL OR ObservedPrice >= 0))";

    /// <summary>
    /// The desired state is all there, with a raised version, or not there at all with version zero. Its value is a
    /// status or, on a price row, a price.
    /// </summary>
    internal const string TargetStateDesiredSql =
        "(DesiredVersion = 0 AND DesiredStatus IS NULL AND DesiredPrice IS NULL AND DesiredByUserId IS NULL AND DesiredAt IS NULL) OR " +
        "(DesiredVersion > 0 AND (DesiredStatus IS NOT NULL OR DesiredPrice IS NOT NULL) AND DesiredByUserId IS NOT NULL AND DesiredAt IS NOT NULL)";

    /// <summary>An observed status or price always has the time it was read, and the reverse.</summary>
    internal const string TargetStateObservedSql =
        "(ObservedStatus IS NULL AND ObservedPrice IS NULL AND ObservedAt IS NULL) OR " +
        "((ObservedStatus IS NOT NULL OR ObservedPrice IS NOT NULL) AND ObservedAt IS NOT NULL)";

    internal static readonly string TargetStateReconciliationSql =
        $"Reconciliation IN ({Numbers(Enum.GetValues<PlatformTargetReconciliation>())})";

    /// <summary>
    /// A command asks for a status of its own kind; a read-back value belongs to that kind or is Unrecognized. A price
    /// command (WAS-295) asks for a price above 0 and no status, and only it has a price or a provider request id.
    /// </summary>
    internal static readonly string CommandTargetSql =
        $"(TargetKind = {Store} AND TargetStatus IS NOT NULL AND TargetStatus IN ({StoreStatuses}) " +
        $"AND (ReadBackStatus IS NULL OR ReadBackStatus IN ({StoreReadStatuses})) " +
        "AND TargetPrice IS NULL AND ReadBackPrice IS NULL AND ProviderRequestId IS NULL) OR " +
        $"(TargetKind = {Product} AND TargetStatus IS NOT NULL AND TargetStatus IN ({ProductStatuses}) " +
        $"AND (ReadBackStatus IS NULL OR ReadBackStatus IN ({ProductReadStatuses})) " +
        "AND TargetPrice IS NULL AND ReadBackPrice IS NULL AND ProviderRequestId IS NULL) OR " +
        $"(TargetKind = {ProductPrice} AND TargetStatus IS NULL AND ReadBackStatus IS NULL " +
        "AND TargetPrice IS NOT NULL AND TargetPrice > 0 AND (ReadBackPrice IS NULL OR ReadBackPrice >= 0))";

    internal static readonly string CommandStatusSql =
        $"Status IN ({Numbers(Enum.GetValues<PlatformCommandStatus>())})";

    internal const string CommandDesiredVersionSql = "DesiredVersion > 0";

    internal const string CommandReadBackSql =
        "(ReadBackStatus IS NULL AND ReadBackPrice IS NULL AND ReadBackAt IS NULL) OR " +
        "((ReadBackStatus IS NOT NULL OR ReadBackPrice IS NOT NULL) AND ReadBackAt IS NOT NULL)";

    internal const string CommandVerificationAttemptsSql = "VerificationAttempts >= 0";

    private static string Number<TEnum>(TEnum value) where TEnum : struct, Enum =>
        Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static string Numbers<TEnum>(params TEnum[] values) where TEnum : struct, Enum =>
        string.Join(", ", values.Select(value => Number(value)));
}

public class PlatformTargetStateConfiguration : IEntityTypeConfiguration<PlatformTargetState>
{
    public void Configure(EntityTypeBuilder<PlatformTargetState> builder)
    {
        builder.ToTable("PlatformTargetStates", table =>
        {
            table.HasCheckConstraint(PlatformCommandSchema.TargetStateTargetCheck, PlatformCommandSchema.TargetStateTargetSql);
            table.HasCheckConstraint(PlatformCommandSchema.TargetStateDesiredCheck, PlatformCommandSchema.TargetStateDesiredSql);
            table.HasCheckConstraint(PlatformCommandSchema.TargetStateObservedCheck, PlatformCommandSchema.TargetStateObservedSql);
            table.HasCheckConstraint(PlatformCommandSchema.TargetStateReconciliationCheck, PlatformCommandSchema.TargetStateReconciliationSql);
        });
        builder.HasKey(state => state.Id);

        builder.Property(state => state.ConnectionId).IsRequired();
        builder.Property(state => state.TargetKind).IsRequired();
        builder.Property(state => state.ProviderTargetId).IsRequired().HasMaxLength(PlatformCommandSchema.ProviderTargetIdLength);
        builder.Property(state => state.StoreIdSnapshot).IsRequired().HasMaxLength(PlatformCommandSchema.StoreIdLength);
        builder.Property(state => state.DesiredVersion).IsRequired();
        builder.Property(state => state.Reconciliation).IsRequired();
        builder.Property(state => state.DesiredPrice).HasPrecision(18, 2);
        builder.Property(state => state.ObservedPrice).HasPrecision(18, 2);

        // One row per connection and target.
        builder.HasIndex(state => new { state.ConnectionId, state.TargetKind, state.ProviderTargetId })
            .IsUnique()
            .HasDatabaseName(PlatformCommandSchema.TargetStateTargetIndex);
    }
}

public class PlatformCommandConfiguration : IEntityTypeConfiguration<PlatformCommand>
{
    public void Configure(EntityTypeBuilder<PlatformCommand> builder)
    {
        builder.ToTable("PlatformCommands", table =>
        {
            table.HasCheckConstraint(PlatformCommandSchema.CommandTargetCheck, PlatformCommandSchema.CommandTargetSql);
            table.HasCheckConstraint(PlatformCommandSchema.CommandStatusCheck, PlatformCommandSchema.CommandStatusSql);
            table.HasCheckConstraint(PlatformCommandSchema.CommandDesiredVersionCheck, PlatformCommandSchema.CommandDesiredVersionSql);
            table.HasCheckConstraint(PlatformCommandSchema.CommandReadBackCheck, PlatformCommandSchema.CommandReadBackSql);
            table.HasCheckConstraint(PlatformCommandSchema.CommandVerificationAttemptsCheck, PlatformCommandSchema.CommandVerificationAttemptsSql);
        });
        builder.HasKey(command => command.Id);

        builder.Property(command => command.ConnectionId).IsRequired();
        builder.Property(command => command.TargetKind).IsRequired();
        builder.Property(command => command.ProviderTargetId).IsRequired().HasMaxLength(PlatformCommandSchema.ProviderTargetIdLength);
        // Null for a price command only (CK_PlatformCommands_Target).
        builder.Property(command => command.TargetStatus);
        builder.Property(command => command.TargetPrice).HasPrecision(18, 2);
        builder.Property(command => command.ReadBackPrice).HasPrecision(18, 2);
        builder.Property(command => command.ProviderRequestId).HasMaxLength(PlatformCommandSchema.ProviderRequestIdLength);
        builder.Property(command => command.DesiredVersion).IsRequired();
        builder.Property(command => command.IdempotencyKey).IsRequired().HasMaxLength(PlatformCommandSchema.IdempotencyKeyLength);
        builder.Property(command => command.StoreIdSnapshot).IsRequired().HasMaxLength(PlatformCommandSchema.StoreIdLength);
        builder.Property(command => command.SupplierIdSnapshot).HasMaxLength(PlatformCommandSchema.SupplierIdLength);
        builder.Property(command => command.Status).IsRequired();
        builder.Property(command => command.Outcome).HasMaxLength(PlatformCommandSchema.OutcomeLength);
        builder.Property(command => command.LastError).HasMaxLength(PlatformCommandSchema.LastErrorLength);
        builder.Property(command => command.RequestedByUserId).IsRequired();
        builder.Property(command => command.VerificationAttempts).IsRequired();

        // A repeated request finds its command instead of recording a second one.
        builder.HasIndex(command => command.IdempotencyKey)
            .IsUnique()
            .HasDatabaseName(PlatformCommandSchema.CommandIdempotencyKeyIndex);

        // The Worker's queue: commands due for a verification read, by status and time.
        builder.HasIndex(command => new { command.Status, command.NextReadAt })
            .HasDatabaseName(PlatformCommandSchema.CommandStatusNextReadIndex);

        // A target's commands: superseding older ones and showing the latest next to the desired state.
        builder.HasIndex(command => new { command.ConnectionId, command.TargetKind, command.ProviderTargetId })
            .HasDatabaseName(PlatformCommandSchema.CommandTargetIndex);
    }
}
