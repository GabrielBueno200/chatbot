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
}
