namespace Chatbot.Application.UseCases.ProcessMessage;

using Chatbot.Application.Services;
using Chatbot.Domain.Entities;
using Chatbot.Domain.Repositories;
using Chatbot.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

public class ProcessMessageUseCase
{
    private readonly IConversationRepository _conversationRepository;
    private readonly IMessageRepository _messageRepository;
    private readonly IAIService _aiService;
    private readonly IConversationDebouncer _debouncer;
    private readonly IDebounceScheduler _scheduler;
    private readonly IMessageDispatcher _dispatcher;
    private readonly ILogger<ProcessMessageUseCase> _logger;

    public ProcessMessageUseCase(
        IConversationRepository conversationRepository,
        IMessageRepository messageRepository,
        IAIService aiService,
        IConversationDebouncer debouncer,
        IDebounceScheduler scheduler,
        IMessageDispatcher dispatcher,
        ILogger<ProcessMessageUseCase> logger)
    {
        _conversationRepository = conversationRepository;
        _messageRepository = messageRepository;
        _aiService = aiService;
        _debouncer = debouncer;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <summary>
    /// Called from the HTTP entry point when a user message arrives.
    /// Persists the message, enqueues it for debouncing, and schedules the batch processing.
    /// </summary>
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
            CreatedAt = DateTime.UtcNow
        };
        await _messageRepository.CreateAsync(userMessage);

        var debounceToken = await _debouncer.EnqueueAsync(conversation.ConversationId, userMessage.MessageId);
        await _scheduler.ScheduleAsync(conversation.ConversationId, debounceToken);

        return new ProcessMessageResponse(userMessage.MessageId, userMessage.ConversationId, userMessage.CreatedAt);
    }

    /// <summary>
    /// Called by the background scheduler after the debounce window elapses.
    /// Snapshots the pending messages, invokes the AI, and either dispatches the response
    /// or discards it and reschedules if new messages arrived during processing.
    /// </summary>
    public async Task ProcessBatchAsync(string conversationId, string debounceToken)
    {
        var snapshot = await _debouncer.TryAcquireProcessingAsync(conversationId, debounceToken);
        if (snapshot is null)
        {
            _logger.LogDebug("Skipping batch for {ConversationId} (stale token or lock held)", conversationId);
            return;
        }

        try
        {
            var conversation = await _conversationRepository.GetByIdAsync(conversationId);
            if (conversation is null)
            {
                _logger.LogWarning("Conversation {ConversationId} not found during batch", conversationId);
                return;
            }

            var allHistory = (await _messageRepository.GetByConversationIdAsync(conversationId)).ToList();
            var lastSnapshotId = snapshot.MessageIds[^1];
            var lastIndex = allHistory.FindLastIndex(m => m.MessageId == lastSnapshotId);
            if (lastIndex < 0)
            {
                _logger.LogWarning(
                    "Snapshot tail message {MessageId} not found in persisted history for {ConversationId}",
                    lastSnapshotId,
                    conversationId);
                return;
            }

            var historyForAi = allHistory.Take(lastIndex + 1).ToList();

            _logger.LogInformation(
                "Dispatching {Count} pending message(s) grouped for {ConversationId}",
                snapshot.MessageIds.Count,
                conversationId);

            var aiResponseText = await _aiService.GenerateResponseAsync(historyForAi);

            if (await _debouncer.HasNewMessagesAsync(conversationId, snapshot))
            {
                _logger.LogInformation(
                    "New messages arrived during AI processing for {ConversationId}; discarding response and rescheduling",
                    conversationId);

                var latestToken = await _debouncer.GetLatestDebounceTokenAsync(conversationId);
                if (latestToken is not null)
                {
                    await _scheduler.ScheduleAsync(conversationId, latestToken);
                }
                return;
            }

            var assistantMessage = new Message
            {
                MessageId = Guid.NewGuid(),
                ConversationId = conversationId,
                Role = "assistant",
                Contents = new MessageContent { Type = "text", Text = aiResponseText },
                CreatedAt = DateTime.UtcNow
            };
            await _messageRepository.CreateAsync(assistantMessage);

            await _debouncer.CompleteAsync(conversationId, snapshot);
            await _dispatcher.DispatchAsync(assistantMessage);
        }
        finally
        {
            await _debouncer.ReleaseLockAsync(conversationId);
        }
    }
}
