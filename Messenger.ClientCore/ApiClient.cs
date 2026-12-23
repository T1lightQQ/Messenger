using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Messenger.Shared;

namespace Messenger.ClientCore;

/// <summary>
/// Одно понятное исключение на все ошибки сервера (ТЗ 6.1): код HTTP-ответа
/// или 0 — сервер недоступен (запрос не дошёл: отказ соединения, таймаут).
/// Текст готов для показа в окне (ТЗ 6.2: «ошибки — текстом в окне»).
/// </summary>
public sealed class ApiClientException(int statusCode, string message) : Exception(message)
{
    /// <summary>Код HTTP-ответа; 0 — сервер недоступен.</summary>
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// HTTP-клиент (ТЗ 6.1): один HttpClient на всё приложение; LoginAsync запоминает токен
/// и ставит заголовок Authorization: Bearer для всех последующих запросов; ошибки сервера —
/// ApiClientException с текстом; сервер недоступен — понятное сообщение, а не падение.
/// </summary>
public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http;

    /// <summary>Токен последнего успешного входа; null — не вошли или после LogoutAsync.</summary>
    public string? Token { get; private set; }

    public ApiClient(string host, int httpPort = Protocol.HttpPort)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri($"http://{host}:{httpPort}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    public async Task<UserDto> RegisterAsync(RegisterRequest request) =>
        await SendAsync<UserDto>(HttpMethod.Post, "api/auth/register", request);

    public async Task<LoginResponse> LoginAsync(LoginRequest request)
    {
        LoginResponse response = await SendAsync<LoginResponse>(HttpMethod.Post, "api/auth/login", request);
        Token = response.Token;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return response;
    }

    public async Task<List<UserDto>> GetUsersAsync() =>
        await SendAsync<List<UserDto>>(HttpMethod.Get, "api/users");

    /// <summary>
    /// История (ТЗ 4.2): без <paramref name="withUserId"/> — общий чат; с ним — диалог
    /// текущего пользователя с указанным. before/take — постраничная загрузка «назад».
    /// </summary>
    public async Task<List<MessageDto>> GetHistoryAsync(int? withUserId = null, int? beforeId = null, int? take = null)
    {
        List<string> query = new();
        if (withUserId != null) query.Add($"with={withUserId}");
        if (beforeId != null) query.Add($"before={beforeId}");
        if (take != null) query.Add($"take={take}");
        string path = "api/messages" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await SendAsync<List<MessageDto>>(HttpMethod.Get, path);
    }

    /// <summary>Отправка по HTTP (ТЗ 6.1): сервер сохранит и рассылет по TCP (ТЗ 5.7).</summary>
    public async Task<MessageDto> SendMessageAsync(SendMessageRequest request) =>
        await SendAsync<MessageDto>(HttpMethod.Post, "api/messages", request);

    public async Task LogoutAsync()
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "api/auth/logout");
        using HttpResponseMessage response = await SendCoreAsync(request);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            string body = await ReadBodyAsync(response);
            throw new ApiClientException((int)response.StatusCode,
                ExtractError(body) ?? $"Ожидался ответ 204, получен {response.StatusCode}");
        }
        Token = null;
        _http.DefaultRequestHeaders.Remove("Authorization");
    }

    public void Dispose() => _http.Dispose();

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        using HttpRequestMessage request = new(method, path);
        if (body != null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, Protocol.Json), Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await SendCoreAsync(request);
        string json = await ReadBodyAsync(response);
        if (!response.IsSuccessStatusCode)
            throw new ApiClientException((int)response.StatusCode,
                ExtractError(json) ?? $"HTTP {(int)response.StatusCode}");
        return JsonSerializer.Deserialize<T>(json, Protocol.Json)!;
    }

    /// <summary>Сетевой сбой превращает в ApiClientException(0, ...) с понятным текстом (ТЗ 6.1).</summary>
    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request)
    {
        try { return await _http.SendAsync(request); }
        catch (HttpRequestException ex) { throw new ApiClientException(0, $"Сервер недоступен: {ex.Message}"); }
        catch (TaskCanceledException) { throw new ApiClientException(0, "Сервер недоступен: истёк срок ожидания ответа"); }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        byte[] bytes = await response.Content.ReadAsByteArrayAsync();
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? ExtractError(string json)
    {
        try { return JsonSerializer.Deserialize<ErrorDto>(json, Protocol.Json)?.Error; }
        catch (JsonException) { return null; }
    }
}