namespace BloodWatch.Copilot.Options;

public sealed class GatewayOptions
{
    public const string SectionName = "AiGateway";

    public string BaseUrl { get; set; } = "http://localhost:21568";

    /// <summary>Unix socket that reaches the gateway. When set, the host of BaseUrl is not used to connect.</summary>
    public string? SocketPath { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>File that holds the API key. Read on every request, so the key can be replaced without a restart.</summary>
    public string? ApiKeyFile { get; set; }

    public string Model { get; set; } = "chat-default";

    public int TimeoutSeconds { get; set; } = 90;

    /// <summary>The longest Retry-After that is waited for before one more attempt. A longer one fails at once.</summary>
    public int MaxRetryAfterSeconds { get; set; } = 15;
}
