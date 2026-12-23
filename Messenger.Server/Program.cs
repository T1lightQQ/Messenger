using Messenger.Server.Data;
using Messenger.Server.Network;
using Messenger.Server.Services;
using Messenger.Shared;
using Microsoft.EntityFrameworkCore;

Console.OutputEncoding = System.Text.Encoding.UTF8;

void Log(string channel, string message) =>
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{channel}] {message}");

using var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellationTokenSource.Cancel();
    Log("main", "Получен сигнал остановки (Ctrl+C)");
};

Log("main", $"Сервер {Protocol.ServerName} запускается...");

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

var presence = new PresenceService();
var authService = new AuthService(dbFactory, presence);
var userService = new UserService(dbFactory, presence);
var messageService = new MessageService(dbFactory);

var httpServer = new HttpApiServer(authService, userService, messageService,
    message => Log("http", message), cancellationTokenSource.Token);
var tcpServer = new TcpChatServer(authService, userService, messageService,
    message => Log("tcp", message), cancellationTokenSource.Token);
httpServer.BroadcastAsync = tcpServer.DeliverAsync;
var udpServer = new UdpServer(authService, presence, userService, tcpServer,
    message => Log("udp", message), cancellationTokenSource.Token);

Task httpChannel = httpServer.RunAsync();
Task tcpChannel = tcpServer.RunAsync();
Task udpChannel = udpServer.RunAsync();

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
    (string channel, Exception error) = await faultSignal.Task;
    Log("main", $"Канал {channel} не запустился: {error.Message}");
    cancellationTokenSource.Cancel();
    foreach (Task task in namedChannels.Select(c => c.Task))
    {
        try { await task; } catch (Exception) {  }
    }
    Log("main", "Сервер остановлен");
    return 1;
}

await Task.WhenAll(httpChannel, tcpChannel, udpChannel);
Log("main", "Сервер остановлен");
return 0;