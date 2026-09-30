namespace Switchboard;

public sealed record SessionBinding(string Id, string Harness, string Project, string Workspace,
    string TokenHash, long ExpiresAt);
public sealed record SendRequest(string Recipient, string DedupeKey, string Body,
    string? ParentMessageId = null, int TtlSeconds = 3600,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? ExpiresAt = null);
public sealed record SendReceipt(string MessageId, string ConversationId, bool Duplicate);
public sealed record InboxMessage(string MessageId, string Sender, string Recipient,
    string OriginalRecipient, string Body, string ConversationId, string? ParentMessageId,
    int Hop, long CreatedAt, long ExpiresAt, string LeaseReceipt, int Attempt);
public sealed record MessageStatus(string MessageId, string State, int DeliveryAttempts, bool Processed);
public sealed record QueueLimits(int InboxCapacity = 128, int GlobalCapacity = 4096,
    int MaxBodyBytes = 16384, int MaxHops = 8, int ConversationBudget = 64,
    int MaxProcessingAttempts = 8, int LeaseSeconds = 60, int MaxSendsPerMinute = 60, int MaxStoredMessages = 100000);
public sealed class SwitchboardException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
