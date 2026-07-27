namespace Chatbot.Infrastructure.Services;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Chatbot.Application.Services;
using Chatbot.Domain.Entities;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Options;

public class GroqAIService : IAIService
{
    private readonly HttpClient _httpClient;
    private readonly GroqSettings _settings;
    private const string ApiUrl = "https://api.groq.com/openai/v1/chat/completions";

    public GroqAIService(HttpClient httpClient, IOptions<GroqSettings> settings)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
    }

    public async Task<string> GenerateResponseAsync(IEnumerable<Message> conversationHistory)
    {
        var messages = conversationHistory.Select(m => new
        {
            role = m.Role,
            content = m.Contents.Text
        });

        var requestBody = new
        {
            model = _settings.Model,
            messages
        };

        var response = await _httpClient.PostAsJsonAsync(ApiUrl, requestBody);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }
}
