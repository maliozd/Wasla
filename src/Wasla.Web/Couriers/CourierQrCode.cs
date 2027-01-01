using System.Text;
using QRCoder;

namespace Wasla.Web.Couriers;

/// <summary>
/// Draws a courier connection code (WAS-381) or the address of a restaurant's order page (WAS-412). It is always dark on
/// white with its quiet zone, also in the night theme, because a phone's camera needs that contrast.
/// </summary>
public static class CourierQrCode
{
    /// <summary>The image as a <c>data:</c> address, so the code is never part of an address the server would log.</summary>
    public static string ToDataUri(string text) =>
        "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(ToSvg(text)));

    public static string ToSvg(string text)
    {
        using var data = Data(text);

        // The matrix includes the quiet zone of four modules.
        var modules = data.ModuleMatrix;
        var path = new StringBuilder();
        for (var y = 0; y < modules.Count; y++)
        {
            for (var x = 0; x < modules[y].Length; x++)
            {
                if (!modules[y][x])
                    continue;
                var start = x;
                while (x + 1 < modules[y].Length && modules[y][x + 1])
                    x++;
                path.Append('M').Append(start).Append(' ').Append(y).Append('h').Append(x - start + 1).Append("v1H").Append(start).Append('z');
            }
        }

        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {modules.Count} {modules.Count}\" shape-rendering=\"crispEdges\">" +
               $"<path fill=\"#fff\" d=\"M0 0h{modules.Count}v{modules.Count}H0z\"/><path fill=\"#28231f\" d=\"{path}\"/></svg>";
    }

    /// <summary>The same picture as a PNG file for a restaurant to print or send, large enough for a poster.</summary>
    public static byte[] ToPng(string text)
    {
        using var data = Data(text);
        using var png = new PngByteQRCode(data);
        return png.GetGraphic(PngPixelsPerModule);
    }

    private const int PngPixelsPerModule = 24;

    private static QRCodeData Data(string text) => QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
}
