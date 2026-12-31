using BloodWatch.Copilot.Options;
using Microsoft.Extensions.Options;

namespace BloodWatch.Api.Options;

public sealed class CopilotOptionsValidator(
    IOptions<OllamaOptions> ollamaOptions,
    IOptions<GatewayOptions> gatewayOptions) : IValidateOptions<CopilotOptions>
{
    private readonly IOptions<OllamaOptions> _ollamaOptions = ollamaOptions;
    private readonly IOptions<GatewayOptions> _gatewayOptions = gatewayOptions;

    public ValidateOptionsResult Validate(string? name, CopilotOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.AdminApiKey))
        {
            errors.Add("BloodWatch:Copilot:AdminApiKey is required when Copilot is enabled.");
        }
        else if (options.AdminApiKey.Trim().Length < 16)
        {
            errors.Add("BloodWatch:Copilot:AdminApiKey must be at least 16 characters long.");
        }

        if (string.IsNullOrWhiteSpace(options.DefaultSource))
        {
            errors.Add("BloodWatch:Copilot:DefaultSource is required when Copilot is enabled.");
        }

        if (options.UsesGateway)
        {
            var gateway = _gatewayOptions.Value;
            if (string.IsNullOrWhiteSpace(gateway.BaseUrl))
            {
                errors.Add("AiGateway:BaseUrl is required when the Copilot provider is Gateway.");
            }

            if (string.IsNullOrWhiteSpace(gateway.Model))
            {
                errors.Add("AiGateway:Model is required when the Copilot provider is Gateway.");
            }

            if (string.IsNullOrWhiteSpace(gateway.ApiKey) && string.IsNullOrWhiteSpace(gateway.ApiKeyFile))
            {
                errors.Add("AiGateway:ApiKey or AiGateway:ApiKeyFile is required when the Copilot provider is Gateway.");
            }
        }
        else if (!string.Equals(options.Provider?.Trim(), CopilotOptions.OllamaProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("BloodWatch:Copilot:Provider must be Ollama or Gateway.");
        }
        else
        {
            var ollama = _ollamaOptions.Value;
            if (string.IsNullOrWhiteSpace(ollama.BaseUrl))
            {
                errors.Add("Ollama:BaseUrl is required when Copilot is enabled.");
            }

            if (string.IsNullOrWhiteSpace(ollama.Model))
            {
                errors.Add("Ollama:Model is required when Copilot is enabled.");
            }
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}
