using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Balsoft.Hive.BDC.App.Services;

/// <summary>Outcome of a loopback API call — either data, or a clean "unreachable" reason.</summary>
public sealed record ApiResult<T>(T? Data, bool Reachable, string? Error)
{
    public static ApiResult<T> Ok(T data) => new(data, true, null);
    public static ApiResult<T> Down(string reason) => new(default, false, reason);
}

/// <summary>
/// Talks to the service's loopback status API. Discovers the endpoint from
/// %ProgramData%\HiveBDC\app-endpoint.json ({port, token}) — re-read on every
/// call because the service mints a fresh port + token on each start — and issues
/// bearer-authed calls to http://127.0.0.1:{port}, each naming the Windows account of the
/// app for the service's log. Every failure mode (file missing, connection refused,
/// timeout, bad JSON) is turned into a "service not running / not reachable" result
/// rather than an exception. It never sees invoice content: the invoice API answers it
/// for companies and letterheads only.
/// </summary>
public sealed class LoopbackClient
{
    private static readonly string EndpointPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "HiveBDC", "app-endpoint.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // Write path: omit null properties so a blank ClientSecret is simply absent
    // (the service reads "absent secret" as "keep the stored one").
    private static readonly JsonSerializerOptions JsonWriteOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Fast fail for the polling GETs; a generous window for POSTs (the SharePoint
    // test performs a real Graph round-trip and can take several seconds).
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly HttpClient _httpLong = new() { Timeout = TimeSpan.FromSeconds(60) };

    public Task<ApiResult<StatusDto>> GetStatusAsync(CancellationToken ct = default)
        => GetAsync<StatusDto>("/status", ct);

    public Task<ApiResult<MetricsDto>> GetMetricsAsync(int recent = 20, CancellationToken ct = default)
        => GetAsync<MetricsDto>($"/metrics?recent={recent}", ct);

    public Task<ApiResult<LogsDto>> GetLogsAsync(int tail, CancellationToken ct = default)
        => GetAsync<LogsDto>($"/logs?tail={tail}", ct);

    /// <summary>GET /config — full current settings (client secret is never returned).</summary>
    public Task<ApiResult<ConfigDto>> GetConfigAsync(CancellationToken ct = default)
        => GetAsync<ConfigDto>("/config", ct);

    /// <summary>POST /config — persist settings. Returns {ok, errors[]} even on a 400 validation reply.</summary>
    public Task<ApiResult<SaveConfigResult>> SaveConfigAsync(ConfigDto config, CancellationToken ct = default)
        => PostAsync<SaveConfigResult>("/config", config, ct);

    /// <summary>POST /config/test-sharepoint — dry-run a connection for one company's target
    /// (tested against the STORED shared auth; a blank secret in the request reuses it).</summary>
    public Task<ApiResult<TestSharePointResult>> TestSharePointAsync(TestSharePointRequestDto request, CancellationToken ct = default)
        => PostAsync<TestSharePointResult>("/config/test-sharepoint", request, ct);

    /// <summary>POST /config/test-mail — dry-run the mail app registration and sender mailbox.
    /// Sends no mail; a blank secret in the request reuses the stored one.</summary>
    public Task<ApiResult<TestMailResult>> TestMailAsync(TestMailRequestDto request, CancellationToken ct = default)
        => PostAsync<TestMailResult>("/config/test-mail", request, ct);

    /// <summary>POST /license — validate + install an uploaded .lic. Returns {ok,state,message,…}
    /// even on a 400 rejection (bad signature / wrong tenant / expired).</summary>
    public Task<ApiResult<LicenseUploadResult>> UploadLicenseAsync(LicenseUploadRequestDto request, CancellationToken ct = default)
        => PostAsync<LicenseUploadResult>("/license", request, ct);

    /// <summary>POST /config/test-docuware: sign in and list the file cabinets. A blank secret uses the stored one.</summary>
    public Task<ApiResult<TestDocuWareResult>> TestDocuWareAsync(DocuWareRequestDto request, CancellationToken ct = default)
        => PostAsync<TestDocuWareResult>("/config/test-docuware", request, ct);

    /// <summary>POST /config/docuware-fields: the fields of one file cabinet, for "Import fields".</summary>
    public Task<ApiResult<DocuWareFieldsResult>> DocuWareFieldsAsync(DocuWareRequestDto request, CancellationToken ct = default)
        => PostAsync<DocuWareFieldsResult>("/config/docuware-fields", request, ct);

    /// <summary>GET /sources: the document systems inbound flows can read from, with the settings each one needs.</summary>
    public Task<ApiResult<SourcesDto>> GetSourcesAsync(CancellationToken ct = default)
        => GetAsync<SourcesDto>("/sources", ct);

    /// <summary>POST /sources/choices: the values of one dropdown, read from the document system itself.</summary>
    public Task<ApiResult<SourceChoicesResult>> SourceChoicesAsync(SourceRequestDto request, CancellationToken ct = default)
        => PostAsync<SourceChoicesResult>("/sources/choices", request, ct);

    /// <summary>POST /sources/sample: one ready record, for the column preview.</summary>
    public Task<ApiResult<SourceSampleResult>> SourceSampleAsync(SourceRequestDto request, CancellationToken ct = default)
        => PostAsync<SourceSampleResult>("/sources/sample", request, ct);

    /// <summary>POST /sources/preview: the CSV one ready record makes with the columns on screen (1.11.0 and later).</summary>
    public Task<ApiResult<SourceSampleResult>> SourcePreviewAsync(SourceRequestDto request, CancellationToken ct = default)
        => PostAsync<SourceSampleResult>("/sources/preview", request, ct);

    /// <summary>GET /targets: the destination kinds outbound documents can go to, with what each needs.</summary>
    public Task<ApiResult<TargetsDto>> GetTargetsAsync(CancellationToken ct = default)
        => GetAsync<TargetsDto>("/targets", ct);

    /// <summary>POST /targets/choices: the values of one dropdown or the field rows of a destination.</summary>
    public Task<ApiResult<SourceChoicesResult>> TargetChoicesAsync(SourceRequestDto request, CancellationToken ct = default)
        => PostAsync<SourceChoicesResult>("/targets/choices", request, ct);

    /// <summary>GET /connections/kinds: the kinds of sign-in kept under Connections.</summary>
    public Task<ApiResult<ConnectionKindsDto>> GetConnectionKindsAsync(CancellationToken ct = default)
        => GetAsync<ConnectionKindsDto>("/connections/kinds", ct);

    /// <summary>POST /connections/test: signs in with the values on the form; a blank secret uses the stored one.</summary>
    public Task<ApiResult<ConnectionTestResultDto>> TestConnectionAsync(ConnectionTestRequestDto request, CancellationToken ct = default)
        => PostAsync<ConnectionTestResultDto>("/connections/test", request, ct);

    /// <summary>GET /history: the steps of one document (by id or number), or the newest steps of all documents.</summary>
    public Task<ApiResult<HistoryDto>> GetHistoryAsync(string? search, int limit = 500, CancellationToken ct = default)
        => GetAsync<HistoryDto>($"/history?limit={limit}&search={Uri.EscapeDataString(search ?? "")}", ct);

    /// <summary>GET /history/attention: documents whose last step failed or is waiting.</summary>
    public Task<ApiResult<HistoryDto>> GetAttentionAsync(int limit = 200, CancellationToken ct = default)
        => GetAsync<HistoryDto>($"/history/attention?limit={limit}", ct);

    /// <summary>POST /history/retry: put a failed document's files back into its input folder.</summary>
    public Task<ApiResult<RetryResult>> RetryAsync(string documentId, CancellationToken ct = default)
        => PostAsync<RetryResult>("/history/retry", new RetryRequestDto { DocumentId = documentId }, ct);

    /// <summary>The Windows account of this app, which the service writes into its log next to each change.</summary>
    private static readonly string DashboardUser = $"{Environment.UserDomainName}\\{Environment.UserName}";
    private const string UserHeader = "X-HiveBDC-User";

    /// <summary>
    /// Any method with a JSON body or the bytes of a file; the answer is read on every status, so a refusal brings its code
    /// and message. Only a missing endpoint file or a transport failure is "not reachable".
    /// </summary>
    public async Task<ApiReply> CallAsync(HttpMethod method, string route, object? body = null, byte[]? raw = null, CancellationToken ct = default)
    {
        var endpoint = ReadEndpoint();
        if (endpoint is null) return new ApiReply(0, null, [], null, false, "Service not running (no endpoint file).");
        try
        {
            using var req = new HttpRequestMessage(method, $"http://127.0.0.1:{endpoint.Port}{route}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            req.Headers.TryAddWithoutValidation(UserHeader, DashboardUser);
            if (raw is not null) req.Content = new ByteArrayContent(raw);
            else if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body, JsonWriteOpts), Encoding.UTF8, "application/json");
            using var resp = await _httpLong.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            string? type = resp.Content.Headers.ContentType?.MediaType;
            System.Text.Json.Nodes.JsonNode? json = null;
            if (bytes.Length > 0 && (type is null || type == "application/json"))
            {
                try { json = System.Text.Json.Nodes.JsonNode.Parse(bytes); }
                catch (JsonException) { json = null; }
            }
            return new ApiReply((int)resp.StatusCode, json, bytes, type, true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Failed($"{method} {route}", ex.Message);
            return new ApiReply(0, null, [], null, false, "Service not reachable.");
        }
    }

    private async Task<ApiResult<T>> GetAsync<T>(string route, CancellationToken ct)
    {
        var endpoint = ReadEndpoint();
        if (endpoint is null)
            return ApiResult<T>.Down("Service not running (no endpoint file).");

        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, $"http://127.0.0.1:{endpoint.Port}{route}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            req.Headers.TryAddWithoutValidation(UserHeader, DashboardUser);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode)
                return ApiResult<T>.Down($"Service returned {(int)resp.StatusCode}.");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct);
            return data is null
                ? ApiResult<T>.Down("Service returned an empty response.")
                : ApiResult<T>.Ok(data);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Connection refused (service stopped), timeout, malformed JSON — all just "not reachable".
            return ApiResult<T>.Down("Service not reachable.");
        }
    }

    /// <summary>
    /// POST <paramref name="body"/> as JSON and deserialize the reply. The reply body is read on
    /// BOTH success and 400 responses, because a 400 still carries a structured {ok:false, errors}
    /// payload the caller needs. Only transport-level failures (no service, refused, timeout,
    /// unparseable body) become a "not reachable" result — never an exception.
    /// </summary>
    private async Task<ApiResult<T>> PostAsync<T>(string route, object body, CancellationToken ct)
    {
        var endpoint = ReadEndpoint();
        if (endpoint is null)
            return ApiResult<T>.Down("Service not running (no endpoint file).");

        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Post, $"http://127.0.0.1:{endpoint.Port}{route}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            req.Headers.TryAddWithoutValidation(UserHeader, DashboardUser);
            req.Content = new StringContent(
                JsonSerializer.Serialize(body, JsonWriteOpts), Encoding.UTF8, "application/json");

            using var resp = await _httpLong.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct);
            return data is null
                ? ApiResult<T>.Down("Service returned an empty response.")
                : ApiResult<T>.Ok(data);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ApiResult<T>.Down("Service not reachable.");
        }
    }

    private static EndpointFile? ReadEndpoint()
    {
        try
        {
            if (!File.Exists(EndpointPath)) return null;
            var json = File.ReadAllText(EndpointPath);
            var ep = JsonSerializer.Deserialize<EndpointFile>(json, JsonOpts);
            AppLog.Recovered("Reading the service endpoint file");
            return ep is { Port: > 0, Token.Length: > 0 } ? ep : null;
        }
        catch (Exception ex)
        {
            AppLog.Failed("Reading the service endpoint file", ex.Message);
            return null;
        }
    }
}