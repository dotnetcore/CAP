// Copyright (c) .NET Core Community. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Monitoring;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetCore.CAP.InMemoryStorage;

internal class InMemoryStorage : IDataStorage
{
    private readonly IOptions<CapOptions> _capOptions;
    private readonly ISerializer _serializer;
    private readonly ISnowflakeId _snowflakeId;
    private readonly ILogger _logger;

    public InMemoryStorage(
        IOptions<CapOptions> capOptions,
        ISerializer serializer,
        ISnowflakeId snowflakeId,
        ILogger<InMemoryStorage> logger)
    {
        _capOptions = capOptions;
        _serializer = serializer;
        _snowflakeId = snowflakeId;
        _logger = logger;
    }

    public static ConcurrentDictionary<string, MemoryMessage> PublishedMessages { get; } = new();

    public static ConcurrentDictionary<string, MemoryMessage> ReceivedMessages { get; } = new();

    public Task<bool> AcquireLockAsync(string key, TimeSpan ttl, string instance, CancellationToken token = default)
    {
        return Task.FromResult(true);
    }

    public Task ReleaseLockAsync(string key, string instance, CancellationToken token = default)
    {
        return Task.CompletedTask;
    }

    public Task RenewLockAsync(string key, TimeSpan ttl, string instance, CancellationToken token = default)
    {
        return Task.CompletedTask;
    }

    public Task ChangePublishStateToDelayedAsync(string[] ids)
    {
        foreach (var id in ids)
        {
            PublishedMessages[id].StatusName = StatusName.Delayed;
        }

        return Task.CompletedTask;
    }

    public Task ChangePublishStateAsync(MediumMessage message, StatusName state, object? dbTransaction = null)
    {
        PublishedMessages[message.DbId].StatusName = state;
        PublishedMessages[message.DbId].Retries = message.Retries;
        PublishedMessages[message.DbId].ExpiresAt = message.ExpiresAt;
        PublishedMessages[message.DbId].Content = _serializer.Serialize(message.Origin);
        return Task.CompletedTask;
    }

    public Task ChangeReceiveStateAsync(MediumMessage message, StatusName state)
    {
        ReceivedMessages[message.DbId].StatusName = state;
        ReceivedMessages[message.DbId].Retries = message.Retries;
        ReceivedMessages[message.DbId].ExpiresAt = message.ExpiresAt;
        ReceivedMessages[message.DbId].Content = _serializer.Serialize(message.Origin);
        return Task.CompletedTask;
    }

    public Task<MediumMessage> StoreMessageAsync(string name, Message content, object? dbTransaction = null)
    {
        var message = new MediumMessage
        {
            DbId = content.GetId(),
            Origin = content,
            Content = _serializer.Serialize(content),
            Added = DateTime.Now,
            ExpiresAt = null,
            Retries = 0
        };

        PublishedMessages[message.DbId] = new MemoryMessage
        {
            DbId = message.DbId,
            Name = name,
            Origin = message.Origin,
            Content = message.Content,
            Retries = message.Retries,
            Added = message.Added,
            ExpiresAt = message.ExpiresAt,
            StatusName = StatusName.Scheduled
        };

        return Task.FromResult(message);
    }

    public Task StoreReceivedExceptionMessageAsync(string name, string group, string content)
    {
        var id = _snowflakeId.NextId().ToString();

        ReceivedMessages[id] = new MemoryMessage
        {
            DbId = id,
            Group = group,
            Origin = null!,
            Name = name,
            Content = content,
            Retries = _capOptions.Value.FailedRetryCount,
            Added = DateTime.Now,
            ExpiresAt = DateTime.Now.AddSeconds(_capOptions.Value.FailedMessageExpiredAfter),
            StatusName = StatusName.Failed
        };

        return Task.CompletedTask;
    }

    public Task<MediumMessage> StoreReceivedMessageAsync(string name, string group, Message message)
    {
        var mdMessage = new MediumMessage
        {
            DbId = _snowflakeId.NextId().ToString(),
            Origin = message,
            Added = DateTime.Now,
            ExpiresAt = null,
            Retries = 0
        };

        ReceivedMessages[mdMessage.DbId] = new MemoryMessage
        {
            DbId = mdMessage.DbId,
            Origin = mdMessage.Origin,
            Group = group,
            Name = name,
            Content = _serializer.Serialize(mdMessage.Origin),
            Retries = mdMessage.Retries,
            Added = mdMessage.Added,
            ExpiresAt = mdMessage.ExpiresAt,
            StatusName = StatusName.Scheduled
        };

        return Task.FromResult(mdMessage);
    }

    public Task<int> DeleteExpiresAsync(string table, DateTime timeout, int batchCount = 1000,
        CancellationToken token = default)
    {
        var removed = 0;
        if (table == nameof(PublishedMessages))
        {
            var ids = PublishedMessages.Values
                .Where(x => x.ExpiresAt < timeout)
                .Select(x => x.DbId)
                .Take(batchCount);

            foreach (var id in ids)
            {
                if (PublishedMessages.TryRemove(id, out _)) removed++;
            }
        }
        else
        {
            var ids = ReceivedMessages.Values
                .Where(x => x.ExpiresAt < timeout)
                .Select(x => x.DbId)
                .Take(batchCount);

            foreach (var id in ids)
            {
                if (ReceivedMessages.TryRemove(id, out _)) removed++;
            }
        }

        return Task.FromResult(removed);
    }

    public Task<IEnumerable<MediumMessage>> GetPublishedMessagesOfNeedRetry(TimeSpan lookbackSeconds)
    {
        return Task.FromResult(GetRetryMessages(PublishedMessages, lookbackSeconds));
    }

    public Task<IEnumerable<MediumMessage>> GetReceivedMessagesOfNeedRetry(TimeSpan lookbackSeconds)
    {
        return Task.FromResult(GetRetryMessages(ReceivedMessages, lookbackSeconds));
    }

    public Task<int> DeleteReceivedMessageAsync(long id)
    {
        var deleteResult = ReceivedMessages.TryRemove(id.ToString(CultureInfo.InvariantCulture), out _);
        return Task.FromResult(deleteResult ? 1 : 0);
    }

    public Task<int> DeletePublishedMessageAsync(long id)
    {
        var deleteResult = PublishedMessages.TryRemove(id.ToString(CultureInfo.InvariantCulture), out _);
        return Task.FromResult(deleteResult ? 1 : 0);
    }

    public Task ScheduleMessagesOfDelayedAsync(Func<object, IEnumerable<MediumMessage>, Task> scheduleTask,
        CancellationToken token = default)
    {
        var result = PublishedMessages.Values.Where(x =>
                (x.StatusName == StatusName.Delayed && x.ExpiresAt < DateTime.Now.AddMinutes(2))
                || (x.StatusName == StatusName.Queued && x.ExpiresAt < DateTime.Now.AddMinutes(-1)))
            .Take(_capOptions.Value.SchedulerBatchSize)
            .Select(x => (MediumMessage)x);

        return scheduleTask(null!, result);
    }

    public IMonitoringApi GetMonitoringApi()
    {
        return new InMemoryMonitoringApi();
    }

    private IEnumerable<MediumMessage> GetRetryMessages(
        ConcurrentDictionary<string, MemoryMessage> store,
        TimeSpan lookbackSeconds)
    {
        var messages = new List<MediumMessage>();
        var candidates = store.Values
            .Where(x => x.Retries < _capOptions.Value.FailedRetryCount
                        && x.Added < DateTime.Now.Subtract(lookbackSeconds)
                        && (x.StatusName == StatusName.Scheduled || x.StatusName == StatusName.Failed))
            .Take(200)
            .ToList();

        foreach (var item in candidates)
        {
            if (RetryMessageHelper.TryDeserialize(_serializer, item.Content, out var origin, out var error))
            {
                messages.Add(new MediumMessage
                {
                    DbId = item.DbId,
                    Origin = origin!,
                    Content = item.Content,
                    Retries = item.Retries,
                    Added = item.Added,
                    ExpiresAt = item.ExpiresAt
                });
            }
            else
            {
                RetryMessageHelper.LogUnreadableRetryMessage(_logger, item.DbId, error!);
                SetUnreadableRetryMessageAside(item);
            }
        }

        return messages;
    }

    private void SetUnreadableRetryMessageAside(MemoryMessage message)
    {
        message.StatusName = StatusName.Failed;
        message.Retries = _capOptions.Value.FailedRetryCount;
        message.ExpiresAt = DateTime.Now.AddSeconds(_capOptions.Value.FailedMessageExpiredAfter);
    }
}
