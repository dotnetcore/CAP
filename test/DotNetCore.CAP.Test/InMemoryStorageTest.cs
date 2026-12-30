using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Test.FakeInMemoryQueue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotNetCore.CAP.Test;

public class InMemoryStorageTest : IDisposable
{
    private const int FailedRetryCount = 3;

    private readonly ServiceProvider _provider;
    private readonly IDataStorage _storage;

    public InMemoryStorageTest()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCap(x =>
        {
            x.FailedRetryCount = FailedRetryCount;
            x.UseFakeTransport();
            x.UseInMemoryStorage();
        });

        _provider = services.BuildServiceProvider();
        _storage = _provider.GetRequiredService<IDataStorage>();
    }

    [Fact]
    public async Task ChangePublishState_ShouldPersistRetries()
    {
        var message = await _storage.StoreMessageAsync("test.name", CreateMessage());

        message.Retries = FailedRetryCount;
        await _storage.ChangePublishStateAsync(message, StatusName.Failed);

        var stored = await _storage.GetMonitoringApi().GetPublishedMessageAsync(long.Parse(message.DbId));
        Assert.Equal(FailedRetryCount, stored.Retries);

        var needRetry = await _storage.GetPublishedMessagesOfNeedRetry(TimeSpan.Zero);
        Assert.DoesNotContain(needRetry, x => x.DbId == message.DbId);
    }

    [Fact]
    public async Task ChangeReceiveState_ShouldPersistRetries()
    {
        var message = await _storage.StoreReceivedMessageAsync("test.name", "test.group", CreateMessage());

        message.Retries = FailedRetryCount;
        await _storage.ChangeReceiveStateAsync(message, StatusName.Failed);

        var stored = await _storage.GetMonitoringApi().GetReceivedMessageAsync(long.Parse(message.DbId));
        Assert.Equal(FailedRetryCount, stored.Retries);

        var needRetry = await _storage.GetReceivedMessagesOfNeedRetry(TimeSpan.Zero);
        Assert.DoesNotContain(needRetry, x => x.DbId == message.DbId);
    }

    public void Dispose()
    {
        _provider.Dispose();
    }

    private Message CreateMessage()
    {
        var id = _provider.GetRequiredService<ISnowflakeId>().NextId().ToString();
        return new Message(new Dictionary<string, string> { [Headers.MessageId] = id }, "test");
    }
}
