using System.Collections.Concurrent;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock availability calls for Yemeksepeti (WAS-334). It keeps each restaurant's state in memory per connection and
/// store, so a read after a write returns the written state; a restaurant starts open. Every read offers the same
/// reasons and durations, and a timed close opens again by itself once its time has passed, as the platform does. It
/// sends nothing, resolves no credentials, needs no chain code and every call succeeds.
/// </summary>
/// <remarks>
/// The state lives in this process only: Web and Worker each keep their own, and a restart opens every restaurant again.
/// Mock tests do not prove the provider contract.
/// </remarks>
public sealed class MockYemeksepetiStoreClient : IPlatformStoreClient
{
    /// <summary>The reasons every mock read offers, in the order the middleware's documented example lists them.</summary>
    internal static readonly IReadOnlyList<PlatformBranchCloseReason> OfferedReasons =
    [
        PlatformBranchCloseReason.BusyKitchen,
        PlatformBranchCloseReason.Closed,
        PlatformBranchCloseReason.NoCouriers,
        PlatformBranchCloseReason.TechnicalProblem,
        PlatformBranchCloseReason.MenuUpdate,
        PlatformBranchCloseReason.Other
    ];

    /// <summary>The durations every mock read offers.</summary>
    internal static readonly IReadOnlyList<PlatformBranchClosing> OfferedClosings =
    [
        new(PlatformBranchClosingKind.UntilReopened),
        new(PlatformBranchClosingKind.ForToday),
        new(PlatformBranchClosingKind.ForMinutes, 30),
        new(PlatformBranchClosingKind.ForMinutes, 60),
        new(PlatformBranchClosingKind.ForMinutes, 120)
    ];

    private readonly ConcurrentDictionary<MockStoreKey, MockAvailability> _states = new();
    private readonly TimeProvider _time;

    public MockYemeksepetiStoreClient(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public ProviderPlatform Platform => ProviderPlatform.Yemeksepeti;

    public bool ClosingTakesDetails => true;

    public Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var state = Current(key);
        var availability = new PlatformBranchAvailability(true, state.Reason, state.Until, OfferedReasons, OfferedClosings);
        return Task.FromResult(PlatformCallResult<PlatformBranch>.Success(
            new PlatformBranch(connection.StoreId, null, state.Status, null, availability)));
    }

    /// <summary>Opens the restaurant; a plain close throws, as on the real client: a close needs a reason and a duration.</summary>
    public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        if (status == PlatformBranchStatus.Closed)
            throw new ArgumentException("A Yemeksepeti close needs a reason and a duration.", nameof(status));
        if (status != PlatformBranchStatus.Open)
            throw new ArgumentOutOfRangeException(nameof(status), status, "A branch can only be set to Open or Closed.");
        ct.ThrowIfCancellationRequested();

        _states[key] = MockAvailability.Open;
        return Task.FromResult(PlatformCallResult.Success());
    }

    public Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(close);
        var key = MockStoreKey.For(connection, Platform);
        if (!close.IsWellFormed || !OfferedReasons.Contains(close.Reason) || !OfferedClosings.Contains(close.Closing))
            throw new InvalidOperationException("The mock read does not offer this close.");
        ct.ThrowIfCancellationRequested();

        DateTimeOffset? until = close.Closing.Kind == PlatformBranchClosingKind.ForMinutes
            ? _time.GetUtcNow().AddMinutes(close.Closing.Minutes!.Value)
            : null;
        _states[key] = new MockAvailability(PlatformBranchStatus.Closed, close.Reason, until);
        return Task.FromResult(PlatformCallResult.Success());
    }

    /// <summary>The state now: a timed close whose time has passed reads open again.</summary>
    private MockAvailability Current(MockStoreKey key)
    {
        var state = _states.GetOrAdd(key, MockAvailability.Open);
        if (state.Until is { } until && until <= _time.GetUtcNow())
        {
            _states.TryUpdate(key, MockAvailability.Open, state);
            return MockAvailability.Open;
        }

        return state;
    }

    private sealed record MockAvailability(PlatformBranchStatus Status, PlatformBranchCloseReason? Reason, DateTimeOffset? Until)
    {
        public static MockAvailability Open { get; } = new(PlatformBranchStatus.Open, null, null);
    }
}
