using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Messenger.Shared;

// Консольный клиент MiniMessenger — инструмент приёмки (ТЗ 8.2: «Два консольных клиента
// (переделанный клиент занятия 1): auth → сообщения в общий чат и лично; сервер переживает
// резкое закрытие клиента»). Сценарий — ТЗ 4.5: вход по HTTP → токен → auth по TCP →
// send/message/presence/ping; каждые 3 с UDP-сигнал «MINIMSG ALIVE <токен>» (ТЗ 4.4) —
// чтобы другие видели нас в сети; при закрытии — закрыть TCP, остановить heartbeat и
// выполнить logout по HTTP.
// Команды: /users — список пользователей; /w <логин или #id> <текст> — личное сообщение;
// /quit — штатный выход (logout). Ctrl+C — резкое закрытие (сервер должен пережить).
// Клиент намеренно вне Messenger.slnx: в решении ТЗ раздел 2 закрепляет четыре проекта.
// Сборка/запуск: dotnet build tools\TcpConsoleClient
//               dotnet run --project tools\TcpConsoleClient -- [адрес сервера]

Console.OutputEncoding = System.Text.Encoding.UTF8;

string host = args.Length > 0 ? args[0] : "127.0.0.1";
string httpBase = $"http://{host}:{Protocol.HttpPort}";

Console.WriteLine($"Консольный клиент MiniMessenger. Сервер: {host}");
Console.WriteLine();

int exitCode = await RunAsync();
return exitCode;

async Task<int> RunAsync()
{
    using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };

    // --- 1. Вход по HTTP (ТЗ 4.5.2): логин/пароль → токен. ---
    string? token = null;
    UserDto me = new(0, "", false, null);
    while (token == null)
    {
        Console.Write("Логин: ");
        string? login = Console.ReadLine()?.Trim();
        string? password = ReadPassword();
        if (string.IsNullOrEmpty(login) || string.IsNullOrEmpty(password))
        {
            Console.WriteLine("Логин и пароль обязательны.");
            return 1;
        }

        (int code, string body) = await SendAsync(http, HttpMethod.Post,
            $"{httpBase}/api/auth/login", new LoginRequest(login, password), token: null);
        if (code == 200)
        {
            LoginResponse? response = Deserialize<LoginResponse>(body);
            if (response == null || string.IsNullOrEmpty(response.Token))
            {
                Console.WriteLine("Сервер вернул некорректный ответ на вход.");
                return 1;
            }
            token = response.Token;
            me = response.User;
            break;
        }
        if (code == 401)
        {
            Console.WriteLine("Неверный логин или пароль.");
            Console.Write("Зарегистрировать этот логин? (y/n): ");
            if (!IsYes(Console.ReadLine()))
                return 1;
            (int regCode, string regBody) = await SendAsync(http, HttpMethod.Post,
                $"{httpBase}/api/auth/register", new RegisterRequest(login, password), token: null);
            if (regCode != 201)
            {
                Console.WriteLine($"Регистрация не удалась ({regCode}): {ExtractError(regBody)}");
                return 1;
            }
            continue; // повторить вход
        }
        Console.WriteLine($"Вход не удался ({code}): {ExtractError(body)}");
        return 1;
    }
    Console.WriteLine($"Добро пожаловать, {me.UserName}!");

    // --- 2. TCP: подключение и аутентификация (ТЗ 4.3, 4.5.5). ---
    TcpClient tcp = new();
    NetworkStream stream = null!; // присваивается при подключении
    try
    {
        await tcp.ConnectAsync(host, Protocol.TcpPort);
        stream = tcp.GetStream();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Не удалось подключиться к TCP {host}:{Protocol.TcpPort}: {ex.Message}");
        return 1;
    }

    bool disconnected = false;
    bool graceful = false;
    SemaphoreSlim writeLock = new(1, 1);

    // Отправка кадра под блокировкой записи: в клиенте пишут два места — командный ввод и ping.
    async Task<bool> SendPacketAsync(string type, object? data)
    {
        string json = JsonSerializer.Serialize(Packet.Create(type, data), Protocol.Json);
        await writeLock.WaitAsync();
        try
        {
            await FrameIO.WriteFrameAsync(stream, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            disconnected = true;
            Console.WriteLine($"!! Не удалось отправить ({ex.Message}). Соединение потеряно.");
            return false;
        }
        finally
        {
            writeLock.Release();
        }
    }

    void PrintPacket(string frame)
    {
        Packet? packet;
        try { packet = JsonSerializer.Deserialize<Packet>(frame, Protocol.Json); }
        catch (JsonException) { packet = null; }
        if (packet == null)
        {
            Console.WriteLine($"[сервер] некорректный пакет: {frame}");
            return;
        }

        switch (packet.Type)
        {
            case "message":
                MessageDto? m = SafeGetData<MessageDto>(packet);
                if (m == null) break;
                string author = m.SenderId == me.Id ? "я" : m.SenderName;
                string conversation = m.RecipientId == null ? "общий чат"
                    : m.RecipientId == me.Id ? $"лично от {m.SenderName}"
                    : $"лично к #{m.RecipientId}";
                Console.WriteLine($"[{m.SentAt.ToLocalTime():HH:mm:ss}] {author} ({conversation}): {m.Text}");
                break;

            case "presence":
                // Данные {"userId","userName","isOnline"}; DTO для presence в ТЗ раздел 2 не
                // закреплён, поэтому разбираем локальным рекордом (на этапе 7 так же в ClientCore).
                PresenceData? p = SafeGetData<PresenceData>(packet);
                if (p != null)
                    Console.WriteLine($"* {p.UserName} теперь {(p.IsOnline ? "в сети" : "не в сети")}");
                break;

            case "error":
                ErrorDto? e = SafeGetData<ErrorDto>(packet);
                Console.WriteLine($"!! Ошибка сервера: {e?.Error ?? "неизвестная"}");
                break;

            case "pong":
                break; // ответ на ping — не засоряем консоль

            default:
                Console.WriteLine($"[сервер] неизвестный тип пакета: {packet.Type}");
                break;
        }
    }

    async Task<List<UserDto>?> ShowUsersAsync()
    {
        (int code, string body) = await SendAsync(http, HttpMethod.Get,
            $"{httpBase}/api/users", body: null, token);
        if (code != 200)
        {
            Console.WriteLine($"Список пользователей не загружен ({code}): {ExtractError(body)}");
            return null;
        }
        List<UserDto>? list = Deserialize<List<UserDto>>(body);
        if (list == null)
        {
            Console.WriteLine("Сервер вернул некорректный список пользователей.");
            return null;
        }
        Console.WriteLine("Пользователи:");
        foreach (UserDto u in list)
            Console.WriteLine($"  #{u.Id} {u.UserName} {(u.IsOnline ? "[в сети]" : "[не в сети]")}");
        return list;
    }

    async Task ShowHistoryAsync()
    {
        (int code, string body) = await SendAsync(http, HttpMethod.Get,
            $"{httpBase}/api/messages?take=20", body: null, token);
        if (code != 200)
        {
            Console.WriteLine($"История не загружена ({code}): {ExtractError(body)}");
            return;
        }
        List<MessageDto>? history = Deserialize<List<MessageDto>>(body);
        if (history == null || history.Count == 0)
        {
            Console.WriteLine("Общий чат пуст.");
            return;
        }
        Console.WriteLine("Общий чат (последние 20):");
        foreach (MessageDto m in history)
        {
            string author = m.SenderId == me.Id ? "я" : m.SenderName;
            Console.WriteLine($"  [{m.SentAt.ToLocalTime():HH:mm:ss}] {author}: {m.Text}");
        }
    }

    try
    {
        if (!await SendPacketAsync("auth", new { token }))
        {
            Console.WriteLine("Не удалось отправить пакет auth.");
            return 1;
        }
        Packet? authResponse = await ReadPacketWithTimeoutAsync(stream, TimeSpan.FromSeconds(5));
        if (authResponse == null)
        {
            Console.WriteLine("Сервер не ответил на пакет auth (таймаут или разрыв).");
            return 1;
        }
        if (authResponse.Type == "auth_error")
        {
            ErrorDto? error = SafeGetData<ErrorDto>(authResponse);
            Console.WriteLine($"Аутентификация не удалась: {error?.Error ?? "неизвестная ошибка"}");
            return 1;
        }
        if (authResponse.Type != "auth_ok")
        {
            Console.WriteLine($"Неожиданный пакет от сервера: {authResponse.Type}");
            return 1;
        }
        UserDto? self = SafeGetData<UserDto>(authResponse);
        if (self != null) me = self;

        // Фоновое чтение входящих пакетов (занятие 1: «одновременно читаем консоль и входящие»).
        Task readTask = Task.Run(async () =>
        {
            try
            {
                while (!disconnected)
                {
                    string? frame = await FrameIO.ReadFrameAsync(stream);
                    if (frame == null) break; // сервер закрыл соединение
                    PrintPacket(frame);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Соединение потеряно — при штатном закрытии это нормально.
            }
            catch (Exception)
            {
                // Неожиданное — тоже считаем разрывом.
            }
            disconnected = true;
        });

        // Ping раз в 15 секунд (ТЗ 4.3: клиент шлёт ping, сервер отвечает pong).
        using PeriodicTimer pingTimer = new(TimeSpan.FromSeconds(15));
        Task pingTask = Task.Run(async () =>
        {
            try
            {
                while (await pingTimer.WaitForNextTickAsync() && !disconnected)
                    await SendPacketAsync("ping", null);
            }
            catch (Exception) { /* соединение потеряно или таймер остановлен */ }
        });

        // Heartbeat (ТЗ 4.4): «MINIMSG ALIVE <токен>» каждые 3 с — чтобы другие видели нас
        // в сети. Первый сигнал — сразу после аутентификации. Heartbeat best-effort: если
        // сервер недоступен по UDP, сервер просто не увидит нас в сети.
        UdpClient udp = new();
        Task aliveTask = Task.Run(async () =>
        {
            try
            {
                byte[] packet = Encoding.UTF8.GetBytes($"{Protocol.UdpMagic}ALIVE {token}");
                while (!disconnected)
                {
                    await udp.SendAsync(packet, packet.Length, host, Protocol.UdpPort);
                    await Task.Delay(3000);
                }
            }
            catch (Exception) { /* сокет закрыт или процесс завершается */ }
            finally { try { udp.Close(); } catch (Exception) { /* уже закрыт */ } }
        });

        // --- 3. Список пользователей и история общего чата (ТЗ 4.5.3). ---
        List<UserDto> users = await ShowUsersAsync() ?? new List<UserDto>();
        await ShowHistoryAsync();
        Console.WriteLine();
        Console.WriteLine("Команды: /users — список; /w <логин или #id> <текст> — лично; /quit — выход.");

        // --- 4. Ввод команд. ---
        while (true)
        {
            if (disconnected)
            {
                Console.WriteLine("Соединение с сервером потеряно.");
                break;
            }
            Console.Write("> ");
            string? line = Console.ReadLine();
            if (line == null) { graceful = true; break; } // stdin закрыт
            line = line.Trim();
            if (line.Length == 0) continue;

            if (line.Equals("/quit", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("/exit", StringComparison.OrdinalIgnoreCase))
            {
                graceful = true;
                break;
            }
            if (line.Equals("/users", StringComparison.OrdinalIgnoreCase))
            {
                List<UserDto>? fresh = await ShowUsersAsync();
                if (fresh != null) users = fresh;
                continue;
            }
            if (line.StartsWith("/w ", StringComparison.OrdinalIgnoreCase))
            {
                int split = line.IndexOf(' ', 3);
                if (split < 0 || line.Length <= split + 1)
                {
                    Console.WriteLine("Формат: /w <логин или #id> <текст>");
                    continue;
                }
                string target = line[3..split].Trim();
                string text = line[(split + 1)..].Trim();
                int? recipientId = ResolveRecipient(users, target);
                if (recipientId == null)
                {
                    Console.WriteLine($"Пользователь не найден: {target}");
                    continue;
                }
                if (text.Length == 0)
                {
                    Console.WriteLine("Сообщение пустое.");
                    continue;
                }
                if (!await SendPacketAsync("send", new SendMessageRequest(recipientId, text)))
                    break;
                continue;
            }
            if (!await SendPacketAsync("send", new SendMessageRequest(null, line)))
                break;
        }

        // Дать задаче чтения завершиться, чтобы не мешала сообщениям очистки.
        await Task.WhenAny(readTask, Task.Delay(500));
    }
    finally
    {
        // --- 5. Закрытие (ТЗ 4.5.6): закрыть TCP, остановить heartbeat/ping, выполнить logout. ---
        disconnected = true;
        try { tcp.Close(); } catch (Exception) { /* уже закрыт */ }

        (int logoutCode, string logoutBody) = await SendAsync(http, HttpMethod.Post,
            $"{httpBase}/api/auth/logout", body: null, token);
        if (graceful)
        {
            Console.WriteLine(logoutCode == 204
                ? "Выход выполнен (logout). Пока!"
                : $"Logout не выполнен ({logoutCode}): {ExtractError(logoutBody)}");
        }
    }
    return 0;
}

// ---------- вспомогательные функции ----------

static async Task<(int Code, string Body)> SendAsync(HttpClient http, HttpMethod method,
    string url, object? body, string? token)
{
    try
    {
        HttpRequestMessage request = new(method, url);
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, Protocol.Json), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await http.SendAsync(request);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync();
        return ((int)response.StatusCode, Encoding.UTF8.GetString(bytes));
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return (0, $"Сервер недоступен по адресу {url}: {ex.Message}");
    }
}

static async Task<Packet?> ReadPacketWithTimeoutAsync(NetworkStream stream, TimeSpan timeout)
{
    Task<string?> read = FrameIO.ReadFrameAsync(stream);
    Task winner = await Task.WhenAny(read, Task.Delay(timeout));
    if (winner != read)
    {
        _ = ObserveAsync(read);
        return null;
    }
    string? frame;
    try { frame = await read; }
    catch (Exception) { return null; }
    if (frame == null) return null;
    try { return JsonSerializer.Deserialize<Packet>(frame, Protocol.Json); }
    catch (JsonException) { return null; }
}

static string? ReadPassword()
{
    if (Console.IsInputRedirected)
        return Console.ReadLine(); // неинтерактивный запуск (ввод из перенаправленного stdin)
    StringBuilder sb = new();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0) sb.Remove(sb.Length - 1, 1);
            continue;
        }
        if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
    }
    return sb.ToString();
}

static bool IsYes(string? answer) =>
    answer?.Trim().ToLowerInvariant() is "y" or "yes" or "д" or "да";

static int? ResolveRecipient(List<UserDto> users, string target)
{
    if (target.StartsWith('#') && int.TryParse(target[1..], out int id))
        return id;
    foreach (UserDto u in users)
        if (string.Equals(u.UserName, target, StringComparison.OrdinalIgnoreCase))
            return u.Id;
    return null;
}

static T? Deserialize<T>(string json)
{
    try { return JsonSerializer.Deserialize<T>(json, Protocol.Json); }
    catch (JsonException) { return default; }
}

static T? SafeGetData<T>(Packet packet)
{
    try { return packet.GetData<T>(); }
    catch (Exception) { return default; }
}

static string ExtractError(string body)
{
    ErrorDto? error = Deserialize<ErrorDto>(body);
    return error?.Error ?? body;
}

static async Task ObserveAsync(Task task)
{
    try { await task; } catch (Exception) { /* соединение закрыто — исключение ожидаемо */ }
}

/// <summary>Данные пакета presence (ТЗ 4.3). В Shared не вынесены: ТЗ раздел 2 фиксирует список DTO.</summary>
sealed record PresenceData(int UserId, string UserName, bool IsOnline);