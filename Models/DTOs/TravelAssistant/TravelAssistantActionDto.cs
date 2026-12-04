namespace PickNBook.Api.Models.DTOs.TravelAssistant;

public class TravelAssistantActionDto
{
    public string Type { get; set; } = "navigate";
    public string Label { get; set; } = string.Empty;
    public string Route { get; set; } = "/";
    public string? Vertical { get; set; }
    public string? ResultRef { get; set; }
    public string? PromptText { get; set; }
    public object? Payload { get; set; }
}
