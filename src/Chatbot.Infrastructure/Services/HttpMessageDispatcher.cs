namespace Chatbot.Infrastructure.Services;

using System.Net.Http.Json;
using Chatbot.Application.Services;
using Chatbot.Domain.Entities;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public class HttpMessageDispatcher : IMessageDispatcher
{
    private readonly HttpClient _httpClient;
    private readonly MessageDispatcherSettings _settings;
    private readonly ILogger<HttpMessageDispatcher> _logger;

    public HttpMessageDispatcher(
        HttpClient httpClient,
        IOptions<MessageDispatcherSettings> settings,
        ILogger<HttpMessageDispatcher> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(_settings.TimeoutSeconds);
    }

    public async Task DispatchAsync(Message assistantMessage, CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            conversationId = assistantMessage.ConversationId,
            messageId = assistantMessage.MessageId,
            role = assistantMessage.Role,
            text = assistantMessage.Contents.Text,
            createdAt = assistantMessage.CreatedAt
        };

        if (string.IsNullOrWhiteSpace(_settings.WebhookUrl))
        {
            _logger.LogInformation(
                "No dispatcher webhook configured; assistant response for {ConversationId} not forwarded: {Text}",
                assistantMessage.ConversationId,
                assistantMessage.Contents.Text);
            return;
        }

        try
        {
            var response = await _httpClient.PostAsJsonAsync(_settings.WebhookUrl, payload, cancellationToken);
            response.EnsureSuccessStatusCode();
            _logger.LogInformation(
                "Dispatched assistant message {MessageId} for {ConversationId} to {WebhookUrl}",
                assistantMessage.MessageId,
                assistantMessage.ConversationId,
                _settings.WebhookUrl);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to dispatch assistant message {MessageId} for {ConversationId} to {WebhookUrl}",
                assistantMessage.MessageId,
                assistantMessage.ConversationId,
                _settings.WebhookUrl);
        }
    }
}
