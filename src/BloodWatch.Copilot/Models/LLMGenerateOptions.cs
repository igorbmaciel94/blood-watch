namespace BloodWatch.Copilot.Models;

/// <param name="JsonSchema">The JSON schema the answer has to follow, for a client that can enforce one.</param>
public sealed record LLMGenerateOptions(
    string? SystemPrompt = null,
    double? Temperature = null,
    int? MaxTokens = null,
    object? JsonSchema = null);
