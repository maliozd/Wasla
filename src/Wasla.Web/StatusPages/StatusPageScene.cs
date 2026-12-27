namespace Wasla.Web.StatusPages;

/// <summary>What a status page tells the person who opened it.</summary>
public enum StatusPageKind
{
    /// <summary>404: an address without a page, or a record that is gone.</summary>
    PageNotFound,

    /// <summary>404 under <c>/orders/details</c>: an unknown, a foreign and a malformed order alike.</summary>
    OrderNotFound,

    /// <summary>400: the form came from a page opened before the sign-in changed, so nothing was saved.</summary>
    NotSaved
}

/// <summary>The drawings of the status pages. The names are also the CSS scene names and the drawing file names.</summary>
public enum StatusPageScene
{
    Plate,
    Pizza,
    Bag,
    Cat,
    Burger,
    Fridge,
    Printer,
    Bread,
    Milk
}

/// <summary>
/// Picks the drawing of a status page at random, never the one this browser saw last. The choice knows only the kind of
/// the page: it never looks at the address or the record, so it cannot tell a foreign order from one that never existed.
/// </summary>
public sealed class StatusPageScenePicker
{
    private static readonly StatusPageScene[] NotFoundScenes =
    [
        StatusPageScene.Plate, StatusPageScene.Pizza, StatusPageScene.Bag, StatusPageScene.Cat,
        StatusPageScene.Burger, StatusPageScene.Fridge, StatusPageScene.Printer
    ];

    private static readonly StatusPageScene[] NotSavedScenes = [StatusPageScene.Bread, StatusPageScene.Milk];

    private readonly Func<int, int> _next;

    public StatusPageScenePicker()
        : this(Random.Shared.Next)
    {
    }

    /// <param name="next">Returns a number from 0 up to, not including, its argument.</param>
    public StatusPageScenePicker(Func<int, int> next)
    {
        _next = next;
    }

    public static IReadOnlyList<StatusPageScene> ScenesOf(StatusPageKind kind) =>
        kind == StatusPageKind.NotSaved ? NotSavedScenes : NotFoundScenes;

    public StatusPageScene Pick(StatusPageKind kind, StatusPageScene? last)
    {
        var candidates = ScenesOf(kind).Where(scene => scene != last).ToArray();
        return candidates[_next(candidates.Length)];
    }
}
