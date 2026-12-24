using Microsoft.AspNetCore.Diagnostics;
using Prometheus;
using System.Text.Json.Serialization;
using WalletServer.Controllers;
using WalletServer.Helpers;
using Microsoft.Extensions.Options;
using static System.Net.Mime.MediaTypeNames;

var metricServer = new KestrelMetricServer(port: 5888);
metricServer.Start();

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AotJsonContext.Default));
builder.Services.AddTransient<WalletController>();
builder.Services.AddTransient<MiscController>();

// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
#if DEBUG
builder.Services.AddSwaggerGen(options =>
    options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, "WalletServer.xml")));
#endif
builder.Services.AddMemoryCache();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(builder =>
    {
        builder
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowAnyOrigin();
    });
});
builder.Services.Configure<AppSettings>(builder.Configuration.GetSection(nameof(AppSettings)));
builder.Services.AddSingleton<FilePushLog>();
builder.Services.AddSingleton<PriceCacheService>();
builder.Services.AddSingleton<ChiaCoinStore>();
builder.Services.AddSingleton<ChainPointCache>();
builder.Services.AddSingleton<CoinSnapshotCache>();
builder.Services.AddSingleton<ChiaRpcClient>();
builder.Services.AddSingleton<ChiaWalletData>();
builder.Services.AddSingleton<BlockNoticeService>();
builder.Services.AddHostedService(services => services.GetRequiredService<BlockNoticeService>());
builder.Services.AddSingleton<MempoolObserver>();
builder.Services.AddSingleton<ChainChangeCache>();
builder.Services.AddSingleton<IWalletNotifications, WalletNotifications>();
builder.Services.AddHostedService(services => services.GetRequiredService<MempoolObserver>());
builder.Services.AddSingleton<OnlineCounter>();

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
});


var app = builder.Build();

#if DEBUG
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
#endif

// Configure the HTTP request pipeline.
app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20),
    KeepAliveTimeout = TimeSpan.FromSeconds(20) });

ApiEndpoints.Map(app);
app.UseHttpMetrics();

app.UseResponseCompression();

var logger = app.Services.GetRequiredService<ILogger<Program>>();

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = Text.Plain;

        await context.Response.WriteAsync("Server internal error.");

        var exHandler = context.Features.Get<IExceptionHandlerPathFeature>();

        if (exHandler?.Error is BadHttpRequestException bex)
        {
            logger.LogWarning($"Bad request received: {bex.Message}");
        }
        else
        {
            logger.LogError(exHandler?.Error, $"Unhandled exception for {exHandler?.Path}");
        }
    });
});

app.Run();
