var builder = Host.CreateApplicationBuilder(args);

// 1. Загружаем настройки секции "VkBot" из appsettings.json
builder.Services.Configure<VkBotOptions>(builder.Configuration.GetSection("VkBot"));

// 2. Регистрируем сервис COM-порта и сервис ВК-бота как Singleton + HostedService
builder.Services.AddSingleton<RadioService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RadioService>());

builder.Services.AddSingleton<VkBotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<VkBotService>());

var host = builder.Build();

// Связываем обновление экрана рации с автообновлением сообщения в ВК
var radio = host.Services.GetRequiredService<RadioService>();
var vkBot = host.Services.GetRequiredService<VkBotService>();
radio.ScreenChanged += x => vkBot.OnRadioDisplayUpdated(x.Item1, x.Item2);

await host.RunAsync();