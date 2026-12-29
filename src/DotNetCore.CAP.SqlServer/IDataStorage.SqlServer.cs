// Copyright (c) .NET Core Community. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Monitoring;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetCore.CAP.SqlServer;

public class SqlServerDataStorage : IDataStorage
{
    private readonly IOptions<CapOptions> _capOptions;
    private readonly IStorageInitializer _initializer;
    private readonly string _lockName;
    private readonly IOptions<SqlServerOptions> _options;
    private readonly string _pubName;
    private readonly string _recName;
    private readonly ISerializer _serializer;
    private readonly ISnowflakeId _snowflakeId;
    private readonly ILogger _logger;

    public SqlServerDataStorage(
        IOptions<CapOptions> capOptions,
        IOptions<SqlServerOptions> options,
        IStorageInitializer initializer,
        ISerializer serializer,
        ISnowflakeId snowflakeId,
        ILogger<SqlServerDataStorage> logger)
    {
        _options = options;
        _initializer = initializer;
        _capOptions = capOptions;
        _serializer = serializer;
        _snowflakeId = snowflakeId;
        _logger = logger;
        _pubName = initializer.GetPublishedTableName();
        _recName = initializer.GetReceivedTableName();
        _lockName = initializer.GetLockTableName();
    }

    public async Task<bool> AcquireLockAsync(string key, TimeSpan ttl, string instance,
        CancellationToken token = default)
    {
        var sql =
            $"UPDATE {_lockName} SET [Instance]=@Instance,[LastLockTime]=@LastLockTime WHERE [Key]=@Key AND [LastLockTime] < @TTL;";
        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        object[] sqlParams =
        {
            new SqlParameter("@Instance", instance),
            new SqlParameter("@LastLockTime", DateTime.Now),
            new SqlParameter("@Key", key),
            new SqlParameter("@TTL", DateTime.Now.Subtract(ttl))
        };
        var opResult = await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
        return opResult > 0;
    }

    public async Task ReleaseLockAsync(string key, string instance, CancellationToken cancellationToken = default)
    {
        var sql =
            $"UPDATE {_lockName} SET [Instance]='',[LastLockTime]=@LastLockTime WHERE [Key]=@Key AND [Instance]=@Instance;";
        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        object[] sqlParams =
        {
            new SqlParameter("@Instance", instance),
            new SqlParameter("@LastLockTime", DateTime.MinValue) { SqlDbType = SqlDbType.DateTime2 },
            new SqlParameter("@Key", key)
        };
        await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
    }

    public async Task RenewLockAsync(string key, TimeSpan ttl, string instance, CancellationToken token = default)
    {
        var sql =
            $"UPDATE {_lockName} SET [LastLockTime]=DATEADD(s,{ttl.TotalSeconds},[LastLockTime]) WHERE [Key]=@Key AND [Instance]=@Instance;";
        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        object[] sqlParams =
        {
            new SqlParameter("@Key", key),
            new SqlParameter("@Instance", instance)
        };
        await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
    }

    public async Task ChangePublishStateToDelayedAsync(string[] ids)
    {
        var sql = $"UPDATE {_pubName} SET [StatusName]='{StatusName.Delayed}' WHERE [Id] IN ({string.Join(',', ids)});";
        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        await connection.ExecuteNonQueryAsync(sql).ConfigureAwait(false);
    }

    public async Task ChangePublishStateAsync(MediumMessage message, StatusName state, object? transaction = null)
    {
        await ChangeMessageStateAsync(_pubName, message, state, transaction).ConfigureAwait(false);
    }

    public async Task ChangeReceiveStateAsync(MediumMessage message, StatusName state)
    {
        await ChangeMessageStateAsync(_recName, message, state).ConfigureAwait(false);
    }

    public async Task<MediumMessage> StoreMessageAsync(string name, Message content, object? transaction = null)
    {
        var sql =
            $"INSERT INTO {_pubName} ([Id],[Version],[Name],[Content],[Retries],[Added],[ExpiresAt],[StatusName])" +
            $"VALUES(@Id,'{_options.Value.Version}',@Name,@Content,@Retries,@Added,@ExpiresAt,@StatusName);";

        var message = new MediumMessage
        {
            DbId = content.GetId(),
            Origin = content,
            Content = _serializer.Serialize(content),
            Added = DateTime.Now,
            ExpiresAt = null,
            Retries = 0
        };

        object[] sqlParams =
        {
            new SqlParameter("@Id", message.DbId),
            new SqlParameter("@Name", name),
            new SqlParameter("@Content", message.Content),
            new SqlParameter("@Retries", message.Retries),
            new SqlParameter("@Added", message.Added),
            new SqlParameter("@ExpiresAt", message.ExpiresAt.HasValue ? message.ExpiresAt.Value : DBNull.Value),
            new SqlParameter("@StatusName", nameof(StatusName.Scheduled))
        };

        if (transaction == null)
        {
            var connection = new SqlConnection(_options.Value.ConnectionString);
            await using var _ = connection.ConfigureAwait(false);
            await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
        }
        else
        {
            var dbTrans = transaction as DbTransaction;
            if (dbTrans == null && transaction is IDbContextTransaction dbContextTrans)
                dbTrans = dbContextTrans.GetDbTransaction();

            var conn = dbTrans?.Connection;
            await conn!.ExecuteNonQueryAsync(sql, dbTrans, sqlParams).ConfigureAwait(false);
        }

        return message;
    }

    public async Task StoreReceivedExceptionMessageAsync(string name, string group, string content)
    {
        object[] sqlParams =
        {
            new SqlParameter("@Id", _snowflakeId.NextId().ToString()),
            new SqlParameter("@Name", name),
            new SqlParameter("@Group", group),
            new SqlParameter("@Content", content),
            new SqlParameter("@Retries", _capOptions.Value.FailedRetryCount),
            new SqlParameter("@Added", DateTime.Now),
            new SqlParameter("@ExpiresAt", DateTime.Now.AddSeconds(_capOptions.Value.FailedMessageExpiredAfter)),
            new SqlParameter("@StatusName", nameof(StatusName.Failed))
        };

        await StoreReceivedMessage(sqlParams).ConfigureAwait(false);
    }

    public async Task<MediumMessage> StoreReceivedMessageAsync(string name, string group, Message message)
    {
        var mdMessage = new MediumMessage
        {
            DbId = _snowflakeId.NextId().ToString(),
            Origin = message,
            Added = DateTime.Now,
            ExpiresAt = null,
            Retries = 0
        };

        object[] sqlParams =
        {
            new SqlParameter("@Id", mdMessage.DbId),
            new SqlParameter("@Name", name),
            new SqlParameter("@Group", group),
            new SqlParameter("@Content", _serializer.Serialize(mdMessage.Origin)),
            new SqlParameter("@Retries", mdMessage.Retries),
            new SqlParameter("@Added", mdMessage.Added),
            new SqlParameter("@ExpiresAt", mdMessage.ExpiresAt.HasValue ? mdMessage.ExpiresAt.Value : DBNull.Value),
            new SqlParameter("@StatusName", nameof(StatusName.Scheduled))
        };

        await StoreReceivedMessage(sqlParams).ConfigureAwait(false);

        return mdMessage;
    }

    public async Task<int> DeleteExpiresAsync(string table, DateTime timeout, int batchCount = 1000,
        CancellationToken token = default)
    {
        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);

        return await connection.ExecuteNonQueryAsync(
            $@"DELETE FROM {table}
               WHERE Id IN (
                   SELECT TOP (@batchCount) Id
                   FROM {table} WITH (READPAST)
                   WHERE ExpiresAt < @timeout
                   AND StatusName IN('{StatusName.Succeeded}','{StatusName.Failed}')
               );",
            null,
            new SqlParameter("@timeout", timeout),
            new SqlParameter("@batchCount", batchCount)).ConfigureAwait(false);
    }

    public Task<IEnumerable<MediumMessage>> GetPublishedMessagesOfNeedRetry(TimeSpan lookbackSeconds)
    {
        return GetMessagesOfNeedRetryAsync(_pubName, lookbackSeconds);
    }

    public Task<IEnumerable<MediumMessage>> GetReceivedMessagesOfNeedRetry(TimeSpan lookbackSeconds)
    {
        return GetMessagesOfNeedRetryAsync(_recName, lookbackSeconds);
    }

    public async Task<int> DeleteReceivedMessageAsync(long id)
    {
        var sql = $"DELETE FROM {_recName} WHERE Id={id}";

        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        var affectedRowCount = await connection.ExecuteNonQueryAsync(sql).ConfigureAwait(false);
        return affectedRowCount;
    }

    public async Task<int> DeletePublishedMessageAsync(long id)
    {
        var sql = $"DELETE FROM {_pubName} WHERE Id={id}";

        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        var affectedRowCount = await connection.ExecuteNonQueryAsync(sql).ConfigureAwait(false);
        return affectedRowCount;
    }

    public async Task ScheduleMessagesOfDelayedAsync(Func<object, IEnumerable<MediumMessage>, Task> scheduleTask,
        CancellationToken token = default)
    {
        var sql = $@"
            SELECT TOP (@BatchSize) Id, Content, Retries, Added, ExpiresAt FROM {_pubName} WITH (UPDLOCK, READPAST)
                WHERE Version = @Version AND StatusName = '{StatusName.Delayed}' AND ExpiresAt < @TwoMinutesLater
            UNION ALL
            SELECT TOP (@BatchSize) Id, Content, Retries, Added, ExpiresAt FROM {_pubName} WITH (UPDLOCK, READPAST)
                WHERE Version = @Version AND StatusName = '{StatusName.Queued}' AND ExpiresAt < @OneMinutesAgo;";

        object[] sqlParams =
        {
            new SqlParameter("@Version", _capOptions.Value.Version),
            new SqlParameter("@TwoMinutesLater", DateTime.Now.AddMinutes(2)),
            new SqlParameter("@OneMinutesAgo", DateTime.Now.AddMinutes(-1)),
            new SqlParameter("@BatchSize", _capOptions.Value.SchedulerBatchSize)
        };

        await using var connection = new SqlConnection(_options.Value.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var messageList = await connection.ExecuteReaderAsync(sql, async reader =>
        {
            var messages = new List<MediumMessage>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                messages.Add(new MediumMessage
                {
                    DbId = reader.GetInt64(0).ToString(),
                    Origin = _serializer.Deserialize(reader.GetString(1))!,
                    Retries = reader.GetInt32(2),
                    Added = reader.GetDateTime(3),
                    ExpiresAt = reader.GetDateTime(4)
                });
            }

            return messages;
        }, transaction, sqlParams).ConfigureAwait(false);

        await scheduleTask(transaction, messageList);

        await transaction.CommitAsync(token);
    }

    public IMonitoringApi GetMonitoringApi()
    {
        return new SqlServerMonitoringApi(_options, _initializer, _serializer);
    }

    private async Task ChangeMessageStateAsync(string tableName, MediumMessage message, StatusName state,
        object? transaction = null)
    {
        var sql =
            $"UPDATE {tableName} SET Content=@Content, Retries=@Retries,ExpiresAt=@ExpiresAt,StatusName=@StatusName WHERE Id=@Id";

        object[] sqlParams =
        {
            new SqlParameter("@Id", message.DbId),
            new SqlParameter("@Content", _serializer.Serialize(message.Origin)),
            new SqlParameter("@Retries", message.Retries),
            new SqlParameter("@ExpiresAt", message.ExpiresAt),
            new SqlParameter("@StatusName", state.ToString("G"))
        };

        if (transaction is DbTransaction dbTransaction)
        {
            var connection = (SqlConnection)dbTransaction.Connection!;
            await connection.ExecuteNonQueryAsync(sql, dbTransaction, sqlParams).ConfigureAwait(false);
        }
        else
        {
            var connection = new SqlConnection(_options.Value.ConnectionString);
            await using var _ = connection.ConfigureAwait(false);
            await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
        }
    }

    private async Task StoreReceivedMessage(object[] sqlParams)
    {
        var sql =
            $"INSERT INTO {_recName}([Id],[Version],[Name],[Group],[Content],[Retries],[Added],[ExpiresAt],[StatusName])" +
            $"VALUES(@Id,'{_capOptions.Value.Version}',@Name,@Group,@Content,@Retries,@Added,@ExpiresAt,@StatusName);";

        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
    }

    private async Task<IEnumerable<MediumMessage>> GetMessagesOfNeedRetryAsync(string tableName, TimeSpan lookbackSeconds)
    {
        var fourMinAgo = DateTime.Now.Subtract(lookbackSeconds);

        var sql =
            $"SELECT TOP (200) Id, Content, Retries, Added FROM {tableName} WITH (READPAST) " +
            $"WHERE Retries < @Retries AND Version = @Version AND Added < @Added AND StatusName IN ('{StatusName.Failed}', '{StatusName.Scheduled}');";

        object[] sqlParams =
        {
            new SqlParameter("@Retries", _capOptions.Value.FailedRetryCount),
            new SqlParameter("@Version", _capOptions.Value.Version),
            new SqlParameter("@Added", fourMinAgo)
        };

        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        var result = await connection.ExecuteReaderAsync(sql, async reader =>
        {
            var messages = new List<MediumMessage>();
            var unreadable = new List<(string Id, Exception Error)>();
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                var dbId = reader.GetInt64(0).ToString();
                var content = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (RetryMessageHelper.TryDeserialize(_serializer, content, out var origin, out var error))
                {
                    messages.Add(new MediumMessage
                    {
                        DbId = dbId,
                        Origin = origin!,
                        Retries = reader.GetInt32(2),
                        Added = reader.GetDateTime(3)
                    });
                }
                else
                {
                    unreadable.Add((dbId, error!));
                }
            }

            return (messages, unreadable);
        }, sqlParams: sqlParams).ConfigureAwait(false);

        foreach (var (id, error) in result.unreadable)
        {
            RetryMessageHelper.LogUnreadableRetryMessage(_logger, id, error);
            try
            {
                await SetUnreadableRetryMessageAsideAsync(tableName, id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RetryMessageHelper.LogSetAsideFailure(_logger, id, ex);
            }
        }

        return result.messages;
    }

    private async Task SetUnreadableRetryMessageAsideAsync(string tableName, string id)
    {
        var sql =
            $"UPDATE {tableName} SET Retries=@Retries,ExpiresAt=@ExpiresAt,StatusName=@StatusName WHERE Id=@Id";

        object[] sqlParams =
        {
            new SqlParameter("@Id", id),
            new SqlParameter("@Retries", _capOptions.Value.FailedRetryCount),
            new SqlParameter("@ExpiresAt", DateTime.Now.AddSeconds(_capOptions.Value.FailedMessageExpiredAfter)),
            new SqlParameter("@StatusName", nameof(StatusName.Failed))
        };

        var connection = new SqlConnection(_options.Value.ConnectionString);
        await using var _ = connection.ConfigureAwait(false);
        await connection.ExecuteNonQueryAsync(sql, sqlParams: sqlParams).ConfigureAwait(false);
    }
}
