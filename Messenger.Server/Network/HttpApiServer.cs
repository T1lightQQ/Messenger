using System.Net;
using System.Text.Json;
using Messenger.Server.Services;
using Messenger.Shared;

namespace Messenger.Server.Network;

public sealed class HttpApiServer(
    AuthService auth,
    UserService users,
    MessageService messages,
    Action<string> log,
    CancellationToken cancellationToken)
{
    private const int MaxBodySize = 64 * 1024;

    private static readonly Dictionary<string, string[]> Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/api/health"] = ["GET"],
        ["/api/auth/register"] = ["POST"],
        ["/api/auth/login"] = ["POST"],
        ["/api/auth/logout"] = ["POST"],
        ["/api/users"] = ["GET"],
        ["/api/messages"] = ["GET", "POST"],
    };

    public Func<MessageDto, Task>? BroadcastAsync { get; set; }

    public async Task RunAsync()
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{Protocol.HttpPort}/");
        listener.Prefixes.Add($"http://127.0.0.1:{Protocol.HttpPort}/");
        listener.Start();
        log($"Слушаю http://localhost:{Protocol.HttpPort}/ и http://127.0.0.1:{Protocol.HttpPort}/");

        using var stopRegistration = cancellationToken.Register(() =>
        {
            try { listener.Abort(); } catch {  }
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
                    break;
                }

                _ = Task.Run(() => HandleAsync(context));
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
            log($"Внутренняя ошибка {method} {path}: {ex}");
            await WriteJsonSafeAsync(context.Response, 500, new ErrorDto("Внутренняя ошибка сервера"));
        }
        finally
        {
            if (!IsRoutinePoll(method, path))
                log($"{method} {path} -> {statusCode}");
            context.Response.Close();
        }
    }

    private static bool IsRoutinePoll(string method, string path) =>
        method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
        (path.Equals("/api/users", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("/api/health", StringComparison.OrdinalIgnoreCase));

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
        context.Response.StatusCode = 204;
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

        if (BroadcastAsync != null)
            await BroadcastAsync(saved);

        await WriteJsonSafeAsync(context.Response, 201, saved);
        return 201;
    }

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
        return value;
    }

    private static async Task WriteJsonSafeAsync(HttpListenerResponse response, int statusCode, object? body)
    {
        try
        {
            await WriteJsonAsync(response, statusCode, body);
        }
        catch (Exception)
        {
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object? body)
    {
        response.StatusCode = statusCode;
        if (body == null)
        {
            response.ContentLength64 = 0;
            return;
        }
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, Protocol.Json);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = json.Length;
        await response.OutputStream.WriteAsync(json);
    }
}