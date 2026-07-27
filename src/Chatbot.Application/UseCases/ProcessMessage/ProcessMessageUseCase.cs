namespace Chatbot.Application.UseCases.ProcessMessage;

using Chatbot.Application.Services;
using Chatbot.Domain.Entities;
using Chatbot.Domain.Repositories;
using Chatbot.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public class ProcessMessageUseCase
{
    private readonly IConversationRepository _conversationRepository;
    private readonly IMessageRepository _messageRepository;
    private readonly IAIService _aiService;
    private readonly IBatchScheduler _scheduler;
    private readonly IMessageDispatcher _dispatcher;
    private readonly ILogger<ProcessMessageUseCase> _logger;

    public ProcessMessageUseCase(
        IConversationRepository conversationRepository,
        IMessageRepository messageRepository,
        IAIService aiService,
        IBatchScheduler scheduler,
        IMessageDispatcher dispatcher,
        ILogger<ProcessMessageUseCase> logger)
    {
        _conversationRepository = conversationRepository;
        _messageRepository = messageRepository;
        _aiService = aiService;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public async Task<ProcessMessageResponse> ReceiveAsync(ProcessMessageRequest request)
    {
        var conversation = await _conversationRepository.GetByIdAsync(request.ConversationId)
            ?? throw new InvalidOperationException($"Conversation '{request.ConversationId}' not found.");

        var userMessage = new Message
        {
            MessageId = Guid.NewGuid(),
            ConversationId = conversation.ConversationId,
            Role = "user",
            Contents = new MessageContent { Type = "text", Text = request.Text },
            CreatedAt = DateTime.UtcNow,
            Processed = false
        };
        await _messageRepository.CreateAsync(userMessage);

        _ = _scheduler.ScheduleAsync(
            conversation.ConversationId,
            sp => sp.GetRequiredService<ProcessMessageUseCase>().ProcessBatchAsync(conversation.ConversationId));

        return new ProcessMessageResponse(userMessage.MessageId, userMessage.ConversationId, userMessage.CreatedAt);
    }

    public async Task ProcessBatchAsync(string conversationId)
    {
        var pending = await _messageRepository.GetUnprocessedAsync(conversationId);
        if (pending.Count == 0)
        {
            _logger.LogDebug("No pending messages for {ConversationId}; skipping batch", conversationId);
            return;
        }

        var cutoff = pending[^1].CreatedAt;
        var history = await _messageRepository.GetUpToAsync(conversationId, cutoff);

        _logger.LogInformation(
            "Dispatching {Count} pending message(s) grouped for {ConversationId}",
            pending.Count,
            conversationId);

        var aiResponseText = await _aiService.GenerateResponseAsync(history);

        if (await _messageRepository.HasUnprocessedAfterAsync(conversationId, cutoff))
        {
            _logger.LogInformation(
                "New messages arrived during AI processing for {ConversationId}; discarding response and rescheduling",
                conversationId);

            _ = _scheduler.ScheduleAsync(
                conversationId,
                sp => sp.GetRequiredService<ProcessMessageUseCase>().ProcessBatchAsync(conversationId));
            return;
        }

        await _messageRepository.MarkProcessedAsync(pending.Select(m => m.MessageId));

        var assistantMessage = new Message
        {
            MessageId = Guid.NewGuid(),
            ConversationId = conversationId,
            Role = "assistant",
            Contents = new MessageContent { Type = "text", Text = aiResponseText },
            CreatedAt = DateTime.UtcNow,
            Processed = true
        };
        await _messageRepository.CreateAsync(assistantMessage);

        await _dispatcher.DispatchAsync(assistantMessage);
    }
}
