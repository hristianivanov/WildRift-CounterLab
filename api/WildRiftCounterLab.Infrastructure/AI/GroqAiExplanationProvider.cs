namespace WildRiftCounterLab.Infrastructure.AI;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using Common;
using Contracts;
using Services.Models;

public class GroqAiExplanationProvider : IAiExplanationProvider
{
    private static readonly HttpClient HttpClient = new()
    {
        BaseAddress = new Uri("https://api.groq.com/openai/v1/"),
        Timeout = TimeSpan.FromSeconds(40)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] DefaultModels =
    [
        "qwen/qwen3.6-27b",
        "openai/gpt-oss-20b",
        "meta-llama/llama-4-scout-17b-16e-instruct"
    ];

    private readonly IConfiguration _configuration;
    private readonly ILogger<GroqAiExplanationProvider> _logger;

    public GroqAiExplanationProvider(IConfiguration configuration, ILogger<GroqAiExplanationProvider> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<AiExplanationResponseDto> ExplainAsync(AiExplanationRequestDto request, CancellationToken cancellationToken = default)
    {
        var explanation = await CompleteAsync(BuildSinglePrompt(request), cancellationToken);

        return new AiExplanationResponseDto { Explanation = explanation };
    }

    public async Task<IReadOnlyDictionary<string, string>> ExplainBatchAsync(
        IReadOnlyCollection<AiExplanationRequestDto> requests,
        CancellationToken cancellationToken = default)
    {
        if (requests.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var responseText = await CompleteAsync(BuildBatchPrompt(requests), cancellationToken);

        return ParseBatchExplanations(responseText);
    }

    private async Task<string> CompleteAsync(
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var apiKey = _configuration["Groq:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Groq API key is not configured.");
        }

        var models = GetModels();
        var rateLimited = false;
        Exception? lastError = null;

        foreach (var model in models)
        {
            try
            {
                return await CompleteWithModelAsync(apiKey, model, prompt, cancellationToken);
            }
            catch (AiProviderRateLimitException ex)
            {
                rateLimited = true;
                lastError = ex;
                _logger.LogWarning("Groq model {Model} is rate limited, trying next model.", model);
            }
            catch (GroqModelUnavailableException ex)
            {
                lastError = ex;
                _logger.LogWarning("Groq model {Model} is unavailable ({Details}). Update Groq:Models.", model, ex.Message);
            }
        }

        if (rateLimited)
        {
            throw new AiProviderRateLimitException("All Groq models are rate limited.", lastError!);
        }

        throw new InvalidOperationException("No configured Groq model is available.", lastError);
    }

    private IReadOnlyList<string> GetModels()
    {
        var configured = _configuration["Groq:Models"] ?? _configuration["Groq:Model"];
        var models = (configured ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        foreach (var fallback in DefaultModels)
        {
            if (!models.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                models.Add(fallback);
            }
        }

        return models;
    }

    private static async Task<string> CompleteWithModelAsync(
        string apiKey,
        string model,
        string prompt,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = JsonContent.Create(new
        {
            model,
            temperature = 0.2,
            max_tokens = 3000,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = prompt
                }
            }
        });

        using var response = await HttpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new AiProviderRateLimitException(
                "Groq provider rate limit reached.",
                new HttpRequestException("Groq returned HTTP 429."));
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound
                || details.Contains("model_not_found", StringComparison.OrdinalIgnoreCase)
                || details.Contains("model_decommissioned", StringComparison.OrdinalIgnoreCase))
            {
                throw new GroqModelUnavailableException($"HTTP {(int)response.StatusCode}");
            }

            throw new InvalidOperationException(
                $"Groq request failed with HTTP {(int)response.StatusCode}: {details}");
        }

        var result = await response.Content.ReadFromJsonAsync<GroqChatResponse>(
            JsonOptions,
            cancellationToken);

        var content = result?.Choices.FirstOrDefault()?.Message.Content ?? string.Empty;

        // Strip <think>…</think> blocks produced by reasoning models (e.g. Qwen)
        var thinkEnd = content.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        var text = thinkEnd >= 0 ? content[(thinkEnd + 8)..].Trim() : content.Trim();

        if (text.Length == 0)
        {
            throw new GroqModelUnavailableException("empty response");
        }

        return text;
    }

    private sealed class GroqModelUnavailableException(string message) : Exception(message);

    private static string BuildSinglePrompt(AiExplanationRequestDto request)
    {
        return $"""
                You are a Wild Rift draft assistant. Explain the engine recommendation without changing its score.

                Role: {request.Role}
                Lane enemy: {request.LaneEnemy}
                Enemy team: {string.Join(", ", request.EnemyTeam)}
                Recommended champion: {request.Champion}
                Score: {request.Score}
                Engine reasons: {string.Join("; ", request.Reasons)}
                Engine plan: {request.Plan}

                Use this short structure:
                Why strong:
                Lane plan:
                Main risk:

                Keep the full response under 90 words.
                Do not use markdown tables, claim live patch data, or invent statistics.
                """;
    }

    private static string BuildBatchPrompt(IReadOnlyCollection<AiExplanationRequestDto> requests)
    {
        var firstRequest = requests.First();
        var recommendationContext = JsonSerializer.Serialize(
            requests.Select(request => new
            {
                request.Champion,
                request.Score,
                request.Reasons,
                request.Plan
            }),
            JsonOptions);

        return $$"""
                You are a Wild Rift draft assistant. Explain these engine recommendations without changing their scores.

                Role: {{firstRequest.Role}}
                Lane enemy: {{firstRequest.LaneEnemy}}
                Enemy team: {{string.Join(", ", firstRequest.EnemyTeam)}}
                Recommendations: {{recommendationContext}}

                Return strict JSON only:
                {
                  "explanations": [
                    {
                      "champion": "Champion name",
                      "explanation": "Why strong, lane plan, and main risk in under 90 words."
                    }
                  ]
                }

                Do not use markdown tables, claim live patch data, or invent statistics.
                """;
    }

    private static IReadOnlyDictionary<string, string> ParseBatchExplanations(string responseText)
    {
        try
        {
            var firstBrace = responseText.IndexOf('{');
            var lastBrace = responseText.LastIndexOf('}');
            var json = firstBrace >= 0 && lastBrace > firstBrace
                ? responseText[firstBrace..(lastBrace + 1)]
                : responseText;
            var response = JsonSerializer.Deserialize<BatchExplanationResponse>(json, JsonOptions);

            return response?.Explanations
                .Where(item =>
                    !string.IsNullOrWhiteSpace(item.Champion)
                    && !string.IsNullOrWhiteSpace(item.Explanation))
                .GroupBy(item => item.Champion, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First().Explanation,
                    StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class GroqChatResponse
    {
        public List<GroqChoice> Choices { get; set; } = new();
    }

    private sealed class GroqChoice
    {
        public GroqMessage Message { get; set; } = new();
    }

    private sealed class GroqMessage
    {
        public string Content { get; set; } = string.Empty;
    }

    private sealed class BatchExplanationResponse
    {
        public List<BatchExplanationItem> Explanations { get; set; } = new();
    }

    private sealed class BatchExplanationItem
    {
        public string Champion { get; set; } = string.Empty;

        public string Explanation { get; set; } = string.Empty;
    }
}