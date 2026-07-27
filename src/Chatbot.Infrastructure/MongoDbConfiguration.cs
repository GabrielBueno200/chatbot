namespace Chatbot.Infrastructure;

using Chatbot.Domain.Entities;
using Chatbot.Domain.ValueObjects;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

public static class MongoDbConfiguration
{
    public static void Configure()
    {
        if (BsonClassMap.IsClassMapRegistered(typeof(Conversation)))
            return;

        BsonClassMap.RegisterClassMap<Conversation>(cm =>
        {
            cm.AutoMap();
            cm.MapIdMember(c => c.ConversationId)
              .SetSerializer(new StringSerializer(BsonType.String));
        });

        BsonClassMap.RegisterClassMap<Message>(cm =>
        {
            cm.AutoMap();
            cm.MapIdMember(m => m.MessageId)
              .SetSerializer(new GuidSerializer(BsonType.String));
        });

        BsonClassMap.RegisterClassMap<MessageContent>(cm => cm.AutoMap());
    }
}
