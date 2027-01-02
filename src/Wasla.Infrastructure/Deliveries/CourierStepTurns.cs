namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// How many steps of one courier this process handles at the same moment (WAS-428): the one that runs and one that waits
/// for it. Each holds a connection to the restaurant's database, which its printers and its incoming orders also need, so a
/// phone that sends many at once must not get one for each. Process memory: every process counts on its own.
/// </summary>
internal sealed class CourierStepTurns
{
    internal const int AtOnce = 2;

    private readonly Dictionary<Guid, int> _steps = [];

    /// <summary>A place for one step until it is disposed, or null when the courier has none left.</summary>
    public IDisposable? TryTake(Guid courierId)
    {
        lock (_steps)
        {
            var taken = _steps.GetValueOrDefault(courierId);
            if (taken >= AtOnce)
                return null;
            _steps[courierId] = taken + 1;
            return new Place(this, courierId);
        }
    }

    private void GiveBack(Guid courierId)
    {
        lock (_steps)
        {
            if (--_steps[courierId] == 0)
                _steps.Remove(courierId);
        }
    }

    private sealed class Place(CourierStepTurns turns, Guid courierId) : IDisposable
    {
        private int _returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
                turns.GiveBack(courierId);
        }
    }
}
