using System.ComponentModel.DataAnnotations;

namespace SentinelKnowledgebase.Domain.Entities;

public class TelegramIngestedMessage
{
    [Key]
    public Guid Id { get; set; }

    // Diagnostic only: Telegram may reuse update ids after its sequence restarts.
    public long TelegramUpdateId { get; set; }

    public long TelegramChatId { get; set; }

    public long TelegramMessageId { get; set; }

    [Required]
    public Guid OwnerUserId { get; set; }

    [Required]
    public Guid CaptureId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ProcessingEnqueuedAt { get; set; }

    [MaxLength(100)]
    public string? ProcessingJobId { get; set; }
}
