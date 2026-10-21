using Microsoft.Data.SqlClient;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 只读连 RCS 在用的库（设计文档第 6 节“直连库”）：连接信息只从 RCS 的 appsettings.json 读 Database:Default，
    /// 账号密码只在内存里用，不写进模拟器配置、日志、快照。只执行 select。
    /// PgsqlDapperDriver → Npgsql（重庆瀚高），MssqlDapperDriver → Microsoft.Data.SqlClient（合肥 SQL Server），版本与 RCS 一致。
    /// </summary>
    internal sealed class RcsDatabase
    {
        private static readonly JsonDocumentOptions JsonOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private readonly string _connectionString;

        private RcsDatabase(bool postgres, string connectionString, string description)
        {
            IsPostgres = postgres;
            _connectionString = connectionString;
            Description = description;
        }

        public bool IsPostgres { get; }

        /// <summary>给日志看的库说明（类型 + 服务器 + 库名），不含账号密码</summary>
        public string Description { get; }

        /// <summary>读 appsettings.json 的 Database:Default；DriverClass 不认识或没配就抛 InvalidDataException（消息里不带连接串）</summary>
        public static RcsDatabase FromAppsettings(string appsettingsPath)
        {
            var root = JsonNode.Parse(File.ReadAllText(appsettingsPath), documentOptions: JsonOptions);
            var section = root?["Database"]?["Default"] as JsonObject
                          ?? throw new InvalidDataException("appsettings.json 没有 Database:Default");
            string driver = (string)section["DriverClass"] ?? "";
            string connection = (string)section["ConnectionString"];
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new InvalidDataException("Database:Default 没有 ConnectionString");
            }
            // yzc 按 RCS 的 DriverClass 选驱动：Pgsql → Npgsql（瀚高），Mssql → SqlClient
            if (driver.EndsWith("PgsqlDapperDriver", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new NpgsqlConnectionStringBuilder(connection)
                {
                    Timeout = 5,
                    CommandTimeout = 15,
                    // yzc 只读：会话缺省事务只读，万一有写语句库会直接拒绝
                    Options = "-c default_transaction_read_only=on",
                    ApplicationName = "RgvSimulatorGui(readonly)"
                };
                return new RcsDatabase(true, builder.ConnectionString, $"瀚高/PostgreSQL {builder.Host}:{builder.Port}/{builder.Database}");
            }
            if (driver.EndsWith("MssqlDapperDriver", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new SqlConnectionStringBuilder(connection)
                {
                    ConnectTimeout = 5,
                    ApplicationIntent = ApplicationIntent.ReadOnly,
                    ApplicationName = "RgvSimulatorGui(readonly)"
                };
                return new RcsDatabase(false, builder.ConnectionString, $"SQL Server {builder.DataSource}/{builder.InitialCatalog}");
            }
            throw new InvalidDataException($"Database:Default 的 DriverClass「{driver}」不认识（只支持 PgsqlDapperDriver、MssqlDapperDriver）");
        }

        /// <summary>
        /// 执行一条 select，返回每行（列名 → 值，DBNull 换成 null）。
        /// 不是 select / with 开头、或带多条语句的一律拒绝；整个查询放在事务里，读完回滚。
        /// </summary>
        public List<Dictionary<string, object>> Select(string sql)
        {
            // yzc 只读：代码里只放行单条 select（with 开头的 CTE 也算），不拼接任何外部输入
            string text = (sql ?? "").Trim().TrimEnd(';').Trim();
            if (!Regex.IsMatch(text, @"^(select|with)\b", RegexOptions.IgnoreCase) || text.Contains(';'))
            {
                throw new InvalidOperationException("项目配置里的查询只能是单条 select");
            }
            using DbConnection connection = IsPostgres ? new NpgsqlConnection(_connectionString) : new SqlConnection(_connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 15;
            if (IsPostgres)
            {
                command.CommandText = "set transaction read only";
                command.ExecuteNonQuery();
            }
            command.CommandText = text;
            var rows = new List<Dictionary<string, object>>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    rows.Add(row);
                }
            }
            transaction.Rollback();
            return rows;
        }

        /// <summary>异常说明：只取消息，不带连接串（驱动的消息里本来就不含密码）</summary>
        public static string Explain(Exception ex)
        {
            var inner = ex;
            while (inner.InnerException != null && inner is not DbException)
            {
                inner = inner.InnerException;
            }
            return inner.Message;
        }
    }
}
