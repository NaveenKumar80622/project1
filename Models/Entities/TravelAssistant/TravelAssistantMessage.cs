using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PickNBook.Api.Models.Entities.TravelAssistant;

[Table("travel_assistant_messages")]
public class TravelAssistantMessage
{
    [Key]
    public long Id { get; set; }

    [Required]
    [MaxLength(64)]
    public string ConversationId { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    public string Role { get; set; } = "user";

    [Required]
    [Column(TypeName = "longtext")]
    public string Content { get; set; } = string.Empty;

    [MaxLength(60)]
    public string? Intent { get; set; }

    [MaxLength(32)]
    public string? Vertical { get; set; }

    [MaxLength(16)]
    public string? Language { get; set; }

    [Column(TypeName = "longtext")]
    public string? ToolCallsJson { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public TravelAssistantConversation? Conversation { get; set; }
}
