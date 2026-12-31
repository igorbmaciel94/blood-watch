using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BloodWatch.Api.Contracts;
using BloodWatch.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace BloodWatch.Api.Copilot;

/// <summary>
/// Keeps a briefing for as long as the evidence behind it stays the same. New data gives new evidence, which is
/// a new key, so nothing has to be invalidated by hand. A briefing being written is not started a second time.
/// </summary>
public sealed class CopilotBriefingCache(IMemoryCache memoryCache)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly IMemoryCache _memoryCache = memoryCache;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async Task<ServiceResult<CopilotBriefingResponse>> GetOrCreateAsync(
        string briefingType,
        string sourceKey,
        string evidence,
        Func<Task<ServiceResult<CopilotBriefingResponse>>> create,
        CancellationToken cancellationToken)
    {
        var scope = $"{briefingType}:{sourceKey}";
        var key = $"copilot-briefing:{scope}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)))}";

        if (_memoryCache.TryGetValue(key, out CopilotBriefingResponse? cached) && cached is not null)
        {
            return ServiceResult<CopilotBriefingResponse>.Success(cached);
        }

        var gate = _gates.GetOrAdd(scope, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(key, out cached) && cached is not null)
            {
                return ServiceResult<CopilotBriefingResponse>.Success(cached);
            }

            var result = await create();

            // The summary computed without a model is not kept, so the model is asked again once it is back.
            if (result.IsSuccess && result.Value!.Answer.Model != CopilotConstants.ComputedSummaryModel)
            {
                _memoryCache.Set(key, result.Value, Lifetime);
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }
}
