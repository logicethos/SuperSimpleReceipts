using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Core.Receipts;

public sealed record ReceiptDocument(
    string Id,
    string Filename,
    string? SupplierName,
    int? SupplierId,
    DateTimeOffset? InvoiceDate,
    DateTimeOffset AddedAt,
    string? Reference,
    string? Description,
    string CurrencyCode,
    decimal Net,
    decimal Vat,
    decimal Total,
    decimal? ExchangeRate,
    string? Instructions,
    string? ExtractionError,
    bool IsDuplicate,
    bool MatchRejected,
    byte[]? PdfBytes,
    string? MimeType,
    string? FileHash)
{
    public string MatchStatus
    {
        get
        {
            if (IsDuplicate) return "Duplicate";
            if (!string.IsNullOrWhiteSpace(ExtractionError)) return "Extraction failed";
            if (MatchRejected) return "Match rejected";
            if (SupplierId is null or 0) return string.IsNullOrWhiteSpace(SupplierName) ? "No supplier" : "Unmatched";
            if (!ReceiptTotals.TotalsAgree(Net, Vat, Total)) return "Total mismatch";
            return "Matched";
        }
    }

    public string CurrencySymbol => CurrencyCode.ToUpperInvariant() switch
    {
        "GBP" => "£",
        "USD" => "$",
        "EUR" => "€",
        _ => CurrencyCode
    };
}

public static class ReceiptTotals
{
    public static bool TotalsAgree(decimal net, decimal vat, decimal total, decimal tolerance = 0.01m)
        => Math.Abs((net + vat) - total) <= tolerance;

    public static decimal? ReadMoney(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Number && element.TryGetDecimal(out var number)) return number;
        if (element.ValueKind is JsonValueKind.String &&
            decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }
}

public static class ReceiptParser
{
    public static ReceiptDocument FromInboxItem(JsonElement item)
    {
        var id = Text(item, "id") ?? "";
        var filename = Text(item, "filename") ?? "receipt.pdf";
        var added = ReadDate(item, "date") ?? DateTimeOffset.UtcNow;
        var instructions = Text(item, "instructions");
        var mime = Text(item, "mimeType") ?? Text(item, "mime_type");
        var hash = Text(item, "file_hash");
        byte[]? pdf = null;
        var data = Text(item, "data");
        if (!string.IsNullOrWhiteSpace(data))
        {
            try { pdf = Convert.FromBase64String(data); }
            catch (FormatException) { pdf = null; }
        }

        string? supplier = null;
        int? supplierId = null;
        DateTimeOffset? invoiceDate = null;
        string? reference = null;
        string? description = null;
        var currency = "GBP";
        decimal net = 0, vat = 0, total = 0;
        decimal? rate = null;
        string? error = null;
        var duplicate = false;

        if (item.TryGetProperty("extracted_data", out var extracted) && extracted.ValueKind == JsonValueKind.Object)
        {
            supplier = Text(extracted, "supplier_name");
            supplierId = ReadInt(extracted, "supplier_id");
            invoiceDate = ReadDate(extracted, "date");
            reference = Text(extracted, "reference");
            currency = (Text(extracted, "currency_code") ?? "GBP").ToUpperInvariant();
            net = ReadMoney(extracted, "net_total") ?? 0;
            vat = ReadMoney(extracted, "vat_total") ?? 0;
            total = ReadMoney(extracted, "total") ?? 0;
            rate = ReadMoney(extracted, "exchange_rate");
            error = Text(extracted, "error");
            duplicate = extracted.TryGetProperty("is_duplicate", out var dup) && dup.ValueKind == JsonValueKind.True;
            if (extracted.TryGetProperty("line_items", out var lines) && lines.ValueKind == JsonValueKind.Array && lines.GetArrayLength() > 0)
            {
                var line = lines[0];
                description = Text(line, "description");
                if (net == 0) net = ReadMoney(line, "unit_net") ?? 0;
            }
        }

        return new ReceiptDocument(
            id, filename, supplier, supplierId, invoiceDate, added, reference, description, currency,
            net, vat, total, rate, instructions, error, duplicate, false, pdf, mime, hash);
    }

    private static decimal? ReadMoney(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? ReceiptTotals.ReadMoney(value) : null;

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static DateTimeOffset? ReadDate(JsonElement element, string name)
    {
        var text = Text(element, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;
        return null;
    }
}

public static class MinimalPdf
{
    public static byte[] Create(string title, IReadOnlyList<string> lines)
    {
        var commands = new StringBuilder();
        commands.Append("BT /F1 18 Tf 48 760 Td (");
        commands.Append(Escape(title));
        commands.Append(") Tj");
        foreach (var line in lines)
        {
            commands.Append(" 0 -24 Td (");
            commands.Append(Escape(line));
            commands.Append(") Tj");
        }
        commands.Append(" ET");
        var stream = commands.ToString();

        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };

        var builder = new StringBuilder();
        builder.Append("%PDF-1.4\n");
        var offsets = new int[objects.Length + 1];
        for (var i = 0; i < objects.Length; i++)
        {
            offsets[i + 1] = Encoding.ASCII.GetByteCount(builder.ToString());
            builder.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.Append("xref\n0 ").Append(objects.Length + 1).Append('\n');
        builder.Append("0000000000 65535 f \n");
        for (var i = 1; i <= objects.Length; i++)
            builder.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        builder.Append("trailer << /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n");
        builder.Append(xref).Append("\n%%EOF");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private static string Escape(string value)
    {
        var cleaned = new string(value.Select(ch => ch is >= ' ' and <= '~' ? ch : ' ').ToArray());
        return cleaned.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);
    }
}
