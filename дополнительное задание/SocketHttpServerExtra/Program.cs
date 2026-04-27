using System.IO.Ports;
using System.Text;
using System.Text.Json;

var app = new ExtraTaskConsole();
app.Run();

sealed class ExtraTaskConsole
{
    public void Run()
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("=== 8.3.3 COM facade menu ===");
            Console.WriteLine("1. Показать доступные COM порты");
            Console.WriteLine("2. Отправить JSON в COM порт (через фасад)");
            Console.WriteLine("3. Запустить тестирование фасада");
            Console.WriteLine("0. Выход");
            Console.Write("Выберите пункт: ");
            var choice = Console.ReadLine()?.Trim();

            switch (choice)
            {
                case "1":
                    PrintPorts();
                    break;
                case "2":
                    SendToCom();
                    break;
                case "3":
                    RunTests();
                    break;
                case "0":
                    return;
                default:
                    Console.WriteLine("Неизвестный пункт меню.");
                    break;
            }
        }
    }

    private static void PrintPorts()
    {
        var ports = SerialPort.GetPortNames().OrderBy(x => x).ToArray();
        if (ports.Length == 0)
        {
            Console.WriteLine("COM-порты не найдены.");
            return;
        }

        Console.WriteLine("Доступные порты: " + string.Join(", ", ports));
    }

    private static void SendToCom()
    {
        Console.Write("Введите имя COM-порта (например COM3): ");
        var portName = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(portName))
        {
            Console.WriteLine("Порт не указан.");
            return;
        }

        Console.Write("Введите baud rate (по умолчанию 9600): ");
        var baudRaw = Console.ReadLine()?.Trim();
        var baud = int.TryParse(baudRaw, out var parsed) ? parsed : 9600;

        Console.Write("Введите тестовый текст: ");
        var text = Console.ReadLine() ?? "test";

        var payload = new
        {
            source = "SocketHttpServerExtra",
            timestamp = DateTime.UtcNow,
            message = text
        };

        var facade = new ComOutputFacade(new RealSerialPortFactory());
        try
        {
            facade.SendJson(portName, baud, payload);
            Console.WriteLine($"Данные отправлены в {portName}.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка отправки в COM: {ex.Message}");
        }
    }

    private static void RunTests()
    {
        var tests = new FacadeTests();
        var result = tests.RunAll();
        Console.WriteLine($"Тестов: {result.Total}, прошло: {result.Passed}, ошибок: {result.Failed}");
        foreach (var error in result.Errors)
        {
            Console.WriteLine("- " + error);
        }
    }
}

interface IComOutputFacade
{
    void SendText(string portName, int baudRate, string text);
    void SendJson(string portName, int baudRate, object payload);
}

sealed class ComOutputFacade : IComOutputFacade
{
    private readonly ISerialPortFactory factory;

    public ComOutputFacade(ISerialPortFactory factory)
    {
        this.factory = factory;
    }

    public void SendText(string portName, int baudRate, string text)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("Port is required.", nameof(portName));
        }

        using var port = factory.Create(portName, baudRate);
        port.Open();
        port.WriteLine(text);
    }

    public void SendJson(string portName, int baudRate, object payload)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false });
        SendText(portName, baudRate, json);
    }
}

interface ISerialPortFactory
{
    ISerialPortAdapter Create(string portName, int baudRate);
}

interface ISerialPortAdapter : IDisposable
{
    void Open();
    void WriteLine(string text);
}

sealed class RealSerialPortFactory : ISerialPortFactory
{
    public ISerialPortAdapter Create(string portName, int baudRate)
    {
        return new SerialPortAdapter(portName, baudRate);
    }
}

sealed class SerialPortAdapter : ISerialPortAdapter
{
    private readonly SerialPort port;

    public SerialPortAdapter(string portName, int baudRate)
    {
        port = new SerialPort(portName, baudRate)
        {
            Encoding = Encoding.UTF8,
            NewLine = "\n",
            ReadTimeout = 1000,
            WriteTimeout = 1000
        };
    }

    public void Open() => port.Open();
    public void WriteLine(string text) => port.WriteLine(text);
    public void Dispose() => port.Dispose();
}

sealed class FacadeTests
{
    public TestResult RunAll()
    {
        var result = new TestResult();
        Run(result, "SendText writes message to adapter", TestSendTextWritesMessage);
        Run(result, "SendJson writes json payload", TestSendJsonWritesJson);
        Run(result, "SendText throws on empty port name", TestEmptyPortNameThrows);
        return result;
    }

    private static void Run(TestResult result, string name, Action test)
    {
        result.Total++;
        try
        {
            test();
            result.Passed++;
        }
        catch (Exception ex)
        {
            result.Failed++;
            result.Errors.Add($"{name}: {ex.Message}");
        }
    }

    private static void TestSendTextWritesMessage()
    {
        var factory = new FakeSerialPortFactory();
        var facade = new ComOutputFacade(factory);
        facade.SendText("COM_TEST", 9600, "ping");
        Ensure(factory.LastPort is not null, "Port instance was not created.");
        Ensure(factory.LastPort!.IsOpen, "Port was not opened.");
        Ensure(factory.LastPort!.LastMessage == "ping", "Message mismatch.");
    }

    private static void TestSendJsonWritesJson()
    {
        var factory = new FakeSerialPortFactory();
        var facade = new ComOutputFacade(factory);
        facade.SendJson("COM_TEST", 9600, new { value = 7 });
        var msg = factory.LastPort?.LastMessage ?? "";
        Ensure(msg.Contains("\"value\":7", StringComparison.Ordinal), "JSON payload not sent.");
    }

    private static void TestEmptyPortNameThrows()
    {
        var factory = new FakeSerialPortFactory();
        var facade = new ComOutputFacade(factory);
        try
        {
            facade.SendText("", 9600, "x");
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new Exception("Expected ArgumentException.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}

sealed class TestResult
{
    public int Total { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }
    public List<string> Errors { get; } = new();
}

sealed class FakeSerialPortFactory : ISerialPortFactory
{
    public FakeSerialPortAdapter? LastPort { get; private set; }

    public ISerialPortAdapter Create(string portName, int baudRate)
    {
        LastPort = new FakeSerialPortAdapter(portName, baudRate);
        return LastPort;
    }
}

sealed class FakeSerialPortAdapter : ISerialPortAdapter
{
    public FakeSerialPortAdapter(string portName, int baudRate)
    {
        PortName = portName;
        BaudRate = baudRate;
    }

    public string PortName { get; }
    public int BaudRate { get; }
    public bool IsOpen { get; private set; }
    public string? LastMessage { get; private set; }

    public void Open()
    {
        IsOpen = true;
    }

    public void WriteLine(string text)
    {
        LastMessage = text;
    }

    public void Dispose()
    {
    }
}
