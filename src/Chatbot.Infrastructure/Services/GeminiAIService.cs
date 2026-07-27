namespace Chatbot.Infrastructure.Services;

using System.Net.Http.Json;
using System.Text.Json;
using Chatbot.Application.Services;
using Chatbot.Domain.Entities;
using Microsoft.Extensions.Configuration;

public class GeminiAIService : IAIService
{
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private const string ApiBase = "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent";

    public GeminiAIService(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _apiKey = configuration["Gemini:ApiKey"] ?? throw new InvalidOperationException("Gemini:ApiKey not configured.");
    }

    public async Task<string> GenerateResponseAsync(IEnumerable<Message> conversationHistory)
    {
        var contents = conversationHistory.Select(m => new
        {
            role = m.Role == "assistant" ? "model" : "user",
            parts = new[] { new { text = m.Contents.Text } }
        });

        var requestBody = new { contents };
        var url = $"{ApiBase}?key={_apiKey}";

        var response = await _httpClient.PostAsJsonAsync(url, requestBody);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;
    }
}
