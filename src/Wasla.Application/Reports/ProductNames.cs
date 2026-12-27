using System.Text;

namespace Wasla.Application.Reports;

/// <summary>When two stored product names are the same product in a report's total list (WAS-198).</summary>
public static class ProductNames
{
    /// <summary>
    /// The name without surrounding spaces and letter case. The four letters i, İ, ı and I count as one, because an
    /// upper-case I is the capital of ı in a Turkish name and of i in an English one ("KIYMALI PIDE", "CHICKEN BURGER").
    /// Nothing else is changed, so different names never meet: no similarity, abbreviation or translation.
    /// </summary>
    public static string Fold(string name) => name
        .Trim()
        .Normalize(NormalizationForm.FormC)
        .Replace('İ', 'i')
        .Replace('I', 'i')
        .Replace('ı', 'i')
        .ToLowerInvariant();
}
