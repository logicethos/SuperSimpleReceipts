using System.Text.RegularExpressions;

namespace SSReceipts.Core.Receipts;

/// <summary>
/// Suffix strip shared by the review API and the desktop reconciliation module.
/// The pattern matches the API's previous local function, including culture-sensitive ToLower.
/// </summary>
public static partial class SupplierNameNormalizer
{
    private static readonly Regex CompanySuffix = SuffixRegex();

    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return CompanySuffix.Replace(value.ToLower(), "").Trim();
    }

    [GeneratedRegex(@"\b(services|ltd|limited|plc|uk|group|llp|accounting|accountancy|solutions|intl|international)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SuffixRegex();
}
