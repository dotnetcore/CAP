using System;
using Npgsql;

namespace DotNetCore.CAP.PostgreSql.Test
{
    public static class ConnectionUtil
    {
        private const string ConnectionStringVariable = "Cap_PostgreSql_ConnectionString";

        private const string DefaultConnectionString =
            "Host=127.0.0.1;Port=5432;Database=cap_test;Username=cap;Password=cap";

        public static string GetConnectionString()
        {
            return Environment.GetEnvironmentVariable(ConnectionStringVariable) ?? DefaultConnectionString;
        }

        public static NpgsqlConnection CreateConnection(string connectionString = null)
        {
            connectionString ??= GetConnectionString();
            var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            return connection;
        }
    }
}
