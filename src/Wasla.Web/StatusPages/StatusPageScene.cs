namespace Wasla.Web.StatusPages;

/// <summary>Where a status page is shown: it decides the page's frame, its sentence and its way back.</summary>
public enum StatusPageSite
{
    /// <summary>A restaurant's address: the page stands on its own and leads back to the panel.</summary>
    Panel,

    /// <summary>The public site: the same page between the site's own header and footer, leading to the homepage.</summary>
    Marketing,

    /// <summary>A restaurant's order page host: a plain page with the restaurant's name, leading back to the menu.</summary>
    OrderPage
}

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
    Pepper,
    Tea,
    Cloche,
    Bread,
    Milk
}

/// <summary>
/// Picks the drawing of a status page at random. Nothing is kept in the browser, so a drawing may come twice in a row.
/// The choice knows only the kind of the page: it never looks at the address or the record, so it cannot tell a foreign
/// order from one that never existed.
/// </summary>
public sealed class StatusPageScenePicker
{
    private static readonly StatusPageScene[] NotFoundScenes =
    [
        StatusPageScene.Plate, StatusPageScene.Pizza, StatusPageScene.Bag, StatusPageScene.Cat,
        StatusPageScene.Burger, StatusPageScene.Fridge, StatusPageScene.Printer, StatusPageScene.Pepper,
        StatusPageScene.Tea, StatusPageScene.Cloche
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

    public StatusPageScene Pick(StatusPageKind kind)
    {
        var scenes = ScenesOf(kind);
        return scenes[_next(scenes.Count)];
    }
}
