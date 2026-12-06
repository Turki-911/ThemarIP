using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ThemarIP.Application.Common.Interfaces;

public record TransactionNotificationDto(
    Guid Id,
    Guid UserId,
    Guid TransactionId,
    string Title,
    string Message,
    DateTimeOffset CreatedAt,
    bool IsRead
);

public interface ITransactionNotificationService
{
    /// <summary>
    /// Creates a deduplicated notification record for a newly saved SMS transaction and sends an FCM push
    /// if Firebase credentials and user device tokens are configured. Returns null if already notified.
    /// </summary>
    Task<TransactionNotificationDto?> NotifyNewSmsTransactionAsync(
        Guid userId,
        Guid transactionId,
        decimal amount,
        string currency,
        string direction,
        string? merchantOrNarration,
        CancellationToken cancellationToken = default);

    Task<List<TransactionNotificationDto>> GetForUserAsync(Guid userId, int take = 50, CancellationToken cancellationToken = default);
    Task<bool> MarkAsReadAsync(Guid userId, Guid notificationId, CancellationToken cancellationToken = default);
    Task MarkAllAsReadAsync(Guid userId, CancellationToken cancellationToken = default);
    Task UpsertDeviceTokenAsync(Guid userId, string token, string platform, bool notificationsEnabled = true, CancellationToken cancellationToken = default);
    Task RemoveDeviceTokenAsync(Guid userId, string token, CancellationToken cancellationToken = default);
    Task SetNotificationsEnabledAsync(Guid userId, bool enabled, CancellationToken cancellationToken = default);
    Task<bool> AreNotificationsEnabledAsync(Guid userId, CancellationToken cancellationToken = default);
}
