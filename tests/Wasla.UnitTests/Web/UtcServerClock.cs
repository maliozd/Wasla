using System.Reflection;

namespace Wasla.UnitTests.Web;

/// <summary>
/// Makes this test process behave as on a server whose clock setting is UTC, until it is disposed: the local time zone
/// that <c>ToLocalTime()</c> and <c>DateTime.Now</c> use is UTC. A page that shows the server's local time then shows a
/// time three hours behind Turkey on every machine, a developer's computer on Turkey time included.
/// </summary>
/// <remarks>
/// .NET has no public way to change its local time zone and reads no TZ variable on Windows, so this replaces the
/// runtime's private time zone cache. It affects the whole process: use it only in <see cref="UtcServerClockCollection"/>.
/// If a new runtime names these fields differently, the constructor fails; it never leaves the machine's zone in place.
/// </remarks>
internal sealed class UtcServerClock : IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private readonly FieldInfo _cacheField;
    private readonly object? _machineCache;

    public UtcServerClock()
    {
        _cacheField = Field(typeof(TimeZoneInfo), "s_cachedData");
        _machineCache = _cacheField.GetValue(null);

        var cache = Activator.CreateInstance(_cacheField.FieldType, nonPublic: true)!;
        Field(cache.GetType(), "_localTimeZone").SetValue(cache, TimeZoneInfo.Utc);
        // Windows keeps the current year's offset for DateTime.Now apart from the zone.
        if (OperatingSystem.IsWindows())
        {
            var now = Field(cache.GetType(), "_oneYearLocalFromUtc");
            now.SetValue(cache, Activator.CreateInstance(now.FieldType, Private, null, [DateTime.UtcNow.Year, TimeSpan.Zero, null], null));
        }
        _cacheField.SetValue(null, cache);

        var instant = new DateTime(2026, 10, 6, 21, 30, 0, DateTimeKind.Utc);
        if (instant.ToLocalTime().TimeOfDay != instant.TimeOfDay || (DateTime.Now - DateTime.UtcNow).Duration() > TimeSpan.FromMinutes(1))
        {
            Dispose();
            throw new InvalidOperationException("The process still uses the machine's time zone.");
        }
    }

    public void Dispose() => _cacheField.SetValue(null, _machineCache);

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Private) ?? throw new InvalidOperationException($"{type} has no field {name} in this runtime.");
}

/// <summary>The tests that change the process's time zone (<see cref="UtcServerClock"/>); never in parallel with others.</summary>
[CollectionDefinition(nameof(UtcServerClockCollection), DisableParallelization = true)]
public sealed class UtcServerClockCollection;
