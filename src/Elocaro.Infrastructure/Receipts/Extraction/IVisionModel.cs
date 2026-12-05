using System.Text.Json;
using System.Text.Json.Nodes;
using Elocaro.Application.Receipts;

namespace Elocaro.Infrastructure.Receipts.Extraction;

/// <summary>A configured provider that answers a question about documents in a given JSON shape (receipts, meter photos).</summary>
internal interface IVisionModel
{
    ExtractorInfo Info { get; }

    /// <exception cref="ExtractionException">Not ready, unsupported document or the provider failed; the message is phrased for users.</exception>
    Task<VisionAnswer> AskAsync(IReadOnlyList<ExtractionDocument> documents, VisionTask task, CancellationToken cancellationToken = default);
}

/// <param name="ToolName">Name of the tool the model has to call with the answer.</param>
internal sealed record VisionTask(string SystemPrompt, string UserPrompt, string ToolName, string ToolDescription, JsonObject Schema);

/// <param name="Structured">The answer as given through the tool; otherwise the model only answered with <paramref name="Text"/>.</param>
internal sealed record VisionAnswer(JsonElement? Structured, string? Text, ExtractionUsage Usage);
