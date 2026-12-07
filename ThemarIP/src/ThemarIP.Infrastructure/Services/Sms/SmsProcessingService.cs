using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThemarIP.Application.Common;
using ThemarIP.Application.Common.Interfaces;
using ThemarIP.Application.DTOs.Sms;
using ThemarIP.Application.DTOs.Statements;
using ThemarIP.Application.Interfaces.Statements;
using ThemarIP.Domain.Entities.Sms;

namespace ThemarIP.Infrastructure.Services.Sms;

public class SmsProcessingService : ISmsProcessingService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IApplicationDbContext _db;
    private readonly IBankNotificationParserService _notifications;
    private readonly IBankTransactionMessageParserService _messageParser;
    private readonly ITransactionNotificationService _txNotifications;
    private readonly ILogger<SmsProcessingService> _log;

    public SmsProcessingService(
        IApplicationDbContext db,
        IBankNotificationParserService notifications,
        IBankTransactionMessageParserService messageParser,
        ITransactionNotificationService txNotifications,
        ILogger<SmsProcessingService> log)
    {
        _db = db;
        _notifications = notifications;
        _messageParser = messageParser;
        _txNotifications = txNotifications;
        _log = log;
    }

    // ───────────────────────── Ingestion ─────────────────────────

    public async Task<SmsIngestResultDto> IngestAsync(Guid userId, SmsIngestRequestDto request)
    {
        var rawSender = request.Sender;
        var rawMsg = request.Message;

        if (request.ExtraFields != null)
        {
            foreach (var kv in request.ExtraFields)
            {
                var k = kv.Key.Trim().ToLowerInvariant();
                var val = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.ToString();
                if (string.IsNullOrWhiteSpace(val)) continue;

                if (string.IsNullOrWhiteSpace(rawSender) && (k == "sender" || k == "from" || k == "bank" || k == "address"))
                {
                    rawSender = val;
                }
                else if (string.IsNullOrWhiteSpace(rawMsg) && (k == "message" || k == "text" || k == "body" || k == "content" || k == "sms" || k == "msg" || k == "input" || k == "shortcut input"))
                {
                    rawMsg = val;
                }
            }

            // If message is still empty, pick any non-empty extra field that looks like an SMS body
            if (string.IsNullOrWhiteSpace(rawMsg))
            {
                foreach (var kv in request.ExtraFields)
                {
                    var val = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.ToString();
                    if (!string.IsNullOrWhiteSpace(val) && val.Length > 15 && !string.Equals(val, rawSender, StringComparison.OrdinalIgnoreCase))
                    {
                        rawMsg = val;
                        break;
                    }
                }
            }
        }

        // Allow explicit user override if Email or UserId is provided in payload (e.g. shared iOS Shortcut template)
        if (request.UserId.HasValue && request.UserId.Value != Guid.Empty)
        {
            var explicitUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == request.UserId.Value);
            if (explicitUser != null) userId = explicitUser.Id;
        }
        else if (!string.IsNullOrWhiteSpace(request.Email))
        {
            var normEmail = request.Email.Trim().ToLowerInvariant();
            var explicitUser = await _db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normEmail);
            if (explicitUser != null) userId = explicitUser.Id;
        }

        var sender = (rawSender ?? string.Empty).Trim();
        var message = SmsParsingEngine.Normalize(rawMsg);
        if (string.IsNullOrWhiteSpace(sender) && !string.IsNullOrWhiteSpace(message))
        {
            sender = "bank muscat";
        }
        var received = request.ReceivedAtMs.HasValue
            ? DateTimeOffset.FromUnixTimeMilliseconds(request.ReceivedAtMs.Value)
            : DateTimeOffset.UtcNow;

        var entry = new SmsProcessingLog
        {
            UserId = userId,
            Sender = Truncate(sender, 64),
            RawMessage = Truncate(message, 2000),
            MessageHash = Hash(userId, sender, message),
            ReceivedAt = received
        };

        try
        {
            if (sender.Length == 0 || message.Length == 0)
                return await Finish(entry, "ValidationFailed", "Sender and message are required.");
            if (message.Length > 2000)
                return await Finish(entry, "ValidationFailed", "Message too long.");

            // Hard non-transaction gate BEFORE any rule or fallback runs:
            // OTPs, promotional cashback offers, marketing links, and maintenance notices must never affect finances.
            if (SmsSafetyAndFxHelper.IsNonTransactionMessage(message))
                return await Finish(entry, "Ignored", "Non-transaction message (OTP / promotional / maintenance).");

            // Exact-duplicate guard (device retries, re-delivered broadcasts).
            if (await _db.SmsProcessingLogs.AnyAsync(l => l.UserId == userId && l.MessageHash == entry.MessageHash && l.Status == "Saved"))
                return await Finish(entry, "Duplicate", "This SMS was already processed.");

            // Link user's selected bank(s) (supports multi-bank selection in user.AccountNumber)
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
            var selection = BankCatalog.ParseSelection(user?.AccountNumber);

            var allRules = await _db.BankSmsRules.ToListAsync();
            var userRules = selection.Count > 0
                ? allRules.Where(r => BankCatalog.IsSelected(r.BankCode, r.BankName, selection)).ToList()
                : allRules;

            // Respect the admin's Active switch so a paused rule stays paused.
            // Prefer rules for the user's selected banks, falling back to any active rule matching the sender.
            var rules = userRules
                .Where(r => r.IsActive && SenderMatches(r.SenderIds, sender))
                .OrderByDescending(r => r.UpdatedAt)
                .ToList();

            if (rules.Count == 0)
            {
                rules = allRules
                    .Where(r => r.IsActive && SenderMatches(r.SenderIds, sender))
                    .OrderByDescending(r => r.UpdatedAt)
                    .ToList();
            }

            BankSmsRule? used = null;
            SmsRuleTestResultDto? parsed = null;
            foreach (var r in rules)
            {
                var (res, _) = SmsParsingEngine.RunAny(ToDto(r), message, received);
                if (res != null) { used = r; parsed = res; break; }
            }

            SmsExtractedDto? ex = parsed?.Extracted;
            var resolvedBank = used != null
                ? BankCatalog.Canonical(used.BankCode, used.BankName)
                : (selection.Count > 0 ? selection[0] : BankCatalog.Canonical(null, sender));

            // Fallback to smart Omani multi-bank SMS parser if no strict regex rule matched (excluding OTPs & promos)
            if (ex == null || ex.Amount <= 0)
            {
                if (!SmsSafetyAndFxHelper.IsNonTransactionMessage(message))
                {
                    var smartParsed = await _notifications.ParseNotificationAsync(new IngestNotificationRequestDto
                    {
                        SourceType = "SMS",
                        EmailSender = sender,
                        RawMessage = message,
                        UserId = userId,
                        AutoConfirm = false
                    });

                    if (smartParsed != null && smartParsed.Amount > 0 && smartParsed.Confidence > 0)
                    {
                        resolvedBank = BankCatalog.Canonical(null, !string.IsNullOrWhiteSpace(smartParsed.BankName) ? smartParsed.BankName : sender);
                        used ??= rules.FirstOrDefault() ?? allRules.FirstOrDefault(r => string.Equals(r.BankCode, resolvedBank.Code, StringComparison.OrdinalIgnoreCase));
                        var cleanMerchant = !string.IsNullOrWhiteSpace(smartParsed.MatchedMerchant)
                            ? smartParsed.MatchedMerchant
                            : smartParsed.Narration;
                        ex = new SmsExtractedDto
                        {
                            Amount = smartParsed.Amount,
                            Currency = string.IsNullOrWhiteSpace(smartParsed.Currency) ? "OMR" : smartParsed.Currency,
                            Type = string.IsNullOrWhiteSpace(smartParsed.Direction) ? "DEBIT" : smartParsed.Direction.ToUpperInvariant(),
                            Merchant = cleanMerchant,
                            Narration = cleanMerchant,
                            Reference = string.IsNullOrWhiteSpace(smartParsed.AccountReference) ? null : smartParsed.AccountReference,
                            Date = smartParsed.TransactionDate,
                            Balance = smartParsed.BalanceAfter
                        };
                    }
                }
            }

            if (ex == null)
            {
                if (rules.Count == 0)
                    return await Finish(entry, "NoRule", $"No active rule for sender '{sender}'.");
                return await Finish(entry, "NoMatch", "Message did not match any active rule for this sender.");
            }

            // Guard against capturing Available Balance / Limit as the transaction amount (e.g. NBO USD SMS + Avl Bal OMR)
            {
                var (txPartAmt, txPartCurr) = SmsSafetyAndFxHelper.ExtractTransactionAmountAndCurrency(message);
                var capturedBalanceByMistake = ex.Balance.HasValue && ex.Amount == ex.Balance.Value && txPartAmt > 0 && txPartAmt != ex.Balance.Value;
                var strippedMismatch = txPartAmt > 0 &&
                    !string.Equals(SmsSafetyAndFxHelper.NormalizeCurrency(txPartCurr), "OMR", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(SmsSafetyAndFxHelper.NormalizeCurrency(ex.Currency), "OMR", StringComparison.OrdinalIgnoreCase) &&
                    txPartAmt != ex.Amount;
                if (capturedBalanceByMistake || strippedMismatch)
                {
                    ex.Amount = txPartAmt;
                    ex.Currency = txPartCurr;
                }
            }

            // Convert foreign currency (e.g. USD 5.00) into OMR for consistent totals & budgets,
            // while preserving original currency notation in the merchant/narration label.
            string? foreignCurrencyNote = null;
            var normalizedCurrency = SmsSafetyAndFxHelper.NormalizeCurrency(ex.Currency);
            if (!string.Equals(normalizedCurrency, "OMR", StringComparison.OrdinalIgnoreCase))
            {
                var origAmount = ex.Amount;
                var (omrAmount, converted) = SmsSafetyAndFxHelper.ConvertToOmr(origAmount, normalizedCurrency);
                if (converted && omrAmount > 0)
                {
                    foreignCurrencyNote = $" ({normalizedCurrency} {origAmount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})";
                    ex.Amount = omrAmount;
                    ex.Currency = "OMR";
                }
                else
                {
                    ex.Currency = normalizedCurrency;
                }
            }
            else
            {
                ex.Currency = "OMR";
            }

            // Pre-save parser gate: if the structured message parser classifies this as non-transaction (0% confidence),
            // do NOT save it as a financial transaction.
            try
            {
                var preCheck = await _messageParser.ParseMessageAsync(new ParseBankMessageRequestDto
                {
                    BankCode = resolvedBank.Code,
                    Sender = sender,
                    RawMessage = message,
                    FallbackAmount = ex.Amount,
                    FallbackCurrency = ex.Currency,
                    FallbackDirection = ex.Type,
                    FallbackDate = ex.Date ?? received
                });
                if (string.Equals(preCheck.TransactionType, "IGNORED_PROMO_OTP", StringComparison.OrdinalIgnoreCase) ||
                    (preCheck.ConfidenceScore == 0 && (preCheck.GeneratedDescription?.Contains("Non-transaction", StringComparison.OrdinalIgnoreCase) == true)))
                {
                    return await Finish(entry, "Ignored", "Non-transaction message (0% confidence).");
                }
            }
            catch (Exception preEx)
            {
                _log.LogWarning(preEx, "Pre-save message check warning");
            }

            if (used != null)
            {
                entry.RuleId = used.Id;
                entry.RuleVersion = used.Version;
            }
            entry.ExtractedJson = JsonSerializer.Serialize(ex, Json);
            entry.Reference = Truncate(ex.Reference, 128);

            var invalid = SmsParsingEngine.Validate(ex);
            if (invalid != null)
                return await Finish(entry, "ValidationFailed", invalid, ex);

            // Reference-based duplicate (same bank reference already saved for this user/rule).
            if (!string.IsNullOrEmpty(ex.Reference) && used != null &&
                await _db.SmsProcessingLogs.AnyAsync(l => l.UserId == userId && l.RuleId == used.Id && l.Reference == ex.Reference && l.Status == "Saved"))
                return await Finish(entry, "Duplicate", $"Reference {ex.Reference} already processed.", ex);

            // Semantic duplicate guard: the same real-world transaction may already exist (live SMS listener,
            // inbox history sync, statement import). Same user + amount + direction + time (±2 min)
            // and, when both sides know it, the same resulting balance.
            {
                var txType = string.Equals(ex.Type, "CREDIT", StringComparison.OrdinalIgnoreCase)
                    ? ThemarIP.Domain.Enums.Pfm.TransactionType.Credit
                    : ThemarIP.Domain.Enums.Pfm.TransactionType.Debit;
                var when = ex.Date ?? received;
                var sameAmount = await _db.PfmTransactions
                    .Where(t => t.UserId == userId && t.Amount == ex.Amount && t.TransactionType == txType)
                    .Select(t => new { t.TransactionDate, t.BalanceAfter })
                    .ToListAsync();
                var already = sameAmount.Any(t =>
                    Math.Abs((t.TransactionDate - when).TotalMinutes) <= 2 &&
                    (!t.BalanceAfter.HasValue || !ex.Balance.HasValue || t.BalanceAfter.Value == ex.Balance.Value));
                if (already)
                    return await Finish(entry, "Duplicate", "An identical transaction (amount, direction, time) already exists.", ex);
            }

            var (merchantId, narration) = await MatchMerchantAsync(ex, message, resolvedBank.Name);
            if (!string.IsNullOrEmpty(foreignCurrencyNote) &&
                !narration.Contains(foreignCurrencyNote.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                narration = Truncate(narration + foreignCurrencyNote, 512) ?? narration;
            }

            var txId = await _notifications.ConfirmAndSaveNotificationAsync(new ConfirmNotificationRequestDto
            {
                UserId = userId,
                Transaction = new ParsedNotificationResultDto
                {
                    BankName = resolvedBank.Name,
                    SourceType = "SMS",
                    Amount = ex.Amount,
                    Currency = ex.Currency,
                    Direction = ex.Type,
                    Narration = narration,
                    TransactionDate = ex.Date ?? received,
                    BalanceAfter = ex.Balance,
                    MatchedMerchantId = merchantId
                }
            });

            // The shared save path defaults bank fields; stamp the real bank on the row we just created.
            var tx = await _db.PfmTransactions.FirstOrDefaultAsync(t => t.Id == txId);
            var bank = resolvedBank;
            if (tx != null)
            {
                tx.BankName = bank.Name;
                tx.BankCode = bank.Code;
            }
            if (user != null)
            {
                var existingBanks = BankCatalog.ParseSelection(user.AccountNumber).Select(b => b.Name).ToList();
                if (!existingBanks.Any(b => string.Equals(b, bank.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    existingBanks.Add(bank.Name);
                    user.AccountNumber = string.Join(", ", existingBanks);
                }
            }
            await _db.SaveChangesAsync();

            try
            {
                var parsedMsg = await _messageParser.ParseAndStoreAsync(new ParseBankMessageRequestDto
                {
                    BankCode = bank.Code,
                    Sender = sender,
                    RawMessage = message,
                    FallbackAmount = ex.Amount,
                    FallbackCurrency = ex.Currency,
                    FallbackDirection = ex.Type,
                    FallbackDate = ex.Date ?? received
                }, userId, txId, entry.Id);

                if (!string.IsNullOrWhiteSpace(parsedMsg.GeneratedDescription))
                {
                    ex.Narration = parsedMsg.GeneratedDescription;
                }
            }
            catch (Exception parseEx)
            {
                _log.LogWarning(parseEx, "Could not store ParsedTransactionMessage for SMS {TxId}", txId);
            }

            entry.TransactionId = txId;
            var result = await Finish(entry, "Saved", "Transaction saved.", ex, txId);

            // Notify user ONLY after the new SMS transaction is saved (deduplicated per UserId + TransactionId).
            try
            {
                var merchantLabel = !string.IsNullOrWhiteSpace(ex.Merchant)
                    ? ex.Merchant
                    : (!string.IsNullOrWhiteSpace(ex.Narration) ? ex.Narration : narration);
                var createdNotification = await _txNotifications.NotifyNewSmsTransactionAsync(
                    userId,
                    txId,
                    ex.Amount,
                    ex.Currency,
                    ex.Type,
                    merchantLabel);
                if (createdNotification != null)
                {
                    result.NotificationTitle = createdNotification.Title;
                    result.NotificationBody = createdNotification.Message;
                }
            }
            catch (Exception notifyEx)
            {
                _log.LogWarning(notifyEx, "Could not create/send transaction notification for SMS {TxId}", txId);
            }

            return result;
        }
        catch (Exception e)
        {
            _log.LogError(e, "SMS ingest failed for user {UserId}", userId);
            return await Finish(entry, "Error", "Processing error: " + e.Message);
        }
    }

    private async Task<SmsIngestResultDto> Finish(SmsProcessingLog entry, string status, string details, SmsExtractedDto? ex = null, Guid? txId = null)
    {
        entry.Status = status;
        entry.Details = Truncate(details, 1000) ?? string.Empty;
        _db.SmsProcessingLogs.Add(entry);
        try { await _db.SaveChangesAsync(); } catch (Exception e) { _log.LogError(e, "Could not write SMS log"); }
        return new SmsIngestResultDto { Status = status, Message = details, Extracted = ex, TransactionId = txId };
    }

    private async Task<(Guid? Id, string Narration)> MatchMerchantAsync(SmsExtractedDto ex, string rawMessage, string bankName = "Bank")
    {
        // Always prefer a concise merchant label; never dump the entire raw SMS as the merchant name.
        var cleanMerchant = !SmsSafetyAndFxHelper.LooksLikeRawSms(ex.Merchant)
            ? ex.Merchant!.Trim()
            : (!SmsSafetyAndFxHelper.LooksLikeRawSms(ex.Narration)
                ? ex.Narration!.Trim()
                : SmsSafetyAndFxHelper.ExtractCleanMerchant(rawMessage, ex.Type, bankName));

        var narration = Truncate(cleanMerchant, 256) ?? (ex.Type == "CREDIT" ? $"{bankName} Credit" : $"{bankName} Purchase");
        var text = cleanMerchant;

        var merchants = await _db.PfmMerchants.Include(m => m.Aliases).Where(m => m.IsActive).ToListAsync();

        // 1. Try matching against extracted merchant
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var m in merchants)
            {
                if ((!string.IsNullOrWhiteSpace(m.Name) && text.Contains(m.Name, StringComparison.OrdinalIgnoreCase)) ||
                    m.Aliases.Any(a => !string.IsNullOrWhiteSpace(a.AliasText) && text.Contains(a.AliasText, StringComparison.OrdinalIgnoreCase)))
                    return (m.Id, m.Name);
            }
        }

        // 2. Try matching against full raw message (still returning clean merchant name, not raw SMS)
        if (!string.IsNullOrWhiteSpace(rawMessage))
        {
            foreach (var m in merchants)
            {
                if ((!string.IsNullOrWhiteSpace(m.Name) && rawMessage.Contains(m.Name, StringComparison.OrdinalIgnoreCase)) ||
                    m.Aliases.Any(a => !string.IsNullOrWhiteSpace(a.AliasText) && rawMessage.Contains(a.AliasText, StringComparison.OrdinalIgnoreCase)))
                    return (m.Id, m.Name);
            }
        }

        return (null, narration);
    }

    // ───────────────────────── Senders / test ─────────────────────────

    public async Task<List<string>> GetActiveSenderIdsAsync(Guid? userId = null)
    {
        var rules = await _db.BankSmsRules.Where(r => r.IsActive).ToListAsync();
        if (userId.HasValue)
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId.Value);
            var selection = BankCatalog.ParseSelection(user?.AccountNumber);
            if (selection.Count > 0)
            {
                var filtered = rules.Where(r => BankCatalog.IsSelected(r.BankCode, r.BankName, selection)).ToList();
                if (filtered.Count > 0) rules = filtered;
            }
        }
        var defaultOmaniSenders = new[]
        {
            "bank muscat", "BankMuscat", "BM-ALERT",
            "NBO", "National Bank of Oman",
            "Ahli Bank", "AhliBank",
            "Bank Dhofar", "BankDhofar",
            "OAB", "Oman Arab Bank", "OmanArabBank",
            "SoharInt", "Sohar International",
            "Bank Nizwa", "BankNizwa",
            "Alizz", "Alizz Islamic", "Meethaq",
            "AmwalPay", "Amwal",
            "OMPay",
            "Thawani", "ThawaniPay",
            "Walitii", "Waliti",
            "Paymob"
        };
        return rules.Select(r => r.SenderIds)
            .SelectMany(SplitSenders)
            .Concat(defaultOmaniSenders)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s)
            .ToList();
    }

    public SmsRuleTestResultDto Test(SmsRuleTestRequestDto request) =>
        SmsParsingEngine.Run(request.Rule, SmsParsingEngine.Normalize(request.SampleMessage), DateTimeOffset.UtcNow);

    // ───────────────────────── Rule admin ─────────────────────────

    public async Task<List<BankSmsRuleDto>> ListRulesAsync() =>
        (await _db.BankSmsRules.OrderBy(r => r.BankName).ToListAsync()).Select(ToDto).ToList();

    public async Task<BankSmsRuleDto> SaveRuleAsync(Guid? id, BankSmsRuleDto dto, string? changedBy)
    {
        if (string.IsNullOrWhiteSpace(dto.BankName)) throw new ArgumentException("Bank name is required.");
        if (SplitSenders(dto.SenderIds).Count == 0) throw new ArgumentException("At least one sender ID is required.");

        // Every pattern grouped under this bank (falls back to the single legacy pattern).
        var patterns = SmsParsingEngine.EffectivePatterns(dto).Select(p => new SmsPatternDto
        {
            Name = (p.Name ?? string.Empty).Trim(),
            SampleMessage = p.SampleMessage ?? string.Empty,
            Pattern = p.Pattern ?? string.Empty,
            FieldMappings = (p.FieldMappings ?? new())
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value.Trim()),
            DefaultType = (p.DefaultType ?? string.Empty).Trim().ToUpperInvariant()
        }).ToList();

        for (var i = 0; i < patterns.Count; i++)
        {
            var p = patterns[i];
            var label = string.IsNullOrWhiteSpace(p.Name) ? $"Pattern {i + 1}" : $"Pattern \"{p.Name}\"";
            if (!SmsParsingEngine.TryCompile(p.Pattern, out var regex, out var err)) throw new ArgumentException($"{label}: {err}");
            var names = regex!.GetGroupNames();
            foreach (var kv in p.FieldMappings)
            {
                if (!SmsParsingEngine.Fields.Contains(kv.Key.ToLowerInvariant())) throw new ArgumentException($"{label}: unknown field '{kv.Key}'.");
                if (!names.Contains(kv.Value)) throw new ArgumentException($"{label}: field '{kv.Key}' maps to group '{kv.Value}' which is not in the pattern.");
            }
            if (!p.FieldMappings.TryGetValue("amount", out var amountGroup) || string.IsNullOrWhiteSpace(amountGroup))
                throw new ArgumentException($"{label}: an 'amount' field mapping is required.");
            if (p.DefaultType is not ("" or "DEBIT" or "CREDIT"))
                throw new ArgumentException($"{label}: type must be DEBIT, CREDIT or empty.");
        }

        var primary = patterns[0];
        var patternsJson = JsonSerializer.Serialize(patterns, Json);
        var primaryMappingsJson = JsonSerializer.Serialize(primary.FieldMappings, Json);

        BankSmsRule? rule = id.HasValue ? await _db.BankSmsRules.FirstOrDefaultAsync(r => r.Id == id.Value) : null;
        if (id.HasValue && rule == null) throw new KeyNotFoundException("Rule not found.");

        var isNew = rule == null;
        rule ??= new BankSmsRule();

        var changed = isNew || rule.Pattern != primary.Pattern ||
                      rule.FieldMappings != primaryMappingsJson ||
                      (rule.Patterns ?? string.Empty) != patternsJson ||
                      rule.DebitKeywords != dto.DebitKeywords || rule.CreditKeywords != dto.CreditKeywords ||
                      rule.DefaultType != dto.DefaultType || rule.DateFormats != dto.DateFormats ||
                      rule.SenderIds != dto.SenderIds || rule.DefaultCurrency != dto.DefaultCurrency;

        var canonicalBank = BankCatalog.Canonical(dto.BankCode, dto.BankName);
        rule.BankName = canonicalBank.Name;
        rule.BankCode = canonicalBank.Code;
        rule.SenderIds = string.Join(",", SplitSenders(dto.SenderIds));
        rule.Pattern = primary.Pattern;
        rule.FieldMappings = primaryMappingsJson;
        rule.SampleMessage = primary.SampleMessage;
        rule.Patterns = patternsJson;
        rule.DebitKeywords = dto.DebitKeywords ?? string.Empty;
        rule.CreditKeywords = dto.CreditKeywords ?? string.Empty;
        rule.DefaultType = (dto.DefaultType ?? string.Empty).Trim().ToUpperInvariant();
        rule.DefaultCurrency = string.IsNullOrWhiteSpace(dto.DefaultCurrency) ? "OMR" : dto.DefaultCurrency.Trim().ToUpperInvariant();
        rule.DateFormats = dto.DateFormats ?? string.Empty;
        rule.IsActive = dto.IsActive;
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        rule.UpdatedBy = changedBy;

        if (isNew) { rule.Version = 1; rule.CreatedAt = DateTimeOffset.UtcNow; _db.BankSmsRules.Add(rule); }
        else if (changed) rule.Version += 1;

        if (changed) _db.BankSmsRuleVersions.Add(Snapshot(rule, changedBy));
        await _db.SaveChangesAsync();
        return ToDto(rule);
    }

    public async Task<bool> SetActiveAsync(Guid id, bool active, string? changedBy)
    {
        var rule = await _db.BankSmsRules.FirstOrDefaultAsync(r => r.Id == id);
        if (rule == null) return false;
        rule.IsActive = active;
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        rule.UpdatedBy = changedBy;
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeleteRuleAsync(Guid id)
    {
        var rule = await _db.BankSmsRules.FirstOrDefaultAsync(r => r.Id == id);
        if (rule == null) return false;
        _db.BankSmsRules.Remove(rule);
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<List<SmsLogDto>> GetLogsAsync(int take)
    {
        take = Math.Clamp(take, 1, 500);
        var rows = await _db.SmsProcessingLogs.ToListAsync();
        var users = await _db.Users.Select(u => new { u.Id, u.Email }).ToDictionaryAsync(u => u.Id, u => u.Email);
        return rows.OrderByDescending(l => l.CreatedAt).Take(take).Select(l => new SmsLogDto
        {
            Id = l.Id,
            UserId = l.UserId,
            UserEmail = l.UserId.HasValue && users.TryGetValue(l.UserId.Value, out var email) ? email : null,
            Sender = l.Sender,
            RawMessage = l.RawMessage,
            Status = l.Status,
            Details = l.Details,
            ExtractedJson = l.ExtractedJson,
            RuleId = l.RuleId,
            RuleVersion = l.RuleVersion,
            TransactionId = l.TransactionId,
            CreatedAt = l.CreatedAt
        }).ToList();
    }

    public async Task<SmsReprocessResultDto> ReprocessLogsAsync(Guid? logId = null)
    {
        var result = new SmsReprocessResultDto();
        var query = _db.SmsProcessingLogs.AsQueryable();
        if (logId.HasValue)
        {
            query = query.Where(l => l.Id == logId.Value);
        }
        else
        {
            query = query.Where(l => l.Status != "Saved");
        }

        var logs = await query.OrderBy(l => l.ReceivedAt).ToListAsync();
        result.Total = logs.Count;

        var allRules = await _db.BankSmsRules.Where(r => r.IsActive).ToListAsync();

        foreach (var entry in logs)
        {
            try
            {
                var sender = (entry.Sender ?? string.Empty).Trim();
                var message = SmsParsingEngine.Normalize(entry.RawMessage);
                var received = entry.ReceivedAt;

                if (SmsSafetyAndFxHelper.IsNonTransactionMessage(message))
                {
                    entry.Status = "Ignored";
                    entry.Details = "Non-transaction message (OTP / promotional / maintenance).";
                    result.Skipped++;
                    continue;
                }

                var rules = allRules
                    .Where(r => SenderMatches(r.SenderIds, sender))
                    .OrderByDescending(r => r.UpdatedAt)
                    .ToList();

                if (rules.Count == 0)
                {
                    entry.Status = "NoRule";
                    entry.Details = $"No active rule for sender '{sender}'.";
                    result.Skipped++;
                    continue;
                }

                BankSmsRule? used = null;
                SmsRuleTestResultDto? parsed = null;
                foreach (var r in rules)
                {
                    var (res, _) = SmsParsingEngine.RunAny(ToDto(r), message, received);
                    if (res != null) { used = r; parsed = res; break; }
                }

                if (used == null || parsed?.Extracted == null)
                {
                    entry.Status = "NoMatch";
                    entry.Details = "Message did not match any active rule for this sender.";
                    result.NoMatch++;
                    continue;
                }

                var ex = parsed.Extracted;
                var invalid = SmsParsingEngine.Validate(ex);
                if (invalid != null)
                {
                    entry.Status = "ValidationFailed";
                    entry.Details = invalid;
                    result.Errors++;
                    continue;
                }

                entry.RuleId = used.Id;
                entry.RuleVersion = used.Version;
                entry.ExtractedJson = JsonSerializer.Serialize(ex, Json);
                entry.Reference = Truncate(ex.Reference, 128);

                // Duplicate check
                if (!string.IsNullOrEmpty(ex.Reference) &&
                    await _db.SmsProcessingLogs.AnyAsync(l => l.UserId == entry.UserId && l.RuleId == used.Id && l.Reference == ex.Reference && l.Status == "Saved" && l.Id != entry.Id))
                {
                    entry.Status = "Duplicate";
                    entry.Details = $"Reference {ex.Reference} already processed.";
                    result.Skipped++;
                    continue;
                }

                var canonicalBank = BankCatalog.Canonical(used.BankCode, used.BankName);
                string? reprocessFxNote = null;
                var normCurr = SmsSafetyAndFxHelper.NormalizeCurrency(ex.Currency);
                if (!string.Equals(normCurr, "OMR", StringComparison.OrdinalIgnoreCase))
                {
                    var origAmt = ex.Amount;
                    var (omrAmt, converted) = SmsSafetyAndFxHelper.ConvertToOmr(origAmt, normCurr);
                    if (converted && omrAmt > 0)
                    {
                        reprocessFxNote = $" ({normCurr} {origAmt.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})";
                        ex.Amount = omrAmt;
                        ex.Currency = "OMR";
                    }
                    else
                    {
                        ex.Currency = normCurr;
                    }
                }
                else
                {
                    ex.Currency = "OMR";
                }

                var (merchantId, narration) = await MatchMerchantAsync(ex, message, canonicalBank.Name);
                if (!string.IsNullOrEmpty(reprocessFxNote) &&
                    !narration.Contains(reprocessFxNote.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    narration = Truncate(narration + reprocessFxNote, 512) ?? narration;
                }

                var txId = await _notifications.ConfirmAndSaveNotificationAsync(new ConfirmNotificationRequestDto
                {
                    UserId = entry.UserId,
                    Transaction = new ParsedNotificationResultDto
                    {
                        BankName = BankCatalog.Canonical(used.BankCode, used.BankName).Name,
                        SourceType = "SMS",
                        Amount = ex.Amount,
                        Currency = ex.Currency,
                        Direction = ex.Type,
                        Narration = narration,
                        TransactionDate = ex.Date ?? received,
                        BalanceAfter = ex.Balance,
                        MatchedMerchantId = merchantId
                    }
                });

                var tx = await _db.PfmTransactions.FirstOrDefaultAsync(t => t.Id == txId);
                if (tx != null)
                {
                    var bank = BankCatalog.Canonical(used.BankCode, used.BankName);
                    tx.BankName = bank.Name;
                    tx.BankCode = bank.Code;
                    await _db.SaveChangesAsync();
                }

                entry.TransactionId = txId;
                entry.Status = "Saved";
                entry.Details = "Transaction saved (reprocessed).";
                result.Saved++;
                result.Details.Add($"Log {entry.Id}: Saved as transaction {txId} ({ex.Amount} {ex.Currency} at {narration}).");
            }
            catch (Exception e)
            {
                entry.Status = "Error";
                entry.Details = "Reprocess error: " + e.Message;
                result.Errors++;
                result.Details.Add($"Log {entry.Id} error: {e.Message}");
            }
        }

        await _db.SaveChangesAsync();
        return result;
    }

    // ───────────────────────── helpers ─────────────────────────

    private static BankSmsRuleVersion Snapshot(BankSmsRule r, string? by) => new()
    {
        RuleId = r.Id, Version = r.Version, ChangedBy = by,
        Snapshot = JsonSerializer.Serialize(ToDto(r), Json)
    };

    private static BankSmsRuleDto ToDto(BankSmsRule r)
    {
        Dictionary<string, string> map;
        try { map = JsonSerializer.Deserialize<Dictionary<string, string>>(r.FieldMappings, Json) ?? new(); }
        catch { map = new(); }

        List<SmsPatternDto> patterns;
        try { patterns = string.IsNullOrWhiteSpace(r.Patterns) ? new() : (JsonSerializer.Deserialize<List<SmsPatternDto>>(r.Patterns, Json) ?? new()); }
        catch { patterns = new(); }
        if (patterns.Count == 0)
            patterns.Add(new SmsPatternDto { Name = string.Empty, SampleMessage = r.SampleMessage, Pattern = r.Pattern, FieldMappings = map, DefaultType = string.Empty });

        return new BankSmsRuleDto
        {
            Id = r.Id, BankName = r.BankName, BankCode = r.BankCode, SenderIds = r.SenderIds, Pattern = r.Pattern,
            FieldMappings = map, DebitKeywords = r.DebitKeywords, CreditKeywords = r.CreditKeywords,
            DefaultType = r.DefaultType, DefaultCurrency = r.DefaultCurrency, DateFormats = r.DateFormats,
            SampleMessage = r.SampleMessage, Patterns = patterns, IsActive = r.IsActive, Version = r.Version,
            UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy
        };
    }

    private static List<string> SplitSenders(string csv) =>
        (csv ?? string.Empty).Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static bool SenderMatches(string csv, string sender) =>
        SplitSenders(csv).Any(s => string.Equals(s, sender, StringComparison.OrdinalIgnoreCase));

    private static bool RuleMatchesBanks(BankSmsRule rule, List<string> banks)
    {
        if (banks == null || banks.Count == 0) return false;
        var rName = (rule.BankName ?? string.Empty).Trim();
        var rCode = (rule.BankCode ?? string.Empty).Trim();
        foreach (var b in banks)
        {
            var token = b.Trim();
            if (token.Length == 0) continue;
            var tokenCode = token.ToUpperInvariant().Replace(' ', '_');
            if (string.Equals(rName, token, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rCode, token, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rCode, tokenCode, StringComparison.OrdinalIgnoreCase) ||
                (rName.Length > 0 && token.Contains(rName, StringComparison.OrdinalIgnoreCase)) ||
                (rName.Length > 0 && rName.Contains(token, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static string Hash(Guid userId, string sender, string message)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{sender.Trim().ToLowerInvariant()}|{message}"));
        return Convert.ToHexString(bytes);
    }

    private static string? Truncate(string? s, int max) => s == null ? null : (s.Length <= max ? s : s[..max]);
}
