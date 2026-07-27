namespace Chatbot.Infrastructure.Repositories;

using Chatbot.Domain.Entities;
using Chatbot.Domain.Repositories;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

public class ConversationRepository : IConversationRepository
{
    private readonly IMongoCollection<Conversation> _collection;

    public ConversationRepository(IOptions<MongoDbSettings> settings)
    {
        var client = new MongoClient(settings.Value.ConnectionString);
        var database = client.GetDatabase(settings.Value.DatabaseName);
        _collection = database.GetCollection<Conversation>("conversations");
    }

    public async Task<Conversation?> GetByIdAsync(string conversationId) =>
        await _collection.Find(c => c.ConversationId == conversationId).FirstOrDefaultAsync();

    public async Task<Conversation> CreateAsync(Conversation conversation)
    {
        await _collection.InsertOneAsync(conversation);
        return conversation;
    }
}
