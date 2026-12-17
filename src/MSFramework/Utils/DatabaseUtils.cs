using System;
using System.Collections.Generic;
using MicroserviceFramework.Common;

namespace MicroserviceFramework.Utils;

/// <summary>
/// 数据库工具类，提供数据库名称到 <see cref="Database"/> 枚举的映射。
/// </summary>
public static class DatabaseUtils
{
    private static readonly Dictionary<string, Database> DatabaseAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["postgre"] = Database.PostgreSQL,
        ["postgresql"] = Database.PostgreSQL,
        ["highgo"] = Database.HighGo,
        ["mysql"] = Database.MySql,
        ["mssql"] = Database.SQLServer,
        ["sqlserver"] = Database.SQLServer,
        ["oracle"] = Database.Oracle,
        ["mongo"] = Database.MongoDB,
        ["mongodb"] = Database.MongoDB,
        ["redis"] = Database.Redis,
        ["clickhouse"] = Database.ClickHouse,
        ["tidb"] = Database.TiDB,
        ["duckdb"] = Database.DuckDB,
        ["rocksdb"] = Database.RocksDB,
        ["dolphindb"] = Database.DolphinDB,
        ["ravendb"] = Database.RavenDB,
        ["druid"] = Database.Druid,
        ["tdengine"] = Database.TDengine,
        ["leveldb"] = Database.LevelDB,
        ["opengauss"] = Database.OpenGauss,
        ["spatialite"] = Database.SpatiaLite,
        ["oceanbase"] = Database.OceanBase,
        ["cassandra"] = Database.Cassandra,
        ["hbase"] = Database.HBase,
        ["kingbase"] = Database.Kingbase,
        ["dameng"] = Database.Dameng
    };

    /// <summary>
    /// 根据名称获取数据库类型，支持多种别名，名称不区分大小写。
    /// </summary>
    /// <param name="name">数据库名称或别名</param>
    /// <returns>对应的 Database 枚举值</returns>
    /// <exception cref="KeyNotFoundException">不支持的数据库名称</exception>
    public static Database Get(string name)
    {
        if (name is not null && DatabaseAliases.TryGetValue(name, out var database))
        {
            return database;
        }

        throw new KeyNotFoundException($"Database '{name}' is not supported.");
    }
}
