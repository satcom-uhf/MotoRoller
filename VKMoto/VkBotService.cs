using Microsoft.Extensions.Options;
using System.Text.Json;
using VkNet;
using VkNet.Enums.StringEnums;
using VkNet.Model;
public class VkBotService : BackgroundService
{
    private readonly VkBotOptions _options;

    public VkBotService(IOptions<VkBotOptions> options)
    {
        _options = options.Value;
    }

    // =========================================================================
    // 2. КОДЫ КНОПОК MOTOROLA GM360 / CDM1550 (шина BUS+)
    // =========================================================================
    private readonly Dictionary<string, byte> _buttons = new()
    {
        ["ptt"] = 0x00,
        ["right"] = 0x02,
        ["left"] = 0x03,
        ["up"] = 0x04,
        ["down"] = 0x05,
        ["ok"] = 0x06,
        ["exit"] = 0x07,
        ["p1"] = 0x08,
        ["p2"] = 0x09,
        ["p3"] = 0x0a
    };
    private VkApi? _api;
    private string _currentScreen = "Ожидание данных от GM360...";
    private string _lastStatusInfo = "Готов к работе";
    private CancellationTokenSource? _screenDebounceCts;
    private bool _isTxActive = false;
    private long? _lastPanelMessageId = null;
    private CancellationTokenSource? _pttSafetyCts;
    private readonly Lock _serialLock = new();

    public void OnRadioDisplayUpdated(string newScreenText)
    {
        // Если текст на экране фактически не изменился — не дёргаем VK API лишний раз
        if (_currentScreen == newScreenText)
            return;

        _currentScreen = newScreenText;

        // Отменяем предыдущий запланированный апдейт (дебаунсинг 250 мс)
        _screenDebounceCts?.Cancel();
        _screenDebounceCts?.Dispose();
        _screenDebounceCts = new CancellationTokenSource();
        var token = _screenDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // Ждём 250 мс, пока станция дошлёт все символы строки по шине BUS+
                await Task.Delay(250, token);

                if (!token.IsCancellationRequested)
                {
                    await RefreshPanelAsync("🔄 Обновлено станцией");
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private async Task RefreshPanelAsync(string statusInfo)
    {
        _lastStatusInfo = statusInfo;

        if (_api == null || !_lastPanelMessageId.HasValue)
            return;

        long targetUserId = _options.AllowedUsers[0]; // Ваш ID из белого списка

        try
        {
            await _api.Messages.EditAsync(new MessageEditParams
            {
                PeerId = targetUserId,
                ConversationMessageId = _lastPanelMessageId.Value,
                Message = FormatPanelText(_lastStatusInfo, _currentScreen),
                Keyboard = BuildInlineKeyboard()
            });
        }
        catch (Exception ex)
        {
            // Игнорируем ошибку VK "message was not modified", если текст совпал
            Console.WriteLine($"[VK Bot] Не удалось обновить табло: {ex.Message}");
        }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var api = new VkApi();
        await api.AuthorizeAsync(new ApiAuthParams { AccessToken = _options.Token }, stoppingToken);

        Console.WriteLine("[VK Bot] Авторизация успешна. Запуск LongPoll...");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var s = await api.Groups.GetLongPollServerAsync(_options.GroupId, stoppingToken);

                while (!stoppingToken.IsCancellationRequested)
                {
                    var poll = await api.Groups.GetBotsLongPollHistoryAsync(new BotsLongPollHistoryParams
                    {
                        Server = s.Server,
                        Key = s.Key,
                        Ts = s.Ts,
                        Wait = 25
                    }, stoppingToken);

                    if (poll?.Updates == null) continue;
                    s.Ts = poll.Ts;

                    foreach (var update in poll.Updates)
                    {
                        if (update.Instance is MessageNew msgNew)
                        {
                            var userId = msgNew.Message.FromId ?? 0;
                            if (!_options.AllowedUsers.Contains(userId)) continue;

                            await SendNewControlPanelAsync(api, userId, stoppingToken);
                        }
                        else if (update.Instance is MessageEvent msgEvent)
                        {
                            var userId = msgEvent.UserId ?? 0;
                            if (!_options.AllowedUsers.Contains(userId)) continue;

                            // Гасим спиннер загрузки на нажатой кнопке в ВК
                            await api.Messages.SendMessageEventAnswerAsync(
                                eventId: msgEvent.EventId,
                                userId: userId,
                                peerId: msgEvent.PeerId ?? userId,
                                token: stoppingToken
                            );

                            // Достаём чистое имя команды из JSON вида {"cmd":"up"}
                            string cmd = ExtractCommand(msgEvent.Payload);
                            await HandleInlineButtonAsync(api, userId, msgEvent.ConversationMessageId, cmd, stoppingToken);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[VK Bot] Сбой связи с ВК: {ex.Message}. Переподключение через 5 сек...");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }
    private string ExtractCommand(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("cmd", out var cmdProp))
            {
                return cmdProp.GetString()?.Trim().ToLower() ?? string.Empty;
            }
        }
        catch
        {
            // На случай, если прилетела не JSON-строка, а обычный текст
        }

        return payload.Replace("\"", "").Trim().ToLower();
    }
    private async Task SendNewControlPanelAsync(VkApi api, long userId, CancellationToken ct)
    {
        // 1. Стираем старую нижнюю клавиатуру пустым массивом кнопок
        await api.Messages.SendAsync(new MessagesSendParams
        {
            UserId = userId,
            Message = "🧹 Сброс старой клавиатуры...",
            Keyboard = new MessageKeyboard
            {
                Inline = false,
                Buttons = Array.Empty<MessageKeyboardButton[]>()
            },
            RandomId = Random.Shared.NextInt64()
        }, ct);

        string screen = "Z1 CH01 SATCOM"; // TODO: Подставьте текст дисплея из MotoRoller
        string text = FormatPanelText("Пульт активирован", screen);

        var sent = await api.Messages.SendToUserIdsAsync(new MessagesSendParams
        {
            UserIds = new[] { userId },
            Message = text,
            Keyboard = BuildInlineKeyboard(),
            RandomId = Random.Shared.NextInt64()
        }, ct);

        _lastPanelMessageId = sent.FirstOrDefault()?.ConversationMessageId;
    }

    private async Task HandleInlineButtonAsync(VkApi api, long userId, long? convMsgId, string cmd, CancellationToken ct)
    {
        if (convMsgId.HasValue)
            _lastPanelMessageId = convMsgId.Value;

        string statusLine;

        if (cmd == "ptt")
        {
            _isTxActive = !_isTxActive;

            if (_isTxActive)
            {
                lock (_serialLock)
                {
                    // TODO: _radio.PressButton(_buttons["ptt"]);
                }
                // Передаём точный ID сообщения прямо в таймер!
                StartPttSafetyTimer(api, userId, _lastPanelMessageId);
                statusLine = "🔴 ПЕРЕДАЧА ВКЛЮЧЕНА (автосброс 30 сек)";
            }
            else
            {
                StopPttSafetyTimer();
                lock (_serialLock)
                {
                    // TODO: _radio.ReleaseButton(_buttons["ptt"]);
                }
                statusLine = "🟢 Передача выключена (RX)";
            }
        }
        else if (_buttons.TryGetValue(cmd, out byte buttonCode))
        {
            lock (_serialLock)
            {
                // TODO: _radio.ClickButton(buttonCode);
            }

            await Task.Delay(200, ct);
            statusLine = $"Нажато: [{cmd.ToUpper()}]";
        }
        else
        {
            statusLine = "Готов к работе";
        }

        string screen = "Z1 CH01 SATCOM"; // TODO: Подставьте реальный текст экрана из MotoRoller
        string updatedText = FormatPanelText(statusLine, screen);

        long? targetMsgId = convMsgId ?? _lastPanelMessageId;

        if (targetMsgId.HasValue)
        {
            try
            {
                await api.Messages.EditAsync(new MessageEditParams
                {
                    PeerId = userId,
                    ConversationMessageId = targetMsgId.Value,
                    Message = updatedText,
                    Keyboard = BuildInlineKeyboard()
                }, ct);
                return;
            }
            catch
            {
            }
        }

        await SendNewControlPanelAsync(api, userId, ct);
    }

    private string FormatPanelText(string actionInfo, string displayText)
    {
        string mode = _isTxActive ? "🔴 TX (ПЕРЕДАЧА)" : "🟢 RX (ПРИЁМ)";
        return $"📡 Motorola GM360\n" +
               $"📟 Экран: [ {displayText} ]\n" +
               $"Режим: {mode}\n" +
               $"Статус: {actionInfo}";
    }

    // =========================================================================
    // 3. INLINE-КЛАВИАТУРА (10 кнопок в 4 компактных ряда)
    // =========================================================================


    private MessageKeyboard BuildInlineKeyboard()
    {
        MessageKeyboardButton Btn(string label, string cmd, KeyboardButtonColor color) => new()
        {
            Color = color,
            Action = new MessageKeyboardButtonAction
            {
                Type = KeyboardButtonActionType.Callback,
                Label = label,
                Payload = $"{{\"cmd\":\"{cmd}\"}}"
            }
        };

        return new MessageKeyboard
        {
            Inline = true,
            Buttons = new[]
            {
            // Ряд 1: 4 стрелки навигации
            new[]
            {
                Btn("◀️", "left", KeyboardButtonColor.Default),
                Btn("🔼", "up", KeyboardButtonColor.Primary),
                Btn("🔽", "down", KeyboardButtonColor.Primary),
                Btn("▶️", "right", KeyboardButtonColor.Default)
            },
            // Ряд 2: ОК и Отмена (Exit)
            new[]
            {
                Btn("✅ OK", "ok", KeyboardButtonColor.Positive),
                Btn("❌ Отмена", "exit", KeyboardButtonColor.Negative)
            },
            // Ряд 3: Программируемые P1, P2, P3
            new[]
            {
                Btn("P1", "p1", KeyboardButtonColor.Default),
                Btn("P2", "p2", KeyboardButtonColor.Default),
                Btn("P3", "p3", KeyboardButtonColor.Default)
            },
            // Ряд 4: Кнопка передачи PTT
            new[]
            {
                Btn(
                    _isTxActive ? "🟢 ВЫКЛЮЧИТЬ PTT (TX)" : "🔴 НАЖАТЬ PTT",
                    "ptt",
                    _isTxActive ? KeyboardButtonColor.Positive : KeyboardButtonColor.Negative
                )
            }
        }
        };
    }

    // =========================================================================
    // 4. ЗАЩИТНЫЙ ТАЙМЕР PTT (30 сек)
    // =========================================================================
    private void StartPttSafetyTimer(VkApi api, long userId, long? msgId)
    {
        StopPttSafetyTimer();
        _pttSafetyCts = new CancellationTokenSource();
        var token = _pttSafetyCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                if (_isTxActive && !token.IsCancellationRequested)
                {
                    _isTxActive = false;
                    lock (_serialLock)
                    {
                        // TODO: _radio.ReleaseButton(_buttons["ptt"]);
                    }

                    string screen = "Z1 CH01 SATCOM"; // TODO: Подставьте реальный экран
                    string text = FormatPanelText("⚠️ PTT сброшен по таймеру (30 сек)", screen);

                    if (msgId.HasValue)
                    {
                        await api.Messages.EditAsync(new MessageEditParams
                        {
                            PeerId = userId,
                            ConversationMessageId = msgId.Value,
                            Message = text,
                            Keyboard = BuildInlineKeyboard()
                        });
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[VK Bot] Ошибка обновления кнопки после таймера PTT: {ex.Message}");
            }
        }, token);
    }

    private void StopPttSafetyTimer()
    {
        if (_pttSafetyCts != null)
        {
            _pttSafetyCts.Cancel();
            _pttSafetyCts.Dispose();
            _pttSafetyCts = null;
        }
    }
}

