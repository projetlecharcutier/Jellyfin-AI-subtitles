using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AISubtitles.Services;

/// <summary>
/// Minimal client for the Mistral chat completions API.
/// </summary>
internal sealed class MistralClient
{
    private const string Endpoint = "https://api.mistral.ai/v1/chat/completions";
    private const int MaxAttempts = 3;

    private static readonly HttpClient HttpClient = new();
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    private readonly ILogger<MistralClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MistralClient"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public MistralClient(ILogger<MistralClient> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Translates a list of subtitle text lines into the target language.
    /// </summary>
    /// <param name="apiKey">The Mistral API key.</param>
    /// <param name="model">The Mistral model name.</param>
    /// <param name="targetLanguage">The full target language name.</param>
    /// <param name="lines">The source lines, in order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The translated lines, in the same order and count.</returns>
    public async Task<IReadOnlyList<string>> TranslateLinesAsync(
        string apiKey,
        string model,
        string targetLanguage,
        IReadOnlyList<string> lines,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("La clé API Mistral n'est pas configurée.");
        }

        var system = "You are an expert audiovisual subtitle translator. Translate each numbered line into "
            + targetLanguage
            + ". Rules: translate every numbered line; preserve the meaning, tone and register of the dialogue; keep proper nouns, brands and onomatopoeia unchanged unless they are commonly translated; never merge, split, add or remove lines; never add explanations, notes or commentary; write natural, idiomatic "
            + targetLanguage
            + " suited to subtitles (concise, readable). Reply ONLY with a JSON object mapping each input number to its translation, e.g. {\"1\":\"...\",\"2\":\"...\"}, containing exactly the keys "
            + "\"1\" to \"" + lines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\".";
        var user = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            user.Append(i + 1).Append(": ").AppendLine(lines[i]);
        }

        var stopwatch = Stopwatch.StartNew();
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                var payload = new
                {
                    model,
                    messages = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = user.ToString() }
                    },
                    response_format = new { type = "json_object" },
                    temperature = 0.0
                };
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(180));
                using var response = await HttpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new MistralHttpException(
                        (int)response.StatusCode,
                        "Erreur API Mistral " + ((int)response.StatusCode) + ": " + body,
                        response.Headers.RetryAfter?.Delta);
                }

                var translated = ParseTranslatedLines(body, lines);
                LogUsage(body, stopwatch.Elapsed);
                return translated;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ShouldRetry(ex))
            {
                var delay = GetRetryDelay(ex, attempt);
                _logger.LogWarning(
                    ex,
                    "Traduction Mistral: tentative {Attempt}/{Max} échouée, nouvelle tentative dans {DelaySeconds}s.",
                    attempt,
                    MaxAttempts,
                    delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Traduction Mistral échouée après " + MaxAttempts + " tentatives.");
    }

    private IReadOnlyList<string> ParseTranslatedLines(string responseBody, IReadOnlyList<string> sourceLines)
    {
        using var document = JsonDocument.Parse(responseBody);
        var content = document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;

        var mapping = TryParseJsonMapping(content) ?? ParseNumberedLines(content);
        var missing = 0;
        var result = new List<string>(sourceLines.Count);
        for (var i = 0; i < sourceLines.Count; i++)
        {
            var key = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (mapping.TryGetValue(key, out var translated) && translated.Length > 0)
            {
                result.Add(translated);
            }
            else
            {
                missing++;
                result.Add(sourceLines[i]);
            }
        }

        if (missing > 0)
        {
            _logger.LogWarning("Mistral: {Missing}/{Total} lignes non traduites, source conservée.", missing, sourceLines.Count);
        }

        return result;
    }

    private static Dictionary<string, string>? TryParseJsonMapping(string content)
    {
        try
        {
            var start = content.IndexOf('{', System.StringComparison.Ordinal);
            var end = content.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            using var document = JsonDocument.Parse(content.Substring(start, end - start + 1));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                result[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.ToString();
            }

            return result.Count > 0 ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ParseNumberedLines(string content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var regex = new System.Text.RegularExpressions.Regex(@"^\s*(\d+)[.):\-]\s*(.*)$");
        foreach (var raw in content.Split('\n'))
        {
            var match = regex.Match(raw);
            if (match.Success && match.Groups[2].Value.Trim().Length > 0)
            {
                result[match.Groups[1].Value] = match.Groups[2].Value.Trim();
            }
        }

        return result;
    }

    private static bool ShouldRetry(Exception ex)
        => ex is not MistralHttpException http || http.StatusCode == 429 || http.StatusCode >= 500;

    private static TimeSpan GetRetryDelay(Exception ex, int attempt)
    {
        if (ex is MistralHttpException http && http.RetryAfter is { } retryAfter)
        {
            return TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, retryAfter.TotalSeconds));
        }

        var backoff = TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, Math.Pow(2, attempt)));
        return backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
    }

    private void LogUsage(string responseBody, TimeSpan elapsed)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.TryGetProperty("usage", out var usage))
            {
                var promptTokens = usage.TryGetProperty("prompt_tokens", out var prompt) ? prompt.GetInt32() : 0;
                var completionTokens = usage.TryGetProperty("completion_tokens", out var completion) ? completion.GetInt32() : 0;
                var totalTokens = usage.TryGetProperty("total_tokens", out var total) ? total.GetInt32() : 0;
                _logger.LogInformation(
                    "Mistral: appel terminé en {ElapsedMs} ms, tokens prompt={PromptTokens}, completion={CompletionTokens}, total={TotalTokens}.",
                    elapsed.TotalMilliseconds,
                    promptTokens,
                    completionTokens,
                    totalTokens);
            }
        }
        catch (JsonException)
        {
        }
    }

    private sealed class MistralHttpException : Exception
    {
        public MistralHttpException(int statusCode, string message, TimeSpan? retryAfter)
            : base(message)
        {
            StatusCode = statusCode;
            RetryAfter = retryAfter;
        }

        public int StatusCode { get; }

        public TimeSpan? RetryAfter { get; }
    }
}
