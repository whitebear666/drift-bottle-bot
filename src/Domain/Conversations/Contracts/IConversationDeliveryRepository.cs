namespace Application.Conversations.Contracts;

public sealed record ConversationDelivery(long Id, Guid MessageId, Guid ThreadId, string BottleNo, long RecipientUserId, string Content);

public interface IConversationDeliveryRepository
{
    Task<IReadOnlyList<ConversationDelivery>> GetDueConversationDeliveriesAsync(DateTimeOffset nowUtc, int take, CancellationToken ct);
    Task<bool> TryClaimConversationDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task<bool> CanDeliverConversationAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task CompleteConversationDeliveryAsync(long id, DateTimeOffset sentAtUtc, CancellationToken ct);
    Task RetryConversationDeliveryAsync(long id, DateTimeOffset nowUtc, CancellationToken ct);
    Task FailConversationDeliveryAsync(long id, CancellationToken ct);
}
