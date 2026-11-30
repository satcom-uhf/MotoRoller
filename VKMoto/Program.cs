
var builder = Host.CreateApplicationBuilder(args);
builder.Services.Configure<VkBotOptions>(builder.Configuration.GetSection("VkBot"));
builder.Services.AddSingleton<VkBotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<VkBotService>());

var host = builder.Build();
host.Run();
