using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PickNBook.Api.Models.Entities.TravelAssistant;

[Table("travel_assistant_analytics_events")]
public class TravelAssistantAnalyticsEvent
{
    [Key]
    public long Id { get; set; }

    [Required]
    [MaxLength(64)]
    public string EventType { get; set; } = string.Empty;

    [MaxLength(32)]
    public string? Vertical { get; set; }

    [MaxLength(64)]
    public string? ConversationId { get; set; }

    [MaxLength(16)]
    public string? Language { get; set; }

    public int? GeminiLatencyMs { get; set; }
    public int? SupplierLatencyMs { get; set; }
    public int? SessionDurationSeconds { get; set; }

    public bool Success { get; set; } = true;

    [MaxLength(64)]
    public string? ErrorCode { get; set; }

    [Column(TypeName = "text")]
    public string? MetadataJson { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
