using System.Net;
using System.Text.Json;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

/// <summary>
/// HTTP-канал (ТЗ 4.2, занятие 3): HttpListener на порту 5080, REST API MiniMessenger.
/// Сетевой код не содержит SQL: разбирает запрос, достаёт Bearer-токен, вызывает сервисы,
/// а ApiException превращает в «код + ErrorDto» (ТЗ 5.3). Каждый запрос логируется
/// в виде «POST /api/auth/login -> 200» (ТЗ 4.2). Префиксы http://localhost:5080/
/// и http://127.0.0.1:5080/ работают без прав администратора (ТЗ 4.2.6).
/// </summary>
public sealed class HttpApiServer(
    AuthService auth,
    UserService users,
    MessageService messages,
    Action<string> log,
    CancellationToken cancellationToken)
{
    /// <summary>Тело запроса читаем порциями и ограничиваем 64 КБ (текст сообщения ≤ 2000 символов).</summary>
    private const int MaxBodySize = 64 * 1024;

    /// <summary>Известные пути и разрешённые методы — для 404/405 (ТЗ 4.2).</summary>
    private static readonly Dictionary<string, string[]> Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/api/health"] = ["GET"],
        ["/api/auth/register"] = ["POST"],
        ["/api/auth/login"] = ["POST"],
        ["/api/auth/logout"] = ["POST"],
        ["/api/users"] = ["GET"],
        ["/api/messages"] = ["GET", "POST"],
    };

    /// <summary>
    /// Доставка сообщений, принятых по HTTP, в TCP (ТЗ 5.7): Program.cs назначает сюда
    /// метод рассылки TcpChatServer на этапе сшивки каналов (этап 4). До этого сообщения
    /// только сохраняются в БД.
    /// </summary>
    public Func<MessageDto, Task>? BroadcastAsync { get; set; }

    public async Task RunAsync()
    {
        using var listener = new HttpListener();
        // Два префикса: «localhost» и «127.0.0.1». http.sys сверяет заголовок Host с
        // префиксом слушателя («strong host name»): без префикса 127.0.0.1 запросы на
        // http://127.0.0.1:5080 получали бы 400 «Invalid Hostname». Оба варианта
        // регистрируются без прав администратора; для «+»/«*» (любой хост, в т.ч. LAN-адрес
        // из сетевой находки, ТЗ 4.4) нужно правило urlacl — отдельный шаг, не этап 4.
        listener.Prefixes.Add($"http://localhost:{Protocol.HttpPort}/");
        listener.Prefixes.Add($"http://127.0.0.1:{Protocol.HttpPort}/");
        listener.Start();
        log($"Слушаю http://localhost:{Protocol.HttpPort}/ и http://127.0.0.1:{Protocol.HttpPort}/");

        // GetContextAsync не принимает CancellationToken — останавливаем через Abort
        // (ожидание завершится исключением, которое обработает catch ниже).
        using var stopRegistration = cancellationToken.Register(() =>
        {
            try { listener.Abort(); } catch { /* слушатель уже закрыт */ }
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException)
                {
                    break; // слушатель остановлен — штатное завершение сервера
                }

                _ = Task.Run(() => HandleAsync(context)); // каждый запрос — своей задачей (занятие 3)
            }
        }
        finally
        {
            listener.Close();
            log("Остановлен");
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        string method = context.Request.HttpMethod;
        string path = context.Request.Url!.AbsolutePath;
        int statusCode = 500;
        try
        {
            statusCode = await RouteAsync(context, method, path);
        }
        catch (ApiException ex)
        {
            statusCode = ex.StatusCode;
            await WriteJsonSafeAsync(context.Response, ex.StatusCode, new ErrorDto(ex.Message));
        }
        catch (JsonException)
        {
            statusCode = 400;
            await WriteJsonSafeAsync(context.Response, 400, new ErrorDto("Некорректный JSON в теле запроса"));
        }
        catch (Exception ex)
        {
            statusCode = 500;
            log($"Внутренняя ошибка {method} {path}: {ex}"); // подробности — только в консоль сервера (ТЗ 4.2)
            await WriteJsonSafeAsync(context.Response, 500, new ErrorDto("Внутренняя ошибка сервера"));
        }
        finally
        {
            log($"{method} {path} -> {statusCode}"); // ТЗ 4.2: печатать каждый запрос
            context.Response.Close();                 // ОБЯЗАТЕЛЬНО, иначе клиент будет ждать (занятие 3)
        }
    }

    private async Task<int> RouteAsync(HttpListenerContext context, string method, string path)
    {
        string route = path.ToLowerInvariant();
        if (!Routes.TryGetValue(route, out var allowed))
        {
            await WriteJsonSafeAsync(context.Response, 404, new ErrorDto($"Путь не найден: {path}"));
            return 404;
        }
        if (!allowed.Contains(method, StringComparer.OrdinalIgnoreCase))
        {
            await WriteJsonSafeAsync(context.Response, 405, new ErrorDto($"Метод {method} не разрешён для {path}"));
            return 405;
        }

        return route switch
        {
            "/api/health" => await HandleHealthAsync(context),
            "/api/auth/register" => await HandleRegisterAsync(context),
            "/api/auth/login" => await HandleLoginAsync(context),
            "/api/auth/logout" => await HandleLogoutAsync(context),
            "/api/users" => await HandleGetUsersAsync(context),
            "/api/messages" => method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                ? await HandleGetMessagesAsync(context)
                : await HandlePostMessagesAsync(context),
            _ => throw new InvalidOperationException($"Маршрут {route} не реализован"),
        };
    }

    // --- Обработчики эндпоинтов (ТЗ 4.2) -------------------------------------

    private async Task<int> HandleHealthAsync(HttpListenerContext context)
    {
        await WriteJsonSafeAsync(context.Response, 200, new
        {
            name = Protocol.ServerName,
            httpPort = Protocol.HttpPort,
            tcpPort = Protocol.TcpPort,
            udpPort = Protocol.UdpPort,
        });
        return 200;
    }

    private async Task<int> HandleRegisterAsync(HttpListenerContext context)
    {
        RegisterRequest request = await ReadBodyAsync<RegisterRequest>(context.Request);
        UserDto user = await auth.RegisterAsync(request, cancellationToken);
        await WriteJsonSafeAsync(context.Response, 201, user);
        return 201;
    }

    private async Task<int> HandleLoginAsync(HttpListenerContext context)
    {
        LoginRequest request = await ReadBodyAsync<LoginRequest>(context.Request);
        LoginResponse response = await auth.LoginAsync(request, cancellationToken);
        await WriteJsonSafeAsync(context.Response, 200, response);
        return 200;
    }

    private async Task<int> HandleLogoutAsync(HttpListenerContext context)
    {
        (string token, _) = await RequireAuthAsync(context.Request);
        await auth.LogoutAsync(token, cancellationToken);
        context.Response.StatusCode = 204; // без тела
        return 204;
    }

    private async Task<int> HandleGetUsersAsync(HttpListenerContext context)
    {
        await RequireAuthAsync(context.Request);
        List<UserDto> userList = await users.GetAllAsync(cancellationToken);
        await WriteJsonSafeAsync(context.Response, 200, userList);
        return 200;
    }

    private async Task<int> HandleGetMessagesAsync(HttpListenerContext context)
    {
        (_, AuthUser current) = await RequireAuthAsync(context.Request);
        int? with = GetIntQuery(context, "with");
        int? before = GetIntQuery(context, "before");
        int take = GetTakeQuery(context);
        List<MessageDto> history = await messages.GetHistoryAsync(current, with, before, take, cancellationToken);
        await WriteJsonSafeAsync(context.Response, 200, history);
        return 200;
    }

    private async Task<int> HandlePostMessagesAsync(HttpListenerContext context)
    {
        (_, AuthUser sender) = await RequireAuthAsync(context.Request);
        SendMessageRequest request = await ReadBodyAsync<SendMessageRequest>(context.Request);
        MessageDto saved = await messages.SaveAsync(sender, request, cancellationToken);

        // ТЗ 5.7: сообщение, принятое по HTTP, тоже рассылается по TCP.
        if (BroadcastAsync != null)
            await BroadcastAsync(saved);

        await WriteJsonSafeAsync(context.Response, 201, saved);
        return 201;
    }

    // --- Авторизация ---------------------------------------------------------

    /// <summary>Достать Bearer-токен и проверить его; иначе ApiException(401).</summary>
    private async Task<(string Token, AuthUser User)> RequireAuthAsync(HttpListenerRequest request)
    {
        string token = ExtractToken(request)
            ?? throw new ApiException(401, "Требуется авторизация: заголовок Authorization: Bearer <токен>");
        AuthUser? user = await auth.ValidateTokenAsync(token, cancellationToken);
        return user == null
            ? throw new ApiException(401, "Недействительный или истёкший токен")
            : (token, user);
    }

    private static string? ExtractToken(HttpListenerRequest request)
    {
        string? header = request.Headers["Authorization"];
        const string bearerPrefix = "Bearer ";
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        string token = header[bearerPrefix.Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    // --- Разбор тела и параметров запроса --------------------------------------

    private async Task<T> ReadBodyAsync<T>(HttpListenerRequest request) where T : class
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk.AsMemory(), cancellationToken)) != 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodySize)
                throw new ApiException(400, "Тело запроса слишком большое");
        }
        if (buffer.Length == 0)
            throw new ApiException(400, "Тело запроса пустое");

        T? result;
        try
        {
            result = JsonSerializer.Deserialize<T>(buffer.ToArray(), Protocol.Json);
        }
        catch (JsonException)
        {
            throw new ApiException(400, "Некорректный JSON в теле запроса");
        }
        return result ?? throw new ApiException(400, "Некорректный JSON в теле запроса");
    }

    private static int? GetIntQuery(HttpListenerContext context, string name)
    {
        string? raw = context.Request.QueryString[name];
        if (raw == null) return null;
        if (!int.TryParse(raw, out int value))
            throw new ApiException(400, $"Параметр {name} должен быть целым числом");
        return value;
    }

    private static int GetTakeQuery(HttpListenerContext context)
    {
        string? raw = context.Request.QueryString["take"];
        if (raw == null) return MessageService.DefaultTake;
        if (!int.TryParse(raw, out int value))
            throw new ApiException(400, "Параметр take должен быть целым числом");
        return value; // диапазон 1–100 проверяет MessageService (ТЗ 4.2)
    }

    // --- Запись ответа ---------------------------------------------------------

    private static async Task WriteJsonSafeAsync(HttpListenerResponse response, int statusCode, object? body)
    {
        try
        {
            await WriteJsonAsync(response, statusCode, body);
        }
        catch (Exception)
        {
            // Клиент уже отключился — писать некуда; ошибку глотаем, чтобы не ронять задачу.
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object? body)
    {
        response.StatusCode = statusCode;
        if (body == null)
        {
            response.ContentLength64 = 0; // 204 — без тела
            return;
        }
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, Protocol.Json);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = json.Length;
        await response.OutputStream.WriteAsync(json);
    }
}