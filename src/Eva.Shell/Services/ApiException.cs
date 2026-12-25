using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>
/// Non-success answer from a backend REST endpoint. The backend's uniform error body is
/// <c>{"error": "message"}</c> (§9 shapes); <see cref="StatusCode"/> drives the widget's
/// honest branches (409 = mic-owner conflict / superseded state, 501 = platform cannot,
/// 503 = device/service unavailable, 400 = validation). Message is surfaced as-is — the
/// backend owns the user-facing wording.
/// </summary>
public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }
}

/// <summary>
/// Shared response parsing for the shell's REST clients: success → typed body, failure →
/// <see cref="ApiException"/> carrying the backend's <c>{"error": …}</c> message (with the
/// status line as fallback). ONE implementation so the error shape never drifts (§9).
/// </summary>
internal static class ApiErrors
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<T>(Json, ct);
            return body ?? throw new ApiException((int)response.StatusCode, "empty API response");
        }

        throw await ToExceptionAsync(response, ct);
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw await ToExceptionAsync(response, ct);
    }

    public static async Task<ApiException> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var fallback = $"HTTP {status}: {response.ReasonPhrase}";

        string? detail = null;
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
            {
                detail = error.ValueKind switch
                {
                    JsonValueKind.String => error.GetString(),
                    // the documented sidecar shape {"error": {"message", …}} is tolerated
                    JsonValueKind.Object when error.TryGetProperty("message", out var message)
                        && message.ValueKind == JsonValueKind.String => message.GetString(),
                    _ => null,
                };
            }
        }
        catch (Exception)
        {
            // no body / not JSON — surface the status line
        }

        return new ApiException(status, string.IsNullOrWhiteSpace(detail) ? fallback : detail!);
    }
}