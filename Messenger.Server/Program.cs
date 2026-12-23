using Messenger.Server.Data;
using Messenger.Server.Network;
using Messenger.Server.Services;
using Messenger.Shared;
using Microsoft.EntityFrameworkCore;

// Сервер мессенджера MiniMessenger (ТЗ раздел 5).
// Этап 5: три канала параллельно — HTTP (5080), TCP (5081, TcpChatServer) и UDP (5082,
// UdpServer: поиск сервера и присутствие). Запуск через Task.WhenAll (ТЗ 5.4).
// Лог: время, канал, событие (ТЗ 5.4).

// Вывод принудительно в UTF-8: без этого .NET при перенаправлении stdout берёт
// кодовую страницу OEM (866), и лог-файл становится нечитаемым в UTF-8-редакторах.
Console.OutputEncoding = System.Text.Encoding.UTF8;

void Log(string channel, string message) =>
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{channel}] {message}");

using var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // не убивать процесс сразу — дать циклам завершиться штатно
    cancellationTokenSource.Cancel();
    Log("main", "Получен сигнал остановки (Ctrl+C)");
};

Log("main", $"Сервер {Protocol.ServerName} запускается...");

// 1. База данных: миграции при старте (ТЗ 3.3.4) — сервер сам создаст БД, если её нет.
var dbFactory = new DbFactory("Data Source=messenger.db");
await using (var db = dbFactory.Create())
{
    var pending = await db.Database.GetPendingMigrationsAsync(cancellationTokenSource.Token);
    Log("data", pending.Any()
        ? $"Неприменённые миграции: {string.Join(", ", pending)}"
        : "Неприменённых миграций нет");
    await db.Database.MigrateAsync(cancellationTokenSource.Token);
    var applied = await db.Database.GetAppliedMigrationsAsync(cancellationTokenSource.Token);
    Log("data", $"Применённые миграции: {string.Join(", ", applied)}");
}

// 2. Сервисы (ТЗ раздел 2: сервисы не знают про сокеты и HTTP, работают с DTO).
var presence = new PresenceService();
var authService = new AuthService(dbFactory, presence);
var userService = new UserService(dbFactory, presence);
var messageService = new MessageService(dbFactory);

// 3. Каналы (ТЗ 5.4: запускаются параллельно; если один упал при старте — остановить
//    все и написать понятную ошибку). Этап 5: HTTP + TCP + UDP.
var httpServer = new HttpApiServer(authService, userService, messageService,
    message => Log("http", message), cancellationTokenSource.Token);
var tcpServer = new TcpChatServer(authService, userService, messageService,
    message => Log("tcp", message), cancellationTokenSource.Token);
// ТЗ 5.7: сообщение, принятое по HTTP, тоже сохраняется и рассылается по TCP.
// HTTP-сервер держит ссылку на TCP-сервер через делегат — классы не связаны напрямую.
httpServer.BroadcastAsync = tcpServer.DeliverAsync;
// UDP-присутствие (ТЗ 4.4) рассылает presence через TCP-сервер: об изменении статуса
// онлайн-пользователей уведомляются все TCP-соединения.
var udpServer = new UdpServer(authService, presence, userService, tcpServer,
    message => Log("udp", message), cancellationTokenSource.Token);

Task httpChannel = httpServer.RunAsync();
Task tcpChannel = tcpServer.RunAsync();
Task udpChannel = udpServer.RunAsync();

// Task.WhenAll ждёт завершения ВСЕХ каналов, поэтому при падении одного на старте
// (порт занят), пока другие работают, WhenAll завис бы и ошибка не показалась.
// Чтобы отреагировать на первый сбой сразу, ставим сигнал ошибки (ТЗ 5.4).
TaskCompletionSource<(string Channel, Exception Error)> faultSignal =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
(string Name, Task Task)[] namedChannels =
    [("http", httpChannel), ("tcp", tcpChannel), ("udp", udpChannel)];
foreach ((string name, Task task) in namedChannels)
{
    _ = task.ContinueWith(t =>
    {
        if (t.IsFaulted && t.Exception != null)
            faultSignal.TrySetResult((name, t.Exception.GetBaseException()));
    }, TaskScheduler.Default);
}

Task finished = await Task.WhenAny(faultSignal.Task,
    Task.WhenAll(httpChannel, tcpChannel, udpChannel));
if (finished == faultSignal.Task)
{
    // ТЗ 5.4: один канал упал при старте — останавливаем все и пишем понятную ошибку.
    (string channel, Exception error) = await faultSignal.Task;
    Log("main", $"Канал {channel} не запустился: {error.Message}");
    cancellationTokenSource.Cancel();
    foreach (Task task in namedChannels.Select(c => c.Task))
    {
        try { await task; } catch (Exception) { /* упавший уже брошен */ }
    }
    Log("main", "Сервер остановлен");
    return 1;
}

// Все каналы завершились штатно (Ctrl+C или остановка сервера).
await Task.WhenAll(httpChannel, tcpChannel, udpChannel);
Log("main", "Сервер остановлен");
return 0;