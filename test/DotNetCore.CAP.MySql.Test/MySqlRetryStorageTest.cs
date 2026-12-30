using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Xunit;

namespace DotNetCore.CAP.MySql.Test
{
    [Collection("MySql")]
    public class MySqlRetryStorageTest : DatabaseTestHost
    {
        private readonly MySqlDataStorage _storage;
        private readonly ISnowflakeId _snowflakeId;
        private readonly IOptions<CapOptions> _capOptions;

        public MySqlRetryStorageTest()
        {
            var serializer = GetService<ISerializer>();
            var options = GetService<IOptions<MySqlOptions>>();
            _capOptions = GetService<IOptions<CapOptions>>();
            var initializer = GetService<IStorageInitializer>();
            _snowflakeId = GetService<ISnowflakeId>();
            var logger = GetService<ILogger<MySqlDataStorage>>();
            _storage = new MySqlDataStorage(options, _capOptions, initializer, serializer, _snowflakeId, logger);
        }

        [Fact]
        public async Task GetPublishedMessagesOfNeedRetry_SkipsUnreadableRow_AndReturnsReadableMessages()
        {
            var readable = await StorePublishedAsync();
            var unreadable = await StorePublishedAsync();
            await PrepareRetryRowAsync("cap.published", readable.DbId, readable.Content, corrupt: false);
            await PrepareRetryRowAsync("cap.published", unreadable.DbId, "{\"Headers\":{\"cap-msg-id\":", corrupt: true);

            var messages = (await _storage.GetPublishedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();

            Assert.Single(messages);
            Assert.Equal(readable.DbId, messages[0].DbId);

            await using var connection = new MySqlConnection(ConnectionUtil.GetConnectionString());
            var skipped = await connection.QuerySingleAsync<(int Retries, string StatusName, string Content)>(
                "SELECT Retries, StatusName, Content FROM `cap.published` WHERE Id=@Id",
                new { Id = unreadable.DbId });

            Assert.Equal(_capOptions.Value.FailedRetryCount, skipped.Retries);
            Assert.Equal(nameof(StatusName.Failed), skipped.StatusName);
            Assert.Equal("{\"Headers\":{\"cap-msg-id\":", skipped.Content);

            var secondPass = (await _storage.GetPublishedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();
            Assert.Single(secondPass);
            Assert.Equal(readable.DbId, secondPass[0].DbId);
        }

        [Fact]
        public async Task GetReceivedMessagesOfNeedRetry_SkipsUnreadableRow_AndReturnsReadableMessages()
        {
            var readable = await StoreReceivedAsync();
            var unreadable = await StoreReceivedAsync();
            await PrepareRetryRowAsync("cap.received", readable.DbId, await ReadContentAsync("cap.received", readable.DbId), corrupt: false);
            await PrepareRetryRowAsync("cap.received", unreadable.DbId, "not-json", corrupt: true);

            var messages = (await _storage.GetReceivedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();

            Assert.Single(messages);
            Assert.Equal(readable.DbId, messages[0].DbId);

            await using var connection = new MySqlConnection(ConnectionUtil.GetConnectionString());
            var skipped = await connection.QuerySingleAsync<(int Retries, string StatusName, string Content)>(
                "SELECT Retries, StatusName, Content FROM `cap.received` WHERE Id=@Id",
                new { Id = unreadable.DbId });

            Assert.Equal(_capOptions.Value.FailedRetryCount, skipped.Retries);
            Assert.Equal(nameof(StatusName.Failed), skipped.StatusName);
            Assert.Equal("not-json", skipped.Content);
        }

        private async Task<MediumMessage> StorePublishedAsync()
        {
            var message = CreateMessage(_snowflakeId.NextId().ToString());
            return await _storage.StoreMessageAsync("test.topic", message);
        }

        private async Task<MediumMessage> StoreReceivedAsync()
        {
            var message = CreateMessage(_snowflakeId.NextId().ToString());
            return await _storage.StoreReceivedMessageAsync("test.topic", "test.group", message);
        }

        private static async Task PrepareRetryRowAsync(string table, string id, string content, bool corrupt)
        {
            await using var connection = new MySqlConnection(ConnectionUtil.GetConnectionString());
            await connection.ExecuteAsync(
                $"UPDATE `{table}` SET Content=@Content, Retries=1, Added=@Added, StatusName=@StatusName WHERE Id=@Id",
                new
                {
                    Id = id,
                    Content = content,
                    Added = DateTime.Now.AddMinutes(-10),
                    StatusName = nameof(StatusName.Failed)
                });
        }

        private static async Task<string> ReadContentAsync(string table, string id)
        {
            await using var connection = new MySqlConnection(ConnectionUtil.GetConnectionString());
            return await connection.QuerySingleAsync<string>(
                $"SELECT Content FROM `{table}` WHERE Id=@Id",
                new { Id = id });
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
}
