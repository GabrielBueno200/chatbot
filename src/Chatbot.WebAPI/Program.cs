using Chatbot.Application.Services;
using Chatbot.Application.UseCases.CreateConversation;
using Chatbot.Application.UseCases.GetConversation;
using Chatbot.Application.UseCases.ProcessMessage;
using Chatbot.Domain.Repositories;
using Chatbot.Infrastructure;
using Chatbot.Infrastructure.Repositories;
using Chatbot.Infrastructure.Services;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Options;
using RedisDebounceThrottle;
using RedLockNet.SERedis;
using RedLockNet.SERedis.Configuration;
using StackExchange.Redis;

MongoDbConfiguration.Configure();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.Configure<MongoDbSettings>(builder.Configuration.GetSection("MongoDb"));
builder.Services.Configure<GroqSettings>(builder.Configuration.GetSection("Groq"));
builder.Services.Configure<RedisSettings>(builder.Configuration.GetSection("Redis"));
builder.Services.Configure<MessageDispatcherSettings>(builder.Configuration.GetSection("MessageDispatcher"));

var redisConnectionString = builder.Configuration.GetSection("Redis")["ConnectionString"] ?? "localhost:6379";
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisConnectionString));

builder.Services.AddSingleton<IConversationRepository, ConversationRepository>();
builder.Services.AddSingleton<IMessageRepository, MessageRepository>();

builder.Services.AddHttpClient<GroqAIService>();
builder.Services.AddScoped<IAIService, GroqAIService>();

builder.Services.AddHttpClient<HttpMessageDispatcher>();
builder.Services.AddScoped<IMessageDispatcher, HttpMessageDispatcher>();

builder.Services.AddSingleton<IDebounceThrottle>(sp =>
{
    var mux = sp.GetRequiredService<IConnectionMultiplexer>();
    var settings = sp.GetRequiredService<IOptions<RedisSettings>>().Value;
    var lockFactory = RedLockFactory.Create(new List<RedLockMultiplexer> { new(mux) });
    return new DebounceThrottle(
        mux.GetDatabase(),
        lockFactory,
        new DebounceThrottleSettings
        {
            RedisKeysPrefix = settings.RedisKeysPrefix,
            RedLockExpiryTime = TimeSpan.FromSeconds(settings.RedLockExpirySeconds)
        });
});
builder.Services.AddSingleton<IBatchScheduler, DebouncedBatchScheduler>();

builder.Services.AddScoped<CreateConversationUseCase>();
builder.Services.AddScoped<GetConversationUseCase>();
builder.Services.AddScoped<ProcessMessageUseCase>();

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program { }
