using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.GenAI.Types;
using PickNBook.Api.Models.DTOs.TravelAssistant;
using PickNBook.Api.Services.Interfaces.TravelAssistant;
using Type = Google.GenAI.Types.Type;

namespace PickNBook.Api.Services.Implementations.TravelAssistant.Tools.Discovery;

public class SearchTravelFaqTool : ITravelAssistantTool
{
    private readonly ITravelAssistantKnowledgeProvider _knowledge;

    public SearchTravelFaqTool(ITravelAssistantKnowledgeProvider knowledge)
    {
        _knowledge = knowledge;
    }

    public string Name => "search_travel_faq";
    public string Description => "Answer Pick&Book travel policy, cancellation/refund overview, ticket download, web check-in, and support FAQs using the authoritative knowledge base (read-only).";
    public bool IsReadOnly => true;

    public Schema ParametersSchema => new()
    {
        Type = Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["query"] = new() { Type = Type.String, Description = "Customer's FAQ or policy question." },
            ["vertical"] = new() { Type = Type.String, Description = "Optional vertical: bus, flight, hotel, or general." }
        },
        Required = new List<string> { "query" }
    };

    public Task<TravelAssistantToolExecutionResult> ExecuteAsync(
        JsonElement arguments,
        TravelAssistantSessionDto session,
        CancellationToken cancellationToken = default)
    {
        var query = TravelAssistantToolHelpers.GetString(arguments, "query");
        var vertical = TravelAssistantToolHelpers.GetString(arguments, "vertical");
        if (string.IsNullOrWhiteSpace(vertical)) vertical = session.ActiveVertical;

        var faqs = _knowledge.SearchFaqs(query, vertical, 3);
        var actions = new List<TravelAssistantActionDto>
        {
            new() { Type = "navigate", Label = "View Refund & Cancellation Policy", Route = "/legal/refund-cancellation-policy", Vertical = "general" },
            new() { Type = "support", Label = "Contact PickNBook Support", Route = "/contact-us", Vertical = "general" }
        };

        var qLower = (query ?? string.Empty).ToLowerInvariant();
        if (qLower.Contains("ticket") || qLower.Contains("print") || qLower.Contains("download"))
        {
            actions.Insert(0, new TravelAssistantActionDto { Type = "navigate", Label = "Print / Fetch Ticket", Route = "/print-ticket", Vertical = "general" });
        }
        else if (qLower.Contains("check-in") || qLower.Contains("checkin"))
        {
            actions.Insert(0, new TravelAssistantActionDto { Type = "navigate", Label = "Airline Web Check-In", Route = "/web-checkin", Vertical = "flight" });
        }

        return Task.FromResult(new TravelAssistantToolExecutionResult
        {
            Success = true,
            ToolName = Name,
            Vertical = string.IsNullOrWhiteSpace(vertical) ? "general" : vertical,
            ResultType = "faq",
            Data = faqs,
            Actions = actions,
            QuickReplies = new() { "Search buses", "Search flights", "Contact support" },
            SummaryForModel = string.Join(" | ", faqs.Select(f => $"{f.Topic}: {f.Details}")),
            StructuredPayloadForModel = faqs
        });
    }
}
