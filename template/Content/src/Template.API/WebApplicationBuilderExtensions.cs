using System.Globalization;
using Dapper;
using MicroserviceFramework.Common;
using MicroserviceFramework.Ef.Extensions;
using MicroserviceFramework.Ef.MySql;
using MicroserviceFramework.Ef.PostgreSql;
using MicroserviceFramework.Utils;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MySqlConnector;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Template.API.Authentication.JwtBearer;
using Template.Infrastructure;

namespace Template.API;

/// <summary>
///
/// </summary>
public static class WebApplicationBuilderExtensions
{
    extension(WebApplicationBuilder builder)
    {
        /// <summary>
        ///
        /// </summary>
        /// <returns></returns>
        /// <exception cref="NotSupportedException"></exception>
        public WebApplicationBuilder AddDbContextPool()
        {
            var settings = builder.Configuration.GetDbContextSettings<TemplateDbContext>();
            if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                throw new ArgumentException("DbContexts 配置缺失或不完整。");
            }

            var database = DatabaseUtils.Get(settings.DatabaseType);
            builder.Services.AddDbContextPool<TemplateDbContext>((provider, x) =>
            {
                var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
                x.UseLoggerFactory(loggerFactory);
                x.ConfigureWarnings(warnings => { warnings.Ignore(RelationalEventId.PendingModelChangesWarning); });

                switch (database)
                {
                    case Database.PostgreSQL:
                    {
                        var dataSourceBuilder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
                        // dataSourceBuilder.UseNetTopologySuite();
                        var dataSource = dataSourceBuilder.Build();
                        x.UseNpgsql(dataSource, y =>
                        {
                            y.Load(settings);
                            y.MigrationsHistoryTable("Template_migrations_history");
                        });
                        break;
                    }
                    case Database.MySql:
                        x.UseMySql(ServerVersion.AutoDetect(settings.ConnectionString), y =>
                        {
                            y.Load(settings);
                            y.MigrationsHistoryTable("Template_migrations_history");
                        });
                        break;
                    case Database.SQLServer:
                    case Database.Oracle:
                    case Database.MongoDB:
                    case Database.Redis:
                    case Database.Cassandra:
                    case Database.HBase:
                    case Database.Kingbase:
                    case Database.Dameng:
                    case Database.MariaDB:
                    case Database.SQLite:
                    case Database.Elasticsearch:
                    case Database.Snowflake:
                    case Database.Splunk:
                    case Database.DynamoDB:
                    case Database.Databricks:
                    case Database.Hive:
                    case Database.CosmosDB:
                    case Database.InfluxDB:
                    case Database.ClickHouse:
                    case Database.Presto:
                    case Database.Flink:
                    case Database.OpenSearch:
                    case Database.CouchDB:
                    case Database.Greenplum:
                    case Database.TimescaleDB:
                    case Database.TiDB:
                    case Database.DuckDB:
                    case Database.RocksDB:
                    case Database.DolphinDB:
                    case Database.RavenDB:
                    case Database.Druid:
                    case Database.TDengine:
                    case Database.LevelDB:
                    case Database.SpatiaLite:
                    case Database.OpenGauss:
                    case Database.HighGo:
                    case Database.OceanBase:
                    default:
                        throw new NotSupportedException("暂不支持该数据库类型：" + settings.DatabaseType);
                }
            });
            return builder;
        }

        /// <summary>
        ///
        /// </summary>
        /// <returns></returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="NotSupportedException"></exception>
        public WebApplicationBuilder AddCache()
        {
            builder.Services.AddMemoryCache();
            builder.Services.AddHybridCache();

            var settings = builder.Configuration.GetDbContextSettings<TemplateDbContext>();
            if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                throw new ArgumentException("DbContexts 配置缺失或不完整。");
            }

            var database = DatabaseUtils.Get(settings.DatabaseType);
            switch (database)
            {
                case Database.PostgreSQL:
                {
                    builder.Services.AddDistributedPostgresCache(options =>
                    {
                        options.ConnectionString = settings.ConnectionString;
                        options.SchemaName =
                            builder.Configuration.GetValue<string>("PostgresCache:SchemaName", "public");
                        options.TableName =
                            builder.Configuration.GetValue<string>("PostgresCache:TableName", "socodb_cache_entries");
                        options.CreateIfNotExists =
                            builder.Configuration.GetValue("PostgresCache:CreateIfNotExists", true);
                        options.UseWAL = builder.Configuration.GetValue("PostgresCache:UseWAL", false);

                        var expirationInterval =
                            builder.Configuration.GetValue<string>("PostgresCache:ExpiredItemsDeletionInterval");
                        if (!string.IsNullOrEmpty(expirationInterval) &&
                            TimeSpan.TryParse(expirationInterval, CultureInfo.InvariantCulture, out var interval))
                        {
                            options.ExpiredItemsDeletionInterval = interval;
                        }
                        else
                        {
                            options.ExpiredItemsDeletionInterval = TimeSpan.FromMinutes(30); // 定时清理过期缓存
                        }

                        var slidingExpiration =
                            builder.Configuration.GetValue<string>("PostgresCache:DefaultSlidingExpiration");
                        if (!string.IsNullOrEmpty(slidingExpiration) &&
                            TimeSpan.TryParse(slidingExpiration, CultureInfo.InvariantCulture, out var sliding))
                        {
                            options.DefaultSlidingExpiration = sliding;
                        }
                        else
                        {
                            options.DefaultSlidingExpiration = TimeSpan.FromMinutes(10);
                        }
                    });
                    break;
                }
                case Database.MySql:
                {
                    builder.Services.AddDistributedMySqlCache(options =>
                    {
                        if (!settings.ConnectionString.Contains("Allow User Variables=True"))
                        {
                            throw new ArgumentException(
                                "Allow User Variables=True is required in the connection string for MySQL distributed cache.");
                        }

                        options.ConnectionString = settings.ConnectionString;
                        options.SchemaName = ""; // MySQL 库名写在连接串，此处留空
                        options.TableName =
                            builder.Configuration.GetValue<string>("MySqlCache:TableName", "cache_entries");
                        var expirationInterval =
                            builder.Configuration.GetValue<string>("MySqlCache:ExpiredItemsDeletionInterval");
                        if (!string.IsNullOrEmpty(expirationInterval) &&
                            TimeSpan.TryParse(expirationInterval, CultureInfo.InvariantCulture, out var interval))
                        {
                            options.ExpiredItemsDeletionInterval = interval;
                        }
                        else
                        {
                            options.ExpiredItemsDeletionInterval = TimeSpan.FromMinutes(30); // 定时清理过期缓存
                        }

                        var slidingExpiration =
                            builder.Configuration.GetValue<string>("MySqlCache:DefaultSlidingExpiration");
                        if (!string.IsNullOrEmpty(slidingExpiration) &&
                            TimeSpan.TryParse(slidingExpiration, CultureInfo.InvariantCulture, out var sliding))
                        {
                            options.DefaultSlidingExpiration = sliding;
                        }
                        else
                        {
                            options.DefaultSlidingExpiration = TimeSpan.FromMinutes(10);
                        }

                        var createTableFormat =
                            // The index key prefix length limit is 767 bytes for InnoDB tables that use the REDUNDANT or COMPACT row format.
                            // That is why we are using 'CHARACTER SET ascii COLLATE ascii_bin' column and index
                            // https://dev.mysql.com/doc/refman/5.7/en/innodb-restrictions.html
                            // - Add collation to the key column to make it case-sensitive
                            "CREATE TABLE IF NOT EXISTS {0} (" +
                            "`Id` varchar(449) CHARACTER SET ascii COLLATE ascii_bin NOT NULL," +
                            "`AbsoluteExpiration` datetime(6) DEFAULT NULL," +
                            "`ExpiresAtTime` datetime(6) NOT NULL," +
                            "`SlidingExpirationInSeconds` bigint(20) DEFAULT NULL," +
                            "`Value` longblob NOT NULL," +
                            "PRIMARY KEY(`Id`)," +
                            "KEY `Index_ExpiresAtTime` (`ExpiresAtTime`)" +
                            ")";

                        var builder2 = new MySqlConnectionStringBuilder(settings.ConnectionString);
                        var databaseName = string.IsNullOrEmpty(options.SchemaName)
                            ? builder2.Database
                            : options.SchemaName;
                        var tableNameWithDatabase = string.Format("{0}{1}",
                            string.IsNullOrEmpty(databaseName) ? "" : DelimitMySqlIdentifier(databaseName) + '.',
                            DelimitMySqlIdentifier(options.TableName)
                        );
                        var createTable = string.Format(createTableFormat, tableNameWithDatabase);
                        using var conn = new MySqlConnection(settings.ConnectionString);
                        conn.Execute(createTable);
                    });
                    break;
                }
                default:
                    throw new NotSupportedException("暂不支持该数据库类型：" + settings.DatabaseType);
            }

            return builder;
        }

        /// <summary>
        ///
        /// </summary>
        /// <returns></returns>
        public WebApplicationBuilder AddSerilog()
        {
            if (File.Exists("serilog.json"))
            {
                builder.Configuration.AddJsonFile("serilog.json", optional: true, reloadOnChange: true);
            }

            var serilogSection = builder.Configuration.GetSection("Serilog");
            if (serilogSection.GetChildren().Any())
            {
                Log.Logger = new LoggerConfiguration().ReadFrom
                    .Configuration(builder.Configuration)
                    // .Enrich.With(new SocoDBLogEventEnricher())
                    .CreateLogger();
            }
            else
            {
                var logPath = builder.Configuration["LOG_PATH"] ?? builder.Configuration["LOGPATH"];
                if (string.IsNullOrEmpty(logPath))
                {
                    logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs/log.txt");
                }

                Log.Logger = new LoggerConfiguration()
                    .MinimumLevel.Information()
                    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                    .MinimumLevel.Override("MicroserviceFramework.Mediator", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .Enrich.WithThreadId()
                    .Enrich.WithMachineName()
                    // .Enrich.With(new SocoDBLogEventEnricher())
                    .WriteTo.Console()
                    .WriteTo.Async(x => x.File(logPath, rollingInterval: RollingInterval.Day))
                    .CreateLogger();
            }

            return builder;
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="apiName"></param>
        /// <returns></returns>
        public string[] AddAuthentication(string apiName)
        {
            var authenticationSchemeValue = builder.Configuration["AuthenticationSchemes"] ??
                                            "JwtBearer";
            var authenticationSchemes = authenticationSchemeValue.Split(',',
                StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToArray();

            // 验证
            var authenticationBuilder = builder.Services.AddAuthentication();
            var activeAuthenticationSchemes = new HashSet<string>();
            // if (authenticationSchemes.Contains("GatewayBearer", StringComparer.OrdinalIgnoreCase))
            // {
            // Log.Logger.Information("Adding GatewayJwtBearer authentication");
            // builder.Services.Configure<GatewayJwtBearerOptions>(builder.Configuration.GetSection("GatewayBearer"));
            // authenticationBuilder
            //     .AddScheme<GatewayJwtBearerOptions, GatewayJwtBearerHandler>("GatewayBearer",
            //         o => { o.Audience = apiName; });
            // activeAuthenticationSchemes.Add("GatewayBearer");
            // }

            // JwtBearer Authentication
            if (authenticationSchemes.Contains("JwtBearer", StringComparer.OrdinalIgnoreCase))
            {
                // Log.Logger.Information("Adding JwtBearer authentication");
                authenticationBuilder.AddJwtBearerAuthentication(builder.Configuration, apiName,
                    builder.Environment);
                activeAuthenticationSchemes.Add("JwtBearer");
            }

            // OpenApi Authentication
            // if (authenticationSchemes.Contains("OpenApi", StringComparer.OrdinalIgnoreCase))
            // {
            //     Log.Logger.Information("Adding OpenApi authentication");
            //     builder.Services.Configure<OpenApiAuthOptions>(builder.Configuration.GetSection("OpenApi"));
            //     authenticationBuilder.AddScheme<OpenApiAuthOptions, OpenApiAuthHandler>("OpenApi", _ => { });
            //     activeAuthenticationSchemes.Add("OpenApi");
            // }

            authenticationBuilder.AddDapr();
            activeAuthenticationSchemes.Add("Dapr");

            if (activeAuthenticationSchemes.Count == authenticationSchemes.Length)
            {
                return activeAuthenticationSchemes.ToArray();
            }

            // var unsupportedSchemes =
            //     authenticationSchemes.Except(activeAuthenticationSchemes, StringComparer.OrdinalIgnoreCase);
            //
            // Log.Logger.Warning("Unsupported authentication schemes: {UnsupportedSchemes}",
            //     string.Join(", ", unsupportedSchemes));

            return activeAuthenticationSchemes.ToArray();
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="serviceName"></param>
        /// <returns></returns>
        public WebApplicationBuilder AddOtel(string serviceName)
        {
            var otelEndpoint = builder.Configuration["OpenTelemetry:Endpoint"];
            if (!string.IsNullOrEmpty(otelEndpoint))
            {
                var apiKey = builder.Configuration["OpenTelemetry:ApiKey"];
                var authorization = string.IsNullOrEmpty(apiKey) ? null : $"Authorization={apiKey}";
                var samplerProbability = builder.Configuration.GetSection("OpenTelemetry")
                    .GetValue<double?>("SamplerProbability") ?? 0.5;
                var instanceId =
                    $"${Environment.GetEnvironmentVariable("DAPR_HOST_IP") ?? Environment.GetEnvironmentVariable("HOST_IP")}:{Environment.GetEnvironmentVariable("DAPR_HTTP_PORT")}";
                instanceId = string.IsNullOrWhiteSpace(instanceId) ? null : $"{serviceName}-{instanceId}";
                var @namespace = builder.Configuration["OpenTelemetry:Namespace"];
                // 2. 添加 OpenTelemetry 服务
                builder.Services.AddOpenTelemetry()
                    // 配置资源，让所有信号（Trace/Metrics/Logs）共享
                    .ConfigureResource(configure =>
                    {
                        configure.AddService(
                                serviceName: serviceName, // 替换为你的服务名
                                serviceVersion: "1.0.0", serviceInstanceId: instanceId, serviceNamespace: @namespace,
                                autoGenerateServiceInstanceId: true)
                            .AddAttributes(new Dictionary<string, object>
                            {
                                ["deployment.environment"] = builder.Environment.EnvironmentName
                            });
                    })
                    // 🔍 追踪（Traces）配置
                    .WithTracing(tracing => tracing
                        .AddAspNetCoreInstrumentation(options =>
                        {
                            options.RecordException = true; // 记录请求异常
                            // 过滤健康检查等端点
                            options.Filter = context => !context.Request.Path.StartsWithSegments("/health");
                        })
                        .AddHttpClientInstrumentation() // 追踪 HttpClient 调用
                        .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(samplerProbability))) // 采样率
                        .AddOtlpExporter(options =>
                        {
                            options.Endpoint = new Uri(otelEndpoint);
                            options.ExportProcessorType = ExportProcessorType.Batch; // 批量导出提升性能
                            // 👇 关键：添加 Authorization Header
                            options.Headers = authorization;
                            options.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                        }))
                    // 📊 指标（Metrics）配置
                    .WithMetrics(metrics => metrics
                        .AddAspNetCoreInstrumentation() // ASP.NET Core 内置指标
                        .AddRuntimeInstrumentation() // 运行时指标（CPU、内存、GC）
                        .AddMeter("Microsoft.AspNetCore.Hosting") // Kestrel 指标
                        .AddMeter("Microsoft.AspNetCore.Server.Kestrel")
                        .AddOtlpExporter(options =>
                        {
                            options.Endpoint = new Uri(otelEndpoint);
                            options.ExportProcessorType = ExportProcessorType.Batch; // 批量导出提升性能
                            // 👇 关键：添加 Authorization Header
                            options.Headers = authorization;
                            options.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                        }))
                    // 📝 日志（Logs）配置
                    // 统一由 Serilog 管理
                    // .WithLogging(
                    //     logging =>
                    //     {
                    //         logging.AddOtlpExporter(options =>
                    //         {
                    //             options.Endpoint = new Uri(otlpEndpoint);
                    //             // 👇 关键：添加 Authorization Header
                    //             options.Headers = authorization;
                    //         });
                    //     },
                    //     configure =>
                    //     {
                    //         configure.IncludeFormattedMessage = true;
                    //         configure.IncludeScopes = true;
                    //         configure.SetResourceBuilder(appResourceBuilder);
                    //         configure.AddProcessor(new LogRecordProcessor());
                    //     })
                    ;
            }

            return builder;
        }

        private static string DelimitMySqlIdentifier(string identifier)
        {
            return $"`{identifier}`";
        }
    }
}
