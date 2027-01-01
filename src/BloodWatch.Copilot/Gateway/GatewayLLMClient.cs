using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using BloodWatch.Copilot.Models;
using BloodWatch.Copilot.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BloodWatch.Copilot.Gateway;

/// <summary>
/// Calls the AI Gateway, which speaks the OpenAI chat completions contract and serves one request at a time.
/// </summary>
public sealed class GatewayLLMClient(
    HttpClient httpClient,
    IOptionsMonitor<GatewayOptions> optionsMonitor,
    ILogger<GatewayLLMClient> logger) : ILLMClient
{
    // The gateway refuses a longer message, and an answer of more than 512 tokens.
    public const int MaxMessageCharacters = 8000;
    public const int MaxAnswerTokens = 512;

    private readonly HttpClient _httpClient = httpClient;
    private readonly IOptionsMonitor<GatewayOptions> _optionsMonitor = optionsMonitor;
    private readonly ILogger<GatewayLLMClient> _logger = logger;

    /// <summary>The handler that connects through the Unix socket when one is configured.</summary>
    public static HttpMessageHandler CreateHandler(GatewayOptions options)
    {
        var handler = new SocketsHttpHandler();
        var socketPath = Normalize(options.SocketPath);
        if (socketPath is not null)
        {
            handler.ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        return handler;
    }

    public async Task<LLMGenerateResult> GenerateAsync(
        string prompt,
        LLMGenerateOptions options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Prompt is required.", nameof(prompt));
        }

        var config = _optionsMonitor.CurrentValue;
        var baseUrl = Normalize(config.BaseUrl);
        var model = Normalize(config.Model);
        var apiKey = ResolveApiKey(config);
        if (baseUrl is null || model is null || apiKey is null)
        {
            throw new LLMClientException(
                "AI Gateway configuration is incomplete. BaseUrl, Model and an API key are required.",
                isTransient: false);
        }

        var systemPrompt = Normalize(options.SystemPrompt);
        if (prompt.Length > MaxMessageCharacters || systemPrompt?.Length > MaxMessageCharacters)
        {
            throw new LLMClientException(
                $"Prompt exceeds the AI Gateway limit of {MaxMessageCharacters} characters per message.",
                isTransient: false);
        }

        var messages = new List<object>();
        if (systemPrompt is not null)
        {
            messages.Add(new { role = "system", content = systemPrompt });
        }

        messages.Add(new { role = "user", content = prompt });

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages,
            ["max_tokens"] = Math.Clamp(options.MaxTokens ?? 400, 1, MaxAnswerTokens),
        };

        if (options.Temperature is { } temperature)
        {
            body["temperature"] = Math.Clamp(temperature, 0, 2);
        }

        if (options.JsonSchema is not null)
        {
            body["response_format"] = new
            {
                type = "json_schema",
                json_schema = new { name = "answer", schema = options.JsonSchema },
            };
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 1, 300));
        var maxRetryAfter = TimeSpan.FromSeconds(Math.Clamp(config.MaxRetryAfterSeconds, 0, 120));
        var uri = new Uri(new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute), "v1/chat/completions");

        // A busy gateway says when to come back. That is waited for once, and only when the wait is short:
        // more attempts would add to the queue that made it busy.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);

                using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);

                    if (attempt == 0 && retryAfter is { } wait && wait > TimeSpan.Zero && wait <= maxRetryAfter)
                    {
                        _logger.LogWarning("AI Gateway is busy. Retrying once after {RetryAfterSeconds} s.", wait.TotalSeconds);
                        await Task.Delay(wait, cancellationToken);
                        continue;
                    }

                    throw new LLMClientException(
                        $"AI Gateway is busy (429){(retryAfter is { } after ? $", retry after {after.TotalSeconds:0} s" : string.Empty)}.",
                        isTransient: true);
                }

                if (!response.IsSuccessStatusCode)
                {
                    // The body of an error is not kept: it may repeat parts of the prompt.
                    throw new LLMClientException(
                        $"AI Gateway returned {(int)response.StatusCode} ({response.ReasonPhrase ?? "no reason"}).",
                        isTransient: (int)response.StatusCode >= 500);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
                var root = document.RootElement;

                var text = root.TryGetProperty("choices", out var choices)
                           && choices.ValueKind == JsonValueKind.Array
                           && choices.GetArrayLength() > 0
                           && choices[0].TryGetProperty("message", out var message)
                           && message.TryGetProperty("content", out var content)
                           && content.ValueKind == JsonValueKind.String
                    ? content.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new LLMClientException("AI Gateway response did not include generated text.", isTransient: false);
                }

                var usage = root.TryGetProperty("usage", out var usageElement) ? usageElement : default;
                return new LLMGenerateResult(
                    Text: text.Trim(),
                    Model: root.TryGetProperty("model", out var modelElement) && modelElement.ValueKind == JsonValueKind.String
                        ? modelElement.GetString() ?? model
                        : model,
                    PromptTokens: TryGetInt32(usage, "prompt_tokens"),
                    CompletionTokens: TryGetInt32(usage, "completion_tokens"),
                    TotalTokens: TryGetInt32(usage, "total_tokens"));
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LLMClientException("AI Gateway request timed out.", isTransient: true, ex);
            }
            catch (HttpRequestException ex)
            {
                throw new LLMClientException("Unable to reach the AI Gateway.", isTransient: true, ex);
            }
            catch (JsonException ex)
            {
                throw new LLMClientException("AI Gateway response was not valid JSON.", isTransient: false, ex);
            }
        }
    }

    private static string? ResolveApiKey(GatewayOptions config)
    {
        var keyFile = Normalize(config.ApiKeyFile);
        if (keyFile is not null)
        {
            try
            {
                return Normalize(File.ReadAllText(keyFile));
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        return Normalize(config.ApiKey);
    }

    private static int? TryGetInt32(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty(propertyName, out var property)
               && property.ValueKind == JsonValueKind.Number
               && property.TryGetInt32(out var value)
            ? value
            : null;
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
