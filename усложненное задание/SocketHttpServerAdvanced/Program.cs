using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

var baseDir = ResolveWorkDirectory();
var appSettingsPath = Path.Combine(baseDir, "appsettings.json");
var settings = ServerSettings.Load(appSettingsPath);
Directory.CreateDirectory(Path.Combine(baseDir, settings.BinaryRoot));

var db = new SqlDataService(settings.ConnectionString);
var registry = new ReflectionRegistry(db, baseDir, settings.BinaryRoot);
var menu = new ConsoleMenu(baseDir, settings, registry);
menu.Run();

static string ResolveWorkDirectory()
{
    var current = Environment.CurrentDirectory;
    if (File.Exists(Path.Combine(current, "appsettings.json")))
    {
        return current;
    }

    var probe = new DirectoryInfo(AppContext.BaseDirectory);
    while (probe is not null)
    {
        if (File.Exists(Path.Combine(probe.FullName, "SocketHttpServerAdvanced.csproj")))
        {
            return probe.FullName;
        }

        probe = probe.Parent;
    }

    return AppContext.BaseDirectory;
}

sealed class ConsoleMenu
{
    private readonly string baseDir;
    private readonly ServerSettings settings;
    private readonly ReflectionRegistry registry;

    public ConsoleMenu(string baseDir, ServerSettings settings, ReflectionRegistry registry)
    {
        this.baseDir = baseDir;
        this.settings = settings;
        this.registry = registry;
    }

    public void Run()
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("=== SocketHttpServerAdvanced menu ===");
            Console.WriteLine("1. Получить список всех маршрутов");
            Console.WriteLine("2. Запустить сервер");
            Console.WriteLine("3. Создать новый контроллер");
            Console.WriteLine("0. Выход");
            Console.Write("Выберите пункт: ");
            var choice = Console.ReadLine()?.Trim();

            switch (choice)
            {
                case "1":
                    PrintAutoDocumentation();
                    break;
                case "2":
                    StartServer();
                    return;
                case "3":
                    CreateControllerTemplate();
                    break;
                case "0":
                    return;
                default:
                    Console.WriteLine("Неизвестный пункт меню.");
                    break;
            }
        }
    }

    private void PrintAutoDocumentation()
    {
        var docs = registry.GenerateDocumentation();
        Console.WriteLine();
        Console.WriteLine("=== Авто-документация маршрутов ===");
        Console.WriteLine(JsonSerializer.Serialize(docs, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void StartServer()
    {
        var server = new SocketHttpServer(IPAddress.Parse(settings.Host), settings.Port, registry);
        Console.WriteLine($"Server started at http://{settings.Host}:{settings.Port}");
        Console.WriteLine("Stop with Ctrl+C");
        server.Start();
    }

    private void CreateControllerTemplate()
    {
        Console.Write("Введите имя контроллера (без суффикса Controller): ");
        var rawName = Console.ReadLine()?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(rawName, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            Console.WriteLine("Некорректное имя контроллера.");
            return;
        }

        var controllerName = rawName.EndsWith("Controller", StringComparison.Ordinal) ? rawName : rawName + "Controller";
        var controllersDir = Path.Combine(baseDir, "Controllers");
        Directory.CreateDirectory(controllersDir);
        var targetPath = Path.Combine(controllersDir, controllerName + ".cs");

        if (File.Exists(targetPath))
        {
            Console.WriteLine($"Файл уже существует: {targetPath}");
            return;
        }

        var content = $$"""
            using System;
            
            [Controller]
            public sealed class {{controllerName}}
            {
                [Page("/{{rawName.ToLowerInvariant()}}/ping")]
                public object Ping(HttpRequestData header)
                {
                    return new { ok = true, controller = "{{controllerName}}", method = header.Method, path = header.Path };
                }
            
                [Error(500, "Internal error")]
                public object InternalError(Exception ex)
                {
                    return new { code = 500, error = ex.Message };
                }
            }
            """;

        File.WriteAllText(targetPath, content, Encoding.UTF8);
        Console.WriteLine($"Создан шаблон контроллера: {targetPath}");
    }
}

[AttributeUsage(AttributeTargets.Class)]
sealed class ControllerAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
sealed class PageAttribute : Attribute
{
    public PageAttribute(string uri) => Uri = uri;
    public string Uri { get; }
}

[AttributeUsage(AttributeTargets.Method)]
sealed class ErrorAttribute : Attribute
{
    public ErrorAttribute(int httpCode, string description)
    {
        HttpCode = httpCode;
        Description = description;
    }

    public int HttpCode { get; }
    public string Description { get; }
}

sealed class SocketHttpServer
{
    private readonly TcpListener listener;
    private readonly ReflectionRegistry registry;

    public SocketHttpServer(IPAddress ipAddress, int port, ReflectionRegistry registry)
    {
        listener = new TcpListener(ipAddress, port);
        this.registry = registry;
    }

    public void Start()
    {
        listener.Start();
        while (true)
        {
            var client = listener.AcceptTcpClient();
            _ = Task.Run(() => HandleClient(client));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                var request = await HttpParser.ReadRequest(stream);
                var response = registry.Dispatch(request);
                await HttpParser.WriteResponse(stream, response);
            }
            catch (Exception ex)
            {
                var response = registry.HandleUnhandledError(ex);
                await HttpParser.WriteResponse(stream, response);
            }
        }
    }
}

static class HttpParser
{
    public static async Task<HttpRequestData> ReadRequest(NetworkStream stream)
    {
        using var headerBuffer = new MemoryStream();
        var temp = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(temp, 0, 1);
            if (read == 0)
            {
                throw new Exception("Client disconnected.");
            }

            headerBuffer.WriteByte(temp[0]);
            if (headerBuffer.Length >= 4)
            {
                var arr = headerBuffer.GetBuffer();
                var n = (int)headerBuffer.Length;
                if (arr[n - 4] == '\r' && arr[n - 3] == '\n' && arr[n - 2] == '\r' && arr[n - 1] == '\n')
                {
                    break;
                }
            }
        }

        var headerText = Encoding.UTF8.GetString(headerBuffer.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            throw new Exception("Bad Request");
        }

        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            throw new Exception("Bad Request");
        }

        var method = requestLine[0].ToUpperInvariant();
        var rawUrl = requestLine[1];
        var qIndex = rawUrl.IndexOf('?');
        var path = qIndex >= 0 ? rawUrl[..qIndex] : rawUrl;
        var query = qIndex >= 0 ? rawUrl[(qIndex + 1)..] : string.Empty;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0)
            {
                continue;
            }

            headers[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }

        var body = Array.Empty<byte>();
        if (headers.TryGetValue("Content-Length", out var lengthRaw) && int.TryParse(lengthRaw, out var contentLength) && contentLength > 0)
        {
            body = new byte[contentLength];
            var offset = 0;
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(body, offset, contentLength - offset);
                if (read == 0)
                {
                    throw new Exception("Unexpected end of stream");
                }

                offset += read;
            }
        }

        return new HttpRequestData(method, path, query, headers, body);
    }

    public static async Task WriteResponse(NetworkStream stream, HttpResponseData response)
    {
        var statusText = GetStatusText(response.StatusCode);
        var header =
            $"HTTP/1.1 {response.StatusCode} {statusText}\r\n" +
            $"Content-Type: {response.ContentType}\r\n" +
            $"Content-Length: {response.Body.Length}\r\n" +
            "Connection: close\r\n\r\n";

        var headerBytes = Encoding.UTF8.GetBytes(header);
        await stream.WriteAsync(headerBytes);
        await stream.WriteAsync(response.Body);
    }

    private static string GetStatusText(int code) => code switch
    {
        200 => "OK",
        201 => "Created",
        400 => "Bad Request",
        404 => "Not Found",
        405 => "Method Not Allowed",
        500 => "Internal Server Error",
        _ => "Error"
    };
}

sealed class ReflectionRegistry
{
    private readonly List<RouteDescriptor> routes = new();
    private readonly Dictionary<int, ErrorDescriptor> errors = new();
    private readonly string binaryRootAbsolute;

    public ReflectionRegistry(SqlDataService db, string baseDir, string binaryRootRelative)
    {
        binaryRootAbsolute = Path.Combine(baseDir, binaryRootRelative);
        RegisterControllers(db);
    }

    public HttpResponseData Dispatch(HttpRequestData request)
    {
        try
        {
            foreach (var route in routes)
            {
                var match = route.Pattern.Match(request.Path);
                if (!match.Success)
                {
                    continue;
                }

                if (!string.Equals(route.HttpMethod, request.Method, StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpException(405, "Method not allowed");
                }

                var groupPayload = BuildGroupPayload(match);
                var args = BuildMethodArgs(route.Method, request, groupPayload);
                var result = route.Method.Invoke(route.Controller, args);
                return JsonResponse(result ?? new { ok = true });
            }

            if (LooksLikeBinaryRequest(request.Path))
            {
                return ServeBinary(request.Path);
            }

            throw new HttpException(404, $"Page '{request.Path}' not found.");
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            return ResolveErrorResponse(tie.InnerException);
        }
        catch (Exception ex)
        {
            return ResolveErrorResponse(ex);
        }
    }

    public HttpResponseData HandleUnhandledError(Exception ex) => ResolveErrorResponse(ex);

    public IEnumerable<object> ListRoutes()
    {
        return routes.Select(r => new
        {
            method = r.HttpMethod,
            route = r.RouteTemplate,
            controller = r.Controller.GetType().Name,
            action = r.Method.Name
        });
    }

    public object GenerateDocumentation()
    {
        return new
        {
            generatedAt = DateTime.UtcNow,
            routes = routes.Select(r => new
            {
                method = r.HttpMethod,
                uri = r.RouteTemplate,
                controller = r.Controller.GetType().Name,
                action = r.Method.Name,
                firstParameter = r.Method.GetParameters().FirstOrDefault()?.ParameterType.Name
            }),
            errors = errors.Select(e => new
            {
                httpCode = e.Key,
                description = e.Value.Description,
                controller = e.Value.Controller.GetType().Name,
                action = e.Value.Method.Name
            })
        };
    }

    private HttpResponseData ResolveErrorResponse(Exception ex)
    {
        var httpEx = ex as HttpException;
        var code = httpEx?.Code ?? 500;
        if (errors.TryGetValue(code, out var handler))
        {
            var payload = handler.Method.Invoke(handler.Controller, new object[] { ex }) ?? new { error = ex.Message };
            return JsonResponse(payload, code);
        }

        if (errors.TryGetValue(500, out var generic))
        {
            var payload = generic.Method.Invoke(generic.Controller, new object[] { ex }) ?? new { error = "Internal error" };
            return JsonResponse(payload, code);
        }

        return JsonResponse(new { error = ex.Message, code }, code);
    }

    private void RegisterControllers(SqlDataService db)
    {
        var controllerTypes = Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t.GetCustomAttribute<ControllerAttribute>() is not null);

        foreach (var type in controllerTypes)
        {
            var controller = Activator.CreateInstance(type, db, this);
            if (controller is null)
            {
                continue;
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var page = method.GetCustomAttribute<PageAttribute>();
                if (page is not null)
                {
                    var routeTemplate = page.Uri;
                    var pattern = new Regex("^" + page.Uri + "$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
                    var httpMethod = ResolveHttpMethod(routeTemplate);
                    routes.Add(new RouteDescriptor(controller, method, routeTemplate, httpMethod, pattern));
                }

                var err = method.GetCustomAttribute<ErrorAttribute>();
                if (err is not null)
                {
                    errors[err.HttpCode] = new ErrorDescriptor(controller, method, err.Description);
                }
            }
        }
    }

    private static string ResolveHttpMethod(string routeTemplate)
    {
        if (routeTemplate.StartsWith("/update/", StringComparison.OrdinalIgnoreCase))
        {
            return "POST";
        }

        return "GET";
    }

    private static object BuildGroupPayload(Match match)
    {
        var values = new Dictionary<string, string>();
        foreach (var g in match.Groups.Cast<Group>().Skip(1))
        {
            if (g.Success)
            {
                values[g.Name] = g.Value;
            }
        }

        return values;
    }

    private static object?[] BuildMethodArgs(MethodInfo method, HttpRequestData request, object groups)
    {
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            args[i] = i == 0 ? request : groups;
        }

        return args;
    }

    private static HttpResponseData JsonResponse(object body, int statusCode = 200)
    {
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions { WriteIndented = true });
        return new HttpResponseData(statusCode, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
    }

    private static bool LooksLikeBinaryRequest(string path)
    {
        return Path.GetFileName(path).Contains('.');
    }

    private HttpResponseData ServeBinary(string requestPath)
    {
        var relative = requestPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(binaryRootAbsolute, relative));
        if (!fullPath.StartsWith(Path.GetFullPath(binaryRootAbsolute), StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpException(404, "Binary file not found.");
        }

        if (!File.Exists(fullPath))
        {
            throw new HttpException(404, "Binary file not found.");
        }

        var body = File.ReadAllBytes(fullPath);
        return new HttpResponseData(200, GuessContentType(fullPath), body);
    }

    private static string GuessContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".css" => "text/css",
            ".js" => "application/javascript",
            ".html" => "text/html",
            _ => "application/octet-stream"
        };
    }
}

record RouteDescriptor(object Controller, MethodInfo Method, string RouteTemplate, string HttpMethod, Regex Pattern);
record ErrorDescriptor(object Controller, MethodInfo Method, string Description);
record HttpRequestData(string Method, string Path, string Query, Dictionary<string, string> Headers, byte[] Body);
record HttpResponseData(int StatusCode, string ContentType, byte[] Body);

sealed class HttpException : Exception
{
    public HttpException(int code, string message) : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}

[Controller]
sealed class ApiController
{
    private readonly SqlDataService db;
    private readonly ReflectionRegistry registry;

    public ApiController(SqlDataService db, ReflectionRegistry registry)
    {
        this.db = db;
        this.registry = registry;
    }

    [Page("/index")]
    public object Index(HttpRequestData header)
    {
        return new
        {
            header.Method,
            header.Path,
            routes = registry.ListRoutes()
        };
    }

    [Page("/get/(?<table>[A-Za-z_][A-Za-z0-9_]*)(?:/(?<id>[^/]+))?")]
    public object Get(HttpRequestData header, object routeData)
    {
        var route = (Dictionary<string, string>)routeData;
        var table = route["table"];
        route.TryGetValue("id", out var id);

        if (string.IsNullOrWhiteSpace(id))
        {
            return new { table, data = db.GetAll(table) };
        }

        var item = db.GetById(table, id);
        if (item is null)
        {
            throw new HttpException(404, $"Record with id={id} not found in {table}.");
        }

        return new { table, data = item };
    }

    [Page("/update/(?<table>[A-Za-z_][A-Za-z0-9_]*)/(?<id>[^/]+)")]
    public object Update(HttpRequestData header, object routeData)
    {
        if (!string.Equals(header.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpException(405, "Use POST for /update.");
        }

        var route = (Dictionary<string, string>)routeData;
        var table = route["table"];
        var id = route["id"];

        var json = Encoding.UTF8.GetString(header.Body);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new HttpException(400, "POST body must contain JSON object.");
        }

        var data = JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        if (data is null || data.Count == 0)
        {
            throw new HttpException(400, "POST body must contain at least one field.");
        }

        var affected = db.UpdateById(table, id, data);
        return new { table, id, affected };
    }

    [Page("/delete/(?<table>[A-Za-z_][A-Za-z0-9_]*)/(?<id>[^/]+)")]
    public object Delete(HttpRequestData header, object routeData)
    {
        var route = (Dictionary<string, string>)routeData;
        var table = route["table"];
        var id = route["id"];
        var affected = db.DeleteById(table, id);
        return new { table, id, affected };
    }

    [Error(404, "Not found")]
    public object NotFound(Exception ex) => new { code = 404, error = ex.Message };

    [Error(400, "Bad request")]
    public object BadRequest(Exception ex) => new { code = 400, error = ex.Message };

    [Error(405, "Method not allowed")]
    public object MethodNotAllowed(Exception ex) => new { code = 405, error = ex.Message };

    [Error(500, "Internal error")]
    public object InternalError(Exception ex) => new { code = 500, error = ex.Message };
}

sealed class SqlDataService
{
    private readonly string connectionString;

    public SqlDataService(string connectionString)
    {
        this.connectionString = connectionString;
    }

    public List<Dictionary<string, object?>> GetAll(string table)
    {
        ValidateIdentifier(table);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM \"{table}\";";
        return ReadRows(command);
    }

    public Dictionary<string, object?>? GetById(string table, string? id)
    {
        ValidateIdentifier(table);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        using var connection = OpenConnection();
        var pk = ResolvePrimaryKey(connection, table);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM \"{table}\" WHERE \"{pk}\" = @id LIMIT 1;";
        command.Parameters.AddWithValue("@id", id);
        return ReadRows(command).FirstOrDefault();
    }

    public int UpdateById(string table, string id, Dictionary<string, object?> fields)
    {
        ValidateIdentifier(table);
        using var connection = OpenConnection();
        var pk = ResolvePrimaryKey(connection, table);
        var columns = GetTableColumns(connection, table);

        var normalized = fields
            .Where(kv => columns.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) && !string.Equals(kv.Key, pk, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (normalized.Count == 0)
        {
            throw new HttpException(400, "No valid fields for update.");
        }

        using var command = connection.CreateCommand();
        var setClauses = new List<string>();
        for (var i = 0; i < normalized.Count; i++)
        {
            var p = $"@p{i}";
            setClauses.Add($"\"{normalized[i].Key}\" = {p}");
            command.Parameters.AddWithValue(p, ConvertJsonElement(normalized[i].Value));
        }

        command.Parameters.AddWithValue("@id", id);
        command.CommandText = $"UPDATE \"{table}\" SET {string.Join(", ", setClauses)} WHERE \"{pk}\" = @id;";
        return command.ExecuteNonQuery();
    }

    public int DeleteById(string table, string id)
    {
        ValidateIdentifier(table);
        using var connection = OpenConnection();
        var pk = ResolvePrimaryKey(connection, table);
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM \"{table}\" WHERE \"{pk}\" = @id;";
        command.Parameters.AddWithValue("@id", id);
        return command.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static List<Dictionary<string, object?>> ReadRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var list = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            list.Add(row);
        }

        return list;
    }

    private static string ResolvePrimaryKey(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        string? firstColumn = null;
        while (reader.Read())
        {
            var name = reader["name"].ToString();
            if (firstColumn is null)
            {
                firstColumn = name;
            }

            if (Convert.ToInt32(reader["pk"]) == 1 && !string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        if (!string.IsNullOrWhiteSpace(firstColumn))
        {
            return firstColumn;
        }

        throw new HttpException(400, $"Table '{table}' not found.");
    }

    private static HashSet<string> GetTableColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var name = reader["name"].ToString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                columns.Add(name);
            }
        }

        return columns;
    }

    private static void ValidateIdentifier(string name)
    {
        if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            throw new HttpException(400, "Invalid identifier.");
        }
    }

    private static object? ConvertJsonElement(object? value)
    {
        if (value is not JsonElement el)
        {
            return value;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number when el.TryGetInt64(out var l) => l,
            JsonValueKind.Number when el.TryGetDouble(out var d) => d,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => el.ToString()
        };
    }
}

sealed class ServerSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8080;
    public string ConnectionString { get; set; } = "Data Source=lab1.db";
    public string BinaryRoot { get; set; } = "static";

    public static ServerSettings Load(string path)
    {
        if (!File.Exists(path))
        {
            var def = new ServerSettings();
            File.WriteAllText(path, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true }));
            return def;
        }

        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ServerSettings>(text) ?? new ServerSettings();
    }
}
