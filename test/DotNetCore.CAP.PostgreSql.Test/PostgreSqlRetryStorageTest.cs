using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace DotNetCore.CAP.PostgreSql.Test
{
    public class PostgreSqlRetryStorageTest : IAsyncLifetime
    {
        private ServiceProvider _provider;
        private PostgreSqlDataStorage _storage;
        private ISnowflakeId _snowflakeId;
        private IOptions<CapOptions> _capOptions;

        public async Task InitializeAsync()
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.AddLogging();
            services.Configure<CapOptions>(options => options.Version = "v1");
            services.Configure<PostgreSqlOptions>(options =>
            {
                options.ConnectionString = ConnectionUtil.GetConnectionString();
                options.Version = "v1";
            });
            services.AddSingleton<ISerializer, JsonUtf8Serializer>();
            services.AddSingleton<ISnowflakeId>(_ => new SnowflakeId(11));
            services.AddSingleton<IStorageInitializer, PostgreSqlStorageInitializer>();
            services.AddSingleton<PostgreSqlDataStorage>();

            _provider = services.BuildServiceProvider();
            var initializer = _provider.GetRequiredService<IStorageInitializer>();
            await initializer.InitializeAsync(CancellationToken.None);

            _capOptions = _provider.GetRequiredService<IOptions<CapOptions>>();
            _snowflakeId = _provider.GetRequiredService<ISnowflakeId>();
            _storage = _provider.GetRequiredService<PostgreSqlDataStorage>();

            await using var connection = new NpgsqlConnection(ConnectionUtil.GetConnectionString());
            await connection.ExecuteAsync("TRUNCATE TABLE cap.published; TRUNCATE TABLE cap.received;");
        }

        public Task DisposeAsync()
        {
            _provider?.Dispose();
            return Task.CompletedTask;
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

            await using var connection = new NpgsqlConnection(ConnectionUtil.GetConnectionString());
            var skipped = await connection.QuerySingleAsync<(int Retries, string StatusName, string Content)>(
                "SELECT \"Retries\", \"StatusName\", \"Content\" FROM cap.published WHERE \"Id\"=@Id",
                new { Id = long.Parse(unreadable.DbId) });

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
            var readableContent = await ReadContentAsync("cap.received", readable.DbId);
            await PrepareRetryRowAsync("cap.received", readable.DbId, readableContent, corrupt: false);
            await PrepareRetryRowAsync("cap.received", unreadable.DbId, "not-json", corrupt: true);

            var messages = (await _storage.GetReceivedMessagesOfNeedRetry(TimeSpan.FromSeconds(1))).ToList();

            Assert.Single(messages);
            Assert.Equal(readable.DbId, messages[0].DbId);

            await using var connection = new NpgsqlConnection(ConnectionUtil.GetConnectionString());
            var skipped = await connection.QuerySingleAsync<(int Retries, string StatusName, string Content)>(
                "SELECT \"Retries\", \"StatusName\", \"Content\" FROM cap.received WHERE \"Id\"=@Id",
                new { Id = long.Parse(unreadable.DbId) });

            Assert.Equal(_capOptions.Value.FailedRetryCount, skipped.Retries);
            Assert.Equal(nameof(StatusName.Failed), skipped.StatusName);
            Assert.Equal("not-json", skipped.Content);
        }

        private Task<MediumMessage> StorePublishedAsync()
        {
            var message = CreateMessage(_snowflakeId.NextId().ToString());
            return _storage.StoreMessageAsync("test.topic", message);
        }

        private Task<MediumMessage> StoreReceivedAsync()
        {
            var message = CreateMessage(_snowflakeId.NextId().ToString());
            return _storage.StoreReceivedMessageAsync("test.topic", "test.group", message);
        }

        private static async Task PrepareRetryRowAsync(string table, string id, string content, bool corrupt)
        {
            await using var connection = new NpgsqlConnection(ConnectionUtil.GetConnectionString());
            await connection.ExecuteAsync(
                $"UPDATE {table} SET \"Content\"=@Content, \"Retries\"=1, \"Added\"=@Added, \"StatusName\"=@StatusName WHERE \"Id\"=@Id",
                new
                {
                    Id = long.Parse(id),
                    Content = content,
                    Added = DateTime.Now.AddMinutes(-10),
                    StatusName = nameof(StatusName.Failed)
                });
        }

        private static async Task<string> ReadContentAsync(string table, string id)
        {
            await using var connection = new NpgsqlConnection(ConnectionUtil.GetConnectionString());
            return await connection.QuerySingleAsync<string>(
                $"SELECT \"Content\" FROM {table} WHERE \"Id\"=@Id",
                new { Id = long.Parse(id) });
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
