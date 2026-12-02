using System.IO.Ports;
using System.Text;
using System.Threading.Channels;

public class RadioService : BackgroundService
{
    private readonly SerialPort _port;
    private readonly DisplayUpdateDetector _detector = new();
    private readonly Channel<(byte Code, bool IsPress)> _commandQueue =
        Channel.CreateBounded<(byte, bool)>(new BoundedChannelOptions(10)
        {
            SingleReader = true,
            SingleWriter = false
        });

    // Событие для уведомления ВК-бота при обновлении экрана или индикаторов
    public event Action<(string, Indicators)>? ScreenChanged;

    public RadioService(IConfiguration config)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        string portName = config.GetValue<string>("SerialPort") ?? "COM1";
        _port = new SerialPort(portName, 9600, Parity.None, 8, StopBits.One);

        _detector.DisplayUpdated += (_, _) => NotifyScreenChanged();
        _detector.IndicatorsUpdated += (_, _) => NotifyScreenChanged();

        _port.DataReceived += (_, _) =>
        {
            try
            {
                while (_port.IsOpen && _port.BytesToRead > 0)
                {
                    int b = _port.ReadByte();
                    if (b == -1) break;
                    _detector.AddByte((byte)b);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[COM] Ошибка чтения: {ex.Message}");
            }
        };
    }

    // Формируем красивую строку экрана + активных индикаторов для табло в ВК
    public string GetFormattedDisplay()
    {
        string rows = _detector.DisplayRows != null && _detector.DisplayRows.Any()
            ? string.Join(" | ", _detector.DisplayRows.Where(r => !string.IsNullOrWhiteSpace(r.Value)).Select(x => x.Value))
            : "Нет данных с экрана";

        return rows;
    }

    // Короткое нажатие кнопки (нажать -> пауза 150 мс -> отпустить)
    public async Task ClickButtonAsync(byte code, CancellationToken ct = default)
    {
        await _commandQueue.Writer.WriteAsync((code, true), ct);
        await _commandQueue.Writer.WriteAsync((code, false), ct);
    }

    // Зажатие кнопки (для PTT)
    public ValueTask PressButtonAsync(byte code, CancellationToken ct = default) =>
        _commandQueue.Writer.WriteAsync((code, true), ct);

    // Отпускание кнопки (для PTT)
    public ValueTask ReleaseButtonAsync(byte code, CancellationToken ct = default) =>
        _commandQueue.Writer.WriteAsync((code, false), ct);

    private void NotifyScreenChanged()
    {
        ScreenChanged?.Invoke((GetFormattedDisplay(), this._detector.Indicators));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _port.Open();
            Console.WriteLine($"[COM] Порт {_port.PortName} открыт. Можно включать Motorola GM360.");

            while (!stoppingToken.IsCancellationRequested)
            {
                var (code, isPress) = await _commandQueue.Reader.ReadAsync(stoppingToken);

                if (_port.IsOpen)
                {
                    Console.WriteLine($"SEND_GM=>[{code}]:{isPress}");
                    // Точный формат пакета из оригинального MotoRoller:
                    // 0xf4, 0x24, код_кнопки, (0x01 = нажата / 0x00 = отпущена), 0x00
                    byte state = isPress ? (byte)0x01 : (byte)0x00;
                    _port.SendBytes(0xf4, 0x24, code, state, 0x00);
                    new ManualResetEvent(false).WaitOne(500);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[COM] Критическая ошибка порта {_port.PortName}: {ex.Message}");
        }
        finally
        {
            if (_port.IsOpen)
            {
                // На всякий случай отпускаем PTT при закрытии программы
                try { _port.SendBytes(0xf4, 0x24, 0x00, 0x00, 0x00); } catch { }
                _port.Close();
            }
        }
    }
}

