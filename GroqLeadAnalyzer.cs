using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace EnglishLeadBot;

public sealed class GroqOptions
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "qwen/qwen3.8-27b";
}

public sealed class GroqLeadAnalyzer(
    HttpClient httpClient,
    IOptions<GroqOptions> options,
    ILogger<GroqLeadAnalyzer> logger) : ILeadAnalyzer
{
    private const string AnalysisInstruction = """
        Ты разбираешь ответы потенциального ученика английского. В тексте могут быть первое сообщение и уточнение.
        Верни только JSON-объект со свойствами: statedLevel, estimatedLevel, experience, goal, notes, missingFields, reply.
        Значения statedLevel, estimatedLevel, experience, goal, notes и reply — строка или null.
        В statedLevel запиши уровень, только если его назвал сам ученик. В experience запиши опыт, если он описан, включая явное отсутствие опыта.
        В goal запиши цель ученика. Для отсутствующих сведений верни null и перечисли их ключи в missingFields (statedLevel, experience, goal).
        Если уточнение меняет ответ, используй более свежие сведения. Не додумывай факты. Пиши по-русски. estimatedLevel и reply оставь null.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<LeadAnalysisResult> AnalyzeAsync(string rawText, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ApiKey))
        {
            logger.LogWarning("Groq API key is not configured; lead analysis was skipped");
            return new LeadAnalysisResult();
        }

        var anonymizedText = PrivacySanitizer.SanitizeLeadText(rawText);
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey);
        request.Content = JsonContent.Create(new
        {
            model = options.Value.Model,
            messages = new[]
            {
                new { role = "system", content = AnalysisInstruction },
                new { role = "user", content = anonymizedText }
            },
            temperature = 0.2,
            reasoning_effort = "none",
            response_format = new { type = "json_object" }
        });

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Groq model {Model} returned HTTP {StatusCode}; lead analysis was skipped", options.Value.Model, (int)response.StatusCode);
                return new LeadAnalysisResult();
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var responseJson = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);
            var content = responseJson.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            return string.IsNullOrWhiteSpace(content)
                ? new LeadAnalysisResult()
                : JsonSerializer.Deserialize<LeadAnalysisResult>(content, JsonOptions) ?? new LeadAnalysisResult();
        }
        catch (HttpRequestException exception)
        {
            logger.LogError(exception, "Groq request failed; lead analysis was skipped");
            return new LeadAnalysisResult();
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Groq request timed out; lead analysis was skipped");
            return new LeadAnalysisResult();
        }
        catch (JsonException exception)
        {
            logger.LogError(exception, "Groq returned an invalid analysis response; lead analysis was skipped");
            return new LeadAnalysisResult();
        }
        catch (Exception exception) when (exception is InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException)
        {
            logger.LogError(exception, "Groq returned an unexpected response; lead analysis was skipped");
            return new LeadAnalysisResult();
        }
    }
}
