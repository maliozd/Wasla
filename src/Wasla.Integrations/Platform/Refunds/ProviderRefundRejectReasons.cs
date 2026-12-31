namespace Wasla.Integrations.Platform.Refunds;

/// <summary>
/// The reasons a restaurant can reject a refund request for, as the platform documents them. A client checks a reason against
/// this list before it sends one. Orders keeps the list its screens offer (<c>OrderRefundRules.RejectReasons</c>), and a
/// parity test requires the two to be equal.
/// </summary>
public static class ProviderRefundRejectReasons
{
    /// <summary>Trendyol GO's reasons and their documented Turkish words ("Accept - Unresolve Return Orders", read 2026-12-31).</summary>
    public static IReadOnlyDictionary<int, string> TrendyolGo { get; } = new SortedDictionary<int, string>
    {
        [5000] = "Gönderdiğim ürün yanlış değil.",
        [5001] = "Gönderdiğim ürün kusurlu değil.",
        [5002] = "Müşteriyle görüşüldü-sorun çözüldü / Müşteriye ürünü yeniden göndereceğim.",
        [5003] = "Gönderdiğim ürünlerde eksik yok.",
        [5004] = "Satıcı kaynaklı gecikme yok.",
        [5005] = "Ürünler müşteriye teslim edildi.",
        [5006] = "İletilen görseller veya bilgiler yanlış / yetersiz.",
        [5007] = "Fiş gönderilmişti, yeni fiş kesemiyorum.",
        [5016] = "Fiş müşteriye yeniden gönderildi, iade yapılmayacak.",
        [5017] = "Ürün notu eklenmemişti / eklenen not uygulanabilir değildi."
    };
}
