using OracleSessionHistory.Batch;
using OracleSessionHistory.Core;
using OracleSessionHistory.Core.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
// Warning 以上のログを履歴 DB にも保存する（画面の「ログ」）
builder.AddDbLogging();
// Windows サービスとして登録した場合にも動作するようにする
builder.Services.AddWindowsService(o => o.ServiceName = "OracleSessionHistory.Batch");

builder.Services.Configure<CollectorOptions>(builder.Configuration.GetSection("Collector"));
builder.Services.Configure<NotificationOptions>(builder.Configuration.GetSection("Notification"));
builder.Services.AddOracleSessionHistoryCore(builder.Configuration);
builder.Services.AddHostedService<CollectorHost>();
builder.Services.AddHostedService<ProcessInfoCollector>();
builder.Services.AddHostedService<UserNameCollector>();
builder.Services.AddHostedService<NotificationCollector>();

var host = builder.Build();
host.Run();
