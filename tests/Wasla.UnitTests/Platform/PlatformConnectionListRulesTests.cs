using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Platform;

/// <summary>The Platform Connections list's state and the platforms it offers (WAS-321), from the connection records only.</summary>
public sealed class PlatformConnectionListRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ActiveWithASuccessfulSyncAndNoFailure_IsReady_EvenWhenTheSyncIsOld()
    {
        Assert.Equal(PlatformConnectionListState.Ready, PlatformConnectionListRules.Classify(true, Now.AddSeconds(-20), 0, null, Now));
        Assert.Equal(PlatformConnectionListState.Ready, PlatformConnectionListRules.Classify(true, Now.AddDays(-3), 0, null, Now));
    }

    [Fact]
    public void ConsecutiveFailures_OrAnOpenCircuit_AreAnError()
    {
        Assert.Equal(PlatformConnectionListState.Error, PlatformConnectionListRules.Classify(true, Now.AddMinutes(-5), 1, null, Now));
        Assert.Equal(PlatformConnectionListState.Error, PlatformConnectionListRules.Classify(true, null, 3, null, Now));
        Assert.Equal(PlatformConnectionListState.Error, PlatformConnectionListRules.Classify(true, Now.AddMinutes(-5), 0, Now.AddMinutes(4), Now));
    }

    [Fact]
    public void ACircuitThatHasClosed_WithNoFailureLeft_IsNotAnError()
    {
        Assert.Equal(PlatformConnectionListState.Ready, PlatformConnectionListRules.Classify(true, Now.AddMinutes(-1), 0, Now.AddMinutes(-2), Now));
    }

    [Fact]
    public void AnInactiveConnection_IsPaused_WhateverItsSyncRecordSays()
    {
        Assert.Equal(PlatformConnectionListState.Paused, PlatformConnectionListRules.Classify(false, Now.AddMinutes(-1), 0, null, Now));
        Assert.Equal(PlatformConnectionListState.Paused, PlatformConnectionListRules.Classify(false, null, 5, Now.AddMinutes(5), Now));
    }

    [Fact]
    public void ANewConnection_WithNoSyncAndNoFailure_AwaitsItsFirstSync()
    {
        Assert.Equal(PlatformConnectionListState.AwaitingFirstSync, PlatformConnectionListRules.Classify(true, null, 0, null, Now));
    }

    [Fact]
    public void TheTimeUnderTheState_IsTheSyncForReadyAndPaused_TheAttemptForAnError_AndNothingForANewConnection()
    {
        var synced = Now.AddMinutes(-3);
        var attempt = Now.AddMinutes(-1);

        var ready = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, true, attempt, synced, 0), Now);
        Assert.Equal((PlatformConnectionListTime.LastSuccessfulSync, synced), (ready.TimeKind, ready.TimeUtc));
        Assert.Equal(DateTimeKind.Utc, ready.TimeUtc!.Value.Kind);

        var error = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, true, attempt, synced, 2), Now);
        Assert.Equal((PlatformConnectionListState.Error, PlatformConnectionListTime.LastAttempt, attempt), (error.State, error.TimeKind, error.TimeUtc!.Value));

        var paused = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, false, attempt, synced, 0), Now);
        Assert.Equal((PlatformConnectionListState.Paused, PlatformConnectionListTime.LastSuccessfulSync), (paused.State, paused.TimeKind));

        var pausedNeverSynced = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, false, null, null, 0), Now);
        Assert.Equal((PlatformConnectionListTime.None, (DateTime?)null), (pausedNeverSynced.TimeKind, pausedNeverSynced.TimeUtc));

        var fresh = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, true, null, null, 0), Now);
        Assert.Equal((PlatformConnectionListState.AwaitingFirstSync, PlatformConnectionListTime.None), (fresh.State, fresh.TimeKind));

        var errorNeverAttempted = PlatformConnectionListRules.Describe(Connection(FoodPlatform.TrendyolYemek, true, null, null, 1), Now);
        Assert.Equal(PlatformConnectionListTime.None, errorNeverAttempted.TimeKind);
    }

    [Fact]
    public void WithNoConnection_EveryPlatformWaslaSupports_IsOfferedOnce_InDisplayOrder()
    {
        var overview = PlatformConnectionListRules.Build([], Now);

        Assert.Empty(overview.Connected);
        Assert.Equal([FoodPlatform.TrendyolYemek, FoodPlatform.Yemeksepeti], overview.Connectable);
        // Every platform Wasla has provider code for is in the display order, and nothing else.
        Assert.Equal(FoodPlatforms.WithProvider.OrderBy(p => p), PlatformConnectionListRules.DisplayOrder.OrderBy(p => p));
    }

    [Fact]
    public void AConnectedPlatform_IsNeverOfferedAgain_EvenWhenPausedOrFailing()
    {
        var overview = PlatformConnectionListRules.Build(
        [
            Connection(FoodPlatform.Yemeksepeti, false, null, null, 4),
            Connection(FoodPlatform.TrendyolYemek, true, Now, Now, 0)
        ], Now);

        Assert.Empty(overview.Connectable);
        Assert.Equal([FoodPlatform.TrendyolYemek, FoodPlatform.Yemeksepeti], overview.Connected.Select(i => i.Connection.Platform));
        Assert.Equal([PlatformConnectionListState.Ready, PlatformConnectionListState.Paused], overview.Connected.Select(i => i.State));
    }

    [Fact]
    public void OnlyTheUnconnectedPlatform_IsOffered()
    {
        var overview = PlatformConnectionListRules.Build([Connection(FoodPlatform.TrendyolYemek, true, null, null, 0)], Now);

        Assert.Equal([FoodPlatform.Yemeksepeti], overview.Connectable);
    }

    private static PlatformConnectionResult Connection(
        FoodPlatform platform, bool isActive, DateTime? lastAttempt, DateTime? lastSuccess, int failures, DateTime? circuitOpenUntil = null) =>
        new(Guid.NewGuid(), platform, "STORE-1", isActive, lastAttempt, lastSuccess, failures, circuitOpenUntil, 30);
}
