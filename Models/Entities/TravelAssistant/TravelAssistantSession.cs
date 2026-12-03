using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PickNBook.Api.Models.Entities.TravelAssistant;

[Table("travel_assistant_sessions")]
public class TravelAssistantSession
{
    [Key]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [Required]
    [MaxLength(128)]
    public string OwnerKey { get; set; } = string.Empty;

    public int? UserId { get; set; }

    [MaxLength(100)]
    public string? GuestSessionId { get; set; }

    [MaxLength(32)]
    public string ActiveVertical { get; set; } = "general";

    [MaxLength(120)]
    public string? Origin { get; set; }

    [MaxLength(120)]
    public string? Destination { get; set; }

    [MaxLength(20)]
    public string? TravelDate { get; set; }

    [MaxLength(20)]
    public string? ReturnDate { get; set; }

    public int Adults { get; set; } = 1;
    public int Children { get; set; } = 0;
    public int Infants { get; set; } = 0;
    public int Rooms { get; set; } = 1;

    [Column(TypeName = "decimal(12,2)")]
    public decimal? PreferredBudget { get; set; }

    [MaxLength(60)]
    public string? PreferredTravelType { get; set; }

    [MaxLength(16)]
    public string PreferredLanguage { get; set; } = "en";

    [MaxLength(100)]
    public string? SelectedResultRef { get; set; }

    [Column(TypeName = "longtext")]
    public string? TravelContextJson { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(60);
}
