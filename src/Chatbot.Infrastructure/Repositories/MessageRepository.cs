namespace Chatbot.Infrastructure.Repositories;

using Chatbot.Domain.Entities;
using Chatbot.Domain.Repositories;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

public class MessageRepository : IMessageRepository
{
    private readonly IMongoCollection<Message> _collection;

    public MessageRepository(IOptions<MongoDbSettings> settings)
    {
        var client = new MongoClient(settings.Value.ConnectionString);
        var database = client.GetDatabase(settings.Value.DatabaseName);
        _collection = database.GetCollection<Message>("messages");
    }

    public async Task<IEnumerable<Message>> GetByConversationIdAsync(string conversationId) =>
        await _collection.Find(m => m.ConversationId == conversationId)
            .SortBy(m => m.CreatedAt)
            .ToListAsync();

    public async Task<Message> CreateAsync(Message message)
    {
        await _collection.InsertOneAsync(message);
        return message;
    }

    public async Task<IReadOnlyList<Message>> GetUnprocessedAsync(string conversationId) =>
        await _collection.Find(m => m.ConversationId == conversationId && m.Role == "user" && !m.Processed)
            .SortBy(m => m.CreatedAt)
            .ToListAsync();

    public async Task<IReadOnlyList<Message>> GetUpToAsync(string conversationId, DateTime cutoff) =>
        await _collection.Find(m => m.ConversationId == conversationId && m.CreatedAt <= cutoff)
            .SortBy(m => m.CreatedAt)
            .ToListAsync();

    public async Task<bool> HasUnprocessedAfterAsync(string conversationId, DateTime cutoff) =>
        await _collection.Find(m => m.ConversationId == conversationId && m.Role == "user" && !m.Processed && m.CreatedAt > cutoff)
            .AnyAsync();

    public async Task MarkProcessedAsync(IEnumerable<Guid> messageIds)
    {
        var filter = Builders<Message>.Filter.In(m => m.MessageId, messageIds);
        var update = Builders<Message>.Update.Set(m => m.Processed, true);
        await _collection.UpdateManyAsync(filter, update);
    }
}
