using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DotNetCore.CAP.Internal;
using InMemoryStore = DotNetCore.CAP.InMemoryStorage.InMemoryStorage;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotNetCore.CAP.Test;

public class InMemoryRetryStorageTest : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly IDataStorage _storage;
    private readonly ISerializer _serializer;
    private readonly CapOptions _capOptions;

    public InMemoryRetryStorageTest()
    {
        InMemoryStore.PublishedMessages.Clear();
        InMemoryStore.ReceivedMessages.Clear();

        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        services.Configure<CapOptions>(options =>
        {
            options.FailedRetryCount = 5;
            options.FailedMessageExpiredAfter = 60;
            options.Version = "v1";
        });
        services.AddSingleton<ISerializer, JsonUtf8Serializer>();
        services.AddSingleton<ISnowflakeId>(_ => new SnowflakeId(1));
        services.AddSingleton<IDataStorage, InMemoryStore>();

        _provider = services.BuildServiceProvider();
        _storage = _provider.GetRequiredService<IDataStorage>();
        _serializer = _provider.GetRequiredService<ISerializer>();
        _capOptions = _provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<CapOptions>>().Value;
    }

    public void Dispose()
    {
        InMemoryStore.PublishedMessages.Clear();
        InMemoryStore.ReceivedMessages.Clear();
        _provider.Dispose();
    }

    [Fact]
    public async Task GetPublishedMessagesOfNeedRetry_SkipsUnreadableRow_AndReturnsReadableMessages()
    {
        var readable = await StorePublishedAsync("1001");
        var unreadable = await StorePublishedAsync("1002");

        InMemoryStore.PublishedMessages[unreadable.DbId].Content = "{\"Headers\":{\"cap-msg-id\":";
        InMemoryStore.PublishedMessages[readable.DbId].Added = DateTime.Now.AddMinutes(-10);
        InMemoryStore.PublishedMessages[unreadable.DbId].Added = DateTime.Now.AddMinutes(-10);
        InMemoryStore.PublishedMessages[readable.DbId].StatusName = StatusName.Failed;
        InMemoryStore.PublishedMessages[unreadable.DbId].StatusName = StatusName.Failed;
        InMemoryStore.PublishedMessages[readable.DbId].Retries = 1;
        InMemoryStore.PublishedMessages[unreadable.DbId].Retries = 1;

        var messages = (await _storage.GetPublishedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();

        Assert.Single(messages);
        Assert.Equal(readable.DbId, messages[0].DbId);
        Assert.Equal("1001", messages[0].Origin.GetId());

        var skipped = InMemoryStore.PublishedMessages[unreadable.DbId];
        Assert.Equal(StatusName.Failed, skipped.StatusName);
        Assert.Equal(_capOptions.FailedRetryCount, skipped.Retries);
        Assert.Equal("{\"Headers\":{\"cap-msg-id\":", skipped.Content);
        Assert.NotNull(skipped.ExpiresAt);

        var secondPass = (await _storage.GetPublishedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();
        Assert.Single(secondPass);
        Assert.Equal(readable.DbId, secondPass[0].DbId);
    }

    [Fact]
    public async Task GetReceivedMessagesOfNeedRetry_SkipsUnreadableRow_AndReturnsReadableMessages()
    {
        var readable = await StoreReceivedAsync("2001");
        var unreadable = await StoreReceivedAsync("2002");

        InMemoryStore.ReceivedMessages[unreadable.DbId].Content = "not-json";
        InMemoryStore.ReceivedMessages[readable.DbId].Added = DateTime.Now.AddMinutes(-10);
        InMemoryStore.ReceivedMessages[unreadable.DbId].Added = DateTime.Now.AddMinutes(-10);
        InMemoryStore.ReceivedMessages[readable.DbId].StatusName = StatusName.Failed;
        InMemoryStore.ReceivedMessages[unreadable.DbId].StatusName = StatusName.Failed;
        InMemoryStore.ReceivedMessages[readable.DbId].Retries = 1;
        InMemoryStore.ReceivedMessages[unreadable.DbId].Retries = 1;

        var messages = (await _storage.GetReceivedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();

        Assert.Single(messages);
        Assert.Equal(readable.DbId, messages[0].DbId);

        var skipped = InMemoryStore.ReceivedMessages[unreadable.DbId];
        Assert.Equal(StatusName.Failed, skipped.StatusName);
        Assert.Equal(_capOptions.FailedRetryCount, skipped.Retries);
        Assert.Equal("not-json", skipped.Content);
    }

    private async Task<MediumMessage> StorePublishedAsync(string id)
    {
        var stored = await _storage.StoreMessageAsync("test.topic", CreateMessage(id));
        stored.Content = _serializer.Serialize(stored.Origin);
        return stored;
    }

    private Task<MediumMessage> StoreReceivedAsync(string id)
    {
        return _storage.StoreReceivedMessageAsync("test.topic", "test.group", CreateMessage(id));
    }

    private static Message CreateMessage(string id)
    {
        return new Message(
            new Dictionary<string, string>
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = "test.topic"
            },
            "payload");
    }
}
