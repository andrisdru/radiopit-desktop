using System.Net;

namespace RadioPit.Core.Api;

/// <summary>Every error is a status code with { "error": "…" } (docs ch. 2 "Errors").</summary>
public sealed class RadioPitApiException(HttpStatusCode status, string? error)
    : Exception($"RadioPit API {(int)status}: {error ?? status.ToString()}")
{
    public HttpStatusCode Status { get; } = status;
    public string? Error { get; } = error;
    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;
    public bool IsRateLimited => (int)Status == 429;
    public bool IsTransient => (int)Status >= 500 || Status == HttpStatusCode.RequestTimeout;
}
