using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ThemarIP.Infrastructure.Services.Sms;

/// <summary>
/// Shared safety, non-transaction filtering, balance stripping, merchant cleanup,
/// and foreign-currency-to-OMR conversion utilities for bank SMS ingestion.
/// </summary>
public static class SmsSafetyAndFxHelper
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);

    // Approximate standard OMR exchange rates (OMR is pegged to USD at ~0.3845-0.385).
    private static readonly Dictionary<string, decimal> ToOmrRates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OMR"] = 1.000m,
        ["RO"] = 1.000m,
        ["R.O."] = 1.000m,
        ["USD"] = 0.385m,
        ["$"] = 0.385m,
        ["AED"] = 0.1048m,
        ["SAR"] = 0.1026m,
        ["QAR"] = 0.1057m,
        ["BHD"] = 1.021m,
        ["KWD"] = 1.255m,
        ["EUR"] = 0.415m,
        ["GBP"] = 0.488m,
        ["CHF"] = 0.436m,
        ["JOD"] = 0.543m,
        ["INR"] = 0.0046m,
        ["EGP"] = 0.0078m,
        ["TRY"] = 0.0110m,
        ["CAD"] = 0.278m,
        ["AUD"] = 0.250m,
        ["SGD"] = 0.287m,
        ["MYR"] = 0.087m,
        ["THB"] = 0.0112m,
        ["JPY"] = 0.00255m,
        ["CNY"] = 0.053m,
        ["PKR"] = 0.00138m,
        ["PHP"] = 0.0066m,
    };

    private static readonly Regex HardNonTransactionRegex = new(
        @"(?:\bOTP\b|one[- ]time\s+password|verification\s+code|security\s+code|authentication\s+code|\bpasscode\b|do\s+not\s+share|3d\s*secure|valid\s+for\s+\d+\s*(?:min|sec)|%\s*off\b|t&c(?:s)?\s*apply|terms\s*(?:&|and)\s*conditions|\bunsub(?:scribe)?\b|opt[- ]?out|valid\s+(?:until|till|from)|(?:exclusive|special|limited[- ]time)\s+offer|offer\s+valid|(?:get|earn|win|enjoy|save)\s+up\s+to\b|stand\s+a\s+chance|chance\s+to\s+win|\braffle\b|lucky\s+draw|promo\s*code|\bvoucher\b|\bcoupon\b|apply\s+now|download\s+the\s+app|top\s+up\s+your\s+phone|scheduled\s+maintenance|system\s+maintenance|maintenance\s+of\s+our|pre[- ]?approved|when\s+you\s+spend|cashback\s+(?:offer|campaign|promo)|https?://|onelink\.to|bit\.ly)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex PromoRewardWordsRegex = new(
        @"\b(?:cash\s*back|discount|promo(?:tion|tional)?|offer|reward\s+points|bonus\s+points|loyalty\s+points|campaign|win\s+OMR|win\s+RO)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex RealCreditSettlementRegex = new(
        @"(?:has\s+been\s+credited|is\s+credited|credited\s+(?:to|with)\s+your|you\s+have\s+received\s+(?:OMR|RO|USD|AED|SAR|EUR|GBP))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex TransactionActionSignalRegex = new(
        @"\b(?:debited|credited|used\s+for|spent|paid|purchase(?:d)?|withdrawn|withdrawal|transferred|transfer\s+(?:to|from|of)|sent\s+(?:OMR|RO|USD|AED|SAR|EUR|GBP)|received\s+(?:OMR|RO|USD|AED|SAR|EUR|GBP)|charged|deducted|payment\s+(?:of|to|for)|txn\s+(?:of|for)|transaction\s+(?:of|for)|pos\s+purchase|atm\s+withdrawal|bill\s+payment|mobile\s+payment|deposit(?:ed)?|salary|refund(?:ed)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex BalanceTailRegex = new(
        @"(?:new\s+)?(?:avail(?:able)?\s*(?:bal(?:ance)?|limit)|avl\.?\s*(?:bal(?:ance)?|limit)|curr(?:ent)?\s*bal(?:ance)?|rem(?:aining)?\s*(?:bal(?:ance)?|limit)|bal(?:ance)?\s*(?:after|is|:)).*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
        Timeout);

    private static readonly Regex CurrencyPrefixAmountRegex = new(
        @"\b(OMR|RO|R\.O\.|USD|AED|SAR|EUR|GBP|KWD|BHD|QAR|INR|EGP|TRY|JOD|CHF|CAD|AUD|JPY|CNY|MYR|THB|SGD|PKR|PHP)\s*([0-9][0-9,]*(?:\.[0-9]{1,3})?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex CurrencySuffixAmountRegex = new(
        @"\b([0-9][0-9,]*(?:\.[0-9]{1,3})?)\s*(OMR|RO|R\.O\.|USD|AED|SAR|EUR|GBP|KWD|BHD|QAR|INR|EGP|TRY|JOD|CHF|CAD|AUD|JPY|CNY|MYR|THB|SGD|PKR|PHP)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex DollarAmountRegex = new(
        @"\$\s*([0-9][0-9,]*(?:\.[0-9]{1,2})?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex AtMerchantRegex = new(
        @"\bat\s+([A-Za-z0-9][A-Za-z0-9\s&'._/*-]{1,50}?)(?=\s+on\s+\d|\s+on\s+[A-Za-z]{3}|\s+(?:avl|avail|available|bal|balance|card|a/c|acct|ref|txn)\b|[.,;]|\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    private static readonly Regex ToFromPartyRegex = new(
        @"\b(?:to|from)\s+([A-Za-z0-9][A-Za-z0-9\s&'._#*-]{1,45}?)(?=\s+(?:from|in|on|using|via|avl|avail|available|bal|txn|ref)\b|[.,;]|\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        Timeout);

    /// <summary>
    /// Returns true if the message is an OTP, promotional offer, cashback ad, maintenance notice,
    /// or other non-transaction message that must NEVER be recorded as a financial transaction.
    /// </summary>
    public static bool IsNonTransactionMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return true;
        var norm = Regex.Replace(message, @"\s+", " ").Trim();

        if (HardNonTransactionRegex.IsMatch(norm))
            return true;

        // Promotional cashback/discount/reward ads unless it's an explicit settled account credit
        if (PromoRewardWordsRegex.IsMatch(norm) && !RealCreditSettlementRegex.IsMatch(norm))
            return true;

        return false;
    }

    /// <summary>True when the SMS contains a genuine financial transaction verb/phrase.</summary>
    public static bool HasTransactionActionSignal(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return TransactionActionSignalRegex.IsMatch(message);
    }

    /// <summary>
    /// Removes available-balance / available-limit suffixes so balance figures
    /// (e.g. "Avl Bal OMR 36,578.022") are never extracted as the transaction amount.
    /// </summary>
    public static string StripBalanceSection(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        return BalanceTailRegex.Replace(message, string.Empty).Trim();
    }

    /// <summary>
    /// Extracts the transaction amount and ISO currency code from the non-balance portion of an SMS.
    /// Supports OMR/RO and all common foreign currencies (USD, AED, SAR, EUR, GBP, etc.) with comma grouping.
    /// </summary>
    public static (decimal Amount, string Currency) ExtractTransactionAmountAndCurrency(string? message)
    {
        var txPart = StripBalanceSection(message);
        if (string.IsNullOrWhiteSpace(txPart)) return (0m, "OMR");

        // 1. Prefer explicit currency + amount (e.g. "USD 5.00", "OMR 12.500", "AED 150")
        var m = CurrencyPrefixAmountRegex.Match(txPart);
        if (m.Success && TryParseAmount(m.Groups[2].Value, out var val1))
        {
            return (val1, NormalizeCurrency(m.Groups[1].Value));
        }

        // 2. Amount + currency (e.g. "5.00 USD", "12.500 OMR")
        m = CurrencySuffixAmountRegex.Match(txPart);
        if (m.Success && TryParseAmount(m.Groups[1].Value, out var val2))
        {
            return (val2, NormalizeCurrency(m.Groups[2].Value));
        }

        // 3. Dollar sign (e.g. "$5.00")
        m = DollarAmountRegex.Match(txPart);
        if (m.Success && TryParseAmount(m.Groups[1].Value, out var valDollar))
        {
            return (valDollar, "USD");
        }

        // 4. Keyword + bare number (only inside txPart, never after Avl Bal)
        m = Regex.Match(
            txPart,
            @"(?:used\s+for|debited\s+(?:by|with|for)|credited\s+with|paid|spent|purchase\s+of|amount(?:\s+is)?(?:\s*:)?)\s*([0-9][0-9,]*(?:\.[0-9]{1,3})?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            Timeout);
        if (m.Success && TryParseAmount(m.Groups[1].Value, out var val3))
        {
            return (val3, "OMR");
        }

        return (0m, "OMR");
    }

    public static string NormalizeCurrency(string? raw)
    {
        var c = (raw ?? "OMR").Trim().ToUpperInvariant();
        if (c is "RO" or "R.O." or "R.O" or "OMR" or "") return "OMR";
        if (c == "$") return "USD";
        return c;
    }

    /// <summary>
    /// Converts a foreign-currency amount into OMR (rounded to 3 decimal places / baisa).
    /// </summary>
    public static (decimal OmrAmount, bool Converted) ConvertToOmr(decimal amount, string? currency)
    {
        var norm = NormalizeCurrency(currency);
        if (norm == "OMR" || amount <= 0) return (Math.Round(amount, 3, MidpointRounding.AwayFromZero), false);

        if (ToOmrRates.TryGetValue(norm, out var rate))
        {
            return (Math.Round(amount * rate, 3, MidpointRounding.AwayFromZero), true);
        }

        // Unknown currency: keep numeric value rounded to 3 decimals without pretending conversion succeeded
        return (Math.Round(amount, 3, MidpointRounding.AwayFromZero), false);
    }

    /// <summary>
    /// Extracts a concise merchant/counterparty label from an SMS so the entire raw SMS
    /// is never stored as the displayed merchant title.
    /// </summary>
    public static string ExtractCleanMerchant(string? rawMessage, string direction, string bankName)
    {
        var txPart = StripBalanceSection(rawMessage);
        if (string.IsNullOrWhiteSpace(txPart))
            return direction == "CREDIT" ? $"{bankName} Credit" : $"{bankName} Purchase";

        var m = AtMerchantRegex.Match(txPart);
        if (m.Success)
        {
            var candidate = CleanMerchantText(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate;
        }

        m = ToFromPartyRegex.Match(txPart);
        if (m.Success)
        {
            var candidate = CleanMerchantText(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(candidate) &&
                !candidate.StartsWith("your ", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        if (txPart.Contains("ATM", StringComparison.OrdinalIgnoreCase))
            return $"{bankName} ATM Withdrawal";

        return direction == "CREDIT" ? $"{bankName} Credit" : $"{bankName} Card Purchase";
    }

    /// <summary>
    /// Returns true if a string looks like a full raw bank SMS rather than a clean merchant name.
    /// </summary>
    public static bool LooksLikeRawSms(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var s = text.Trim();
        if (s.Length > 75) return true;
        if (Regex.IsMatch(s, @"(?:avl\.?\s*bal|available\s*(?:balance|limit)|dear\s+customer|your\s+(?:nbo|bm|bank|debit|credit)?\s*card\b|a/c\s+\d|used\s+for\s+(?:OMR|USD|AED|EUR|GBP))", RegexOptions.IgnoreCase))
            return true;
        return false;
    }

    private static string CleanMerchantText(string raw)
    {
        var s = Regex.Replace(raw ?? string.Empty, @"\s+", " ").Trim().TrimEnd('.', ',', ';', '-', ':');
        s = Regex.Replace(s, @"\s+on\s*$", "", RegexOptions.IgnoreCase).Trim();
        if (s.Length > 60) s = s[..60].TrimEnd();
        return s;
    }

    private static bool TryParseAmount(string raw, out decimal value)
    {
        var cleaned = (raw ?? string.Empty).Replace(",", "").Trim();
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out value) && value > 0;
    }
}
