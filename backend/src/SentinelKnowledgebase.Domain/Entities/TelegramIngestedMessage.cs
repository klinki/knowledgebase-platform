using System.ComponentModel.DataAnnotations;

namespace SentinelKnowledgebase.Domain.Entities;

public class TelegramIngestedMessage
{
    [Key]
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
