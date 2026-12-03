using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PickNBook.Api.Models.Entities.TravelAssistant;

[Table("travel_assistant_conversations")]
public class TravelAssistantConversation
{
    [Key]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    public string SessionId { get; set; } = string.Empty;

    [Required]
    [MaxLength(128)]
    public string OwnerKey { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? Title { get; set; }

    [MaxLength(60)]
    public string? LastIntent { get; set; }

    [MaxLength(32)]
    public string? LastVertical { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(60);

    public TravelAssistantSession? Session { get; set; }
    public ICollection<TravelAssistantMessage> Messages { get; set; } = new List<TravelAssistantMessage>();
}
