using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThemarIP.Application.Common.Interfaces;
using ThemarIP.Infrastructure.Persistence;

namespace ThemarIP.Infrastructure.Services.Notifications;

/// <summary>
/// Lightweight SMS transaction notification service backed by SQLite (UserNotifications & UserDeviceTokens)
/// and Firebase Cloud Messaging (FCM) HTTP v1 API for external push delivery.
/// </summary>
public class TransactionNotificationService : ITransactionNotificationService
{
    private readonly ApplicationDbContext _db;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TransactionNotificationService> _log;

    private static readonly SemaphoreSlim SchemaLock = new(1, 1);
    private static volatile bool _schemaReady;

    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private static string? _cachedAccessToken;
    private static DateTimeOffset _cachedAccessTokenExpiry = DateTimeOffset.MinValue;
    private static string? _cachedProjectId;

    public TransactionNotificationService(
        ApplicationDbContext db,
        IHttpClientFactory httpClientFactory,
        ILogger<TransactionNotificationService> log)
    {
        _db = db;
        _httpClientFactory = httpClientFactory;
        _log = log;
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaReady) return;
        await SchemaLock.WaitAsync(ct);
        try
        {
            if (_schemaReady) return;
            await _db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS UserNotifications (
                    Id TEXT PRIMARY KEY,
                    UserId TEXT NOT NULL,
                    TransactionId TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    Message TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    IsRead INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(UserId, TransactionId)
                );
                CREATE INDEX IF NOT EXISTS IX_UserNotifications_User_Created
                    ON UserNotifications (UserId, CreatedAt DESC);
                CREATE TABLE IF NOT EXISTS UserDeviceTokens (
                    Token TEXT PRIMARY KEY,
                    UserId TEXT NOT NULL,
                    Platform TEXT NOT NULL,
                    NotificationsEnabled INTEGER NOT NULL DEFAULT 1,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_UserDeviceTokens_User
                    ON UserDeviceTokens (UserId);
                CREATE TABLE IF NOT EXISTS UserNotificationPreferences (
                    UserId TEXT PRIMARY KEY,
                    NotificationsEnabled INTEGER NOT NULL DEFAULT 1,
                    UpdatedAt TEXT NOT NULL
                );", ct);
            _schemaReady = true;
        }
        finally
        {
            SchemaLock.Release();
        }
    }

    public async Task<TransactionNotificationDto?> NotifyNewSmsTransactionAsync(
        Guid userId,
        Guid transactionId,
        decimal amount,
        string currency,
        string direction,
        string? merchantOrNarration,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty || transactionId == Guid.Empty || amount <= 0)
            return null;

        await EnsureSchemaAsync(ct);

        var curr = string.IsNullOrWhiteSpace(currency) ? "OMR" : currency.Trim().ToUpperInvariant();
        var isCredit = string.Equals(direction, "CREDIT", StringComparison.OrdinalIgnoreCase);
        var cleanMerchant = CleanMerchantLabel(merchantOrNarration);

        const string title = "New Transaction Detected";
        var formattedAmount = amount.ToString("F3", CultureInfo.InvariantCulture);
        var message = isCredit
            ? (string.IsNullOrEmpty(cleanMerchant)
                ? $"{curr} {formattedAmount} credited to your account."
                : $"{curr} {formattedAmount} received from {cleanMerchant}.")
            : (string.IsNullOrEmpty(cleanMerchant)
                ? $"{curr} {formattedAmount} spent."
                : $"{curr} {formattedAmount} spent at {cleanMerchant}.");

        var notificationId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;

        // Deduplicated insert: UNIQUE(UserId, TransactionId) prevents duplicate notifications for the same transaction.
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR IGNORE INTO UserNotifications
                    (Id, UserId, TransactionId, Title, Message, CreatedAt, IsRead)
                VALUES
                    (@id, @userId, @txId, @title, @msg, @createdAt, 0);";
            AddParam(cmd, "@id", notificationId.ToString());
            AddParam(cmd, "@userId", userId.ToString());
            AddParam(cmd, "@txId", transactionId.ToString());
            AddParam(cmd, "@title", title);
            AddParam(cmd, "@msg", message);
            AddParam(cmd, "@createdAt", createdAt.ToString("O"));

            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            if (inserted == 0)
            {
                return null; // Already notified for this transaction.
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        var dto = new TransactionNotificationDto(notificationId, userId, transactionId, title, message, createdAt, false);

        // External push delivery via Firebase Cloud Messaging (only when user has enabled notifications
        // and FIREBASE_SERVICE_ACCOUNT_JSON is configured on the server).
        if (await AreNotificationsEnabledAsync(userId, ct))
        {
            await SendFcmToUserDevicesAsync(userId, dto, ct);
        }

        return dto;
    }

    public async Task<List<TransactionNotificationDto>> GetForUserAsync(Guid userId, int take = 50, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var list = new List<TransactionNotificationDto>();
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT Id, UserId, TransactionId, Title, Message, CreatedAt, IsRead
                FROM UserNotifications
                WHERE UserId = @userId
                ORDER BY CreatedAt DESC
                LIMIT @take;";
            AddParam(cmd, "@userId", userId.ToString());
            AddParam(cmd, "@take", Math.Clamp(take, 1, 200));

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!Guid.TryParse(reader.GetString(0), out var id)) continue;
                if (!Guid.TryParse(reader.GetString(1), out var uid)) continue;
                if (!Guid.TryParse(reader.GetString(2), out var txId)) continue;
                var title = reader.GetString(3);
                var message = reader.GetString(4);
                var created = DateTimeOffset.TryParse(reader.GetString(5), out var dt) ? dt : DateTimeOffset.UtcNow;
                var isRead = reader.GetInt32(6) != 0;
                list.Add(new TransactionNotificationDto(id, uid, txId, title, message, created, isRead));
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        return list;
    }

    public async Task<bool> MarkAsReadAsync(Guid userId, Guid notificationId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE UserNotifications SET IsRead = 1 WHERE Id = @id AND UserId = @userId;";
            AddParam(cmd, "@id", notificationId.ToString());
            AddParam(cmd, "@userId", userId.ToString());
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task MarkAllAsReadAsync(Guid userId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE UserNotifications SET IsRead = 1 WHERE UserId = @userId AND IsRead = 0;";
            AddParam(cmd, "@userId", userId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task UpsertDeviceTokenAsync(Guid userId, string token, string platform, bool notificationsEnabled = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO UserDeviceTokens (Token, UserId, Platform, NotificationsEnabled, UpdatedAt)
                VALUES (@token, @userId, @platform, @enabled, @now)
                ON CONFLICT(Token) DO UPDATE SET
                    UserId = excluded.UserId,
                    Platform = excluded.Platform,
                    NotificationsEnabled = excluded.NotificationsEnabled,
                    UpdatedAt = excluded.UpdatedAt;";
            AddParam(cmd, "@token", token.Trim());
            AddParam(cmd, "@userId", userId.ToString());
            AddParam(cmd, "@platform", string.IsNullOrWhiteSpace(platform) ? "unknown" : platform.Trim().ToLowerInvariant());
            AddParam(cmd, "@enabled", notificationsEnabled ? 1 : 0);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task RemoveDeviceTokenAsync(Guid userId, string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM UserDeviceTokens WHERE Token = @token AND UserId = @userId;";
            AddParam(cmd, "@token", token.Trim());
            AddParam(cmd, "@userId", userId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task SetNotificationsEnabledAsync(Guid userId, bool enabled, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO UserNotificationPreferences (UserId, NotificationsEnabled, UpdatedAt)
                VALUES (@userId, @enabled, @now)
                ON CONFLICT(UserId) DO UPDATE SET
                    NotificationsEnabled = excluded.NotificationsEnabled,
                    UpdatedAt = excluded.UpdatedAt;
                UPDATE UserDeviceTokens SET NotificationsEnabled = @enabled, UpdatedAt = @now WHERE UserId = @userId;";
            AddParam(cmd, "@userId", userId.ToString());
            AddParam(cmd, "@enabled", enabled ? 1 : 0);
            AddParam(cmd, "@now", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task<bool> AreNotificationsEnabledAsync(Guid userId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT NotificationsEnabled FROM UserNotificationPreferences WHERE UserId = @userId;";
            AddParam(cmd, "@userId", userId.ToString());
            var val = await cmd.ExecuteScalarAsync(ct);
            return val == null || val == DBNull.Value || Convert.ToInt32(val) != 0;
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    private async Task SendFcmToUserDevicesAsync(Guid userId, TransactionNotificationDto notification, CancellationToken ct)
    {
        var serviceAccountJson = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON");
        if (string.IsNullOrWhiteSpace(serviceAccountJson))
            return; // FCM not configured yet; in-app history & native local notification still work.

        var tokens = new List<string>();
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Token FROM UserDeviceTokens WHERE UserId = @userId AND NotificationsEnabled = 1;";
            AddParam(cmd, "@userId", userId.ToString());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var t = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(t)) tokens.Add(t);
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        if (tokens.Count == 0) return;

        try
        {
            var (accessToken, projectId) = await GetFirebaseAccessTokenAsync(serviceAccountJson, ct);
            if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(projectId)) return;

            var client = _httpClientFactory.CreateClient();
            var url = $"https://fcm.googleapis.com/v1/projects/{projectId}/messages:send";

            foreach (var token in tokens)
            {
                var payload = new
                {
                    message = new
                    {
                        token,
                        notification = new
                        {
                            title = notification.Title,
                            body = notification.Message
                        },
                        data = new Dictionary<string, string>
                        {
                            ["transactionId"] = notification.TransactionId.ToString(),
                            ["notificationId"] = notification.Id.ToString(),
                            ["type"] = "sms_transaction"
                        },
                        android = new
                        {
                            priority = "HIGH",
                            notification = new
                            {
                                channel_id = "themarip_transactions",
                                tag = notification.TransactionId.ToString()
                            }
                        },
                        apns = new
                        {
                            headers = new Dictionary<string, string>
                            {
                                ["apns-collapse-id"] = notification.TransactionId.ToString()
                            },
                            payload = new
                            {
                                aps = new
                                {
                                    sound = "default"
                                }
                            }
                        }
                    }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var res = await client.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode)
                {
                    var body = await res.Content.ReadAsStringAsync(ct);
                    _log.LogWarning("FCM send failed ({Status}) for token suffix {Suffix}: {Body}",
                        (int)res.StatusCode, token.Length > 6 ? token[^6..] : token, body);
                    if (body.Contains("UNREGISTERED", StringComparison.OrdinalIgnoreCase))
                    {
                        await RemoveDeviceTokenAsync(userId, token, ct);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "FCM push delivery failed for transaction {TxId}", notification.TransactionId);
        }
    }

    private async Task<(string? AccessToken, string? ProjectId)> GetFirebaseAccessTokenAsync(string serviceAccountJson, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_cachedAccessToken) && _cachedAccessTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(5))
            return (_cachedAccessToken, _cachedProjectId);

        await TokenLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(_cachedAccessToken) && _cachedAccessTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(5))
                return (_cachedAccessToken, _cachedProjectId);

            using var doc = JsonDocument.Parse(serviceAccountJson);
            var root = doc.RootElement;
            var projectId = root.GetProperty("project_id").GetString();
            var clientEmail = root.GetProperty("client_email").GetString();
            var privateKeyPem = root.GetProperty("private_key").GetString();
            var tokenUri = root.TryGetProperty("token_uri", out var tu) ? tu.GetString() : "https://oauth2.googleapis.com/token";

            if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(clientEmail) || string.IsNullOrEmpty(privateKeyPem))
                return (null, null);

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var headerJson = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT" });
            var claimsJson = JsonSerializer.Serialize(new
            {
                iss = clientEmail,
                scope = "https://www.googleapis.com/auth/firebase.messaging",
                aud = tokenUri,
                iat = now,
                exp = now + 3600
            });

            var signingInput = $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(claimsJson))}";
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem.AsSpan());
            var signature = rsa.SignData(Encoding.UTF8.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var assertion = $"{signingInput}.{Base64UrlEncode(signature)}";

            var client = _httpClientFactory.CreateClient();
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            });
            using var resp = await client.PostAsync(tokenUri, form, ct);
            if (!resp.IsSuccessStatusCode) return (null, null);

            using var tokenDoc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            _cachedAccessToken = tokenDoc.RootElement.GetProperty("access_token").GetString();
            var expiresIn = tokenDoc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
            _cachedAccessTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            _cachedProjectId = projectId;
            return (_cachedAccessToken, _cachedProjectId);
        }
        finally
        {
            TokenLock.Release();
        }
    }

    private static string CleanMerchantLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim();
        if (clean.Length > 60) clean = clean[..57].TrimEnd() + "...";
        return clean;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void AddParam(IDbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
