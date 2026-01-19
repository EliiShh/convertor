using Microsoft.Extensions.Options;

namespace ConvertorGDAL.Api.Services;

/// <summary>
/// Result of an upload operation.
/// </summary>
public class UploadResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public int? StatusCode { get; set; }
    public string? Response { get; set; }
}

/// <summary>
/// Interface for file upload service.
/// </summary>
public interface IUploadService
{
    /// <summary>
    /// Upload a file to the downstream service.
    /// </summary>
    Task<UploadResult> UploadFileAsync(
        string filePath,
        string? downstreamUrl,
        string jobId,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// HTTP streaming upload service with retry support.
/// </summary>
public class HttpUploadService : IUploadService
{
    private readonly ILogger<HttpUploadService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Configuration.UploadSettings _settings;

    public HttpUploadService(
        ILogger<HttpUploadService> logger,
        IHttpClientFactory httpClientFactory,
        IOptions<Configuration.UploadSettings> settings)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
    }

    public async Task<UploadResult> UploadFileAsync(
        string filePath,
        string? downstreamUrl,
        string jobId,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken = default)
    {
        var url = downstreamUrl ?? _settings.DownstreamUrl;
        
        _logger.LogInformation("Uploading file {FilePath} to {Url} for job {JobId}",
            filePath, url, jobId);

        for (int attempt = 0; attempt <= _settings.RetryCount; attempt++)
        {
            try
            {
                if (attempt > 0)
                {
                    _logger.LogInformation("Retry attempt {Attempt} for job {JobId}",
                        attempt, jobId);
                    await Task.Delay(TimeSpan.FromSeconds(_settings.RetryDelaySeconds), cancellationToken);
                }

                var result = await UploadWithStreamingAsync(filePath, url, jobId, metadata, cancellationToken);
                
                if (result.Success)
                {
                    return result;
                }

                // Don't retry on 4xx errors
                if (result.StatusCode.HasValue && result.StatusCode >= 400 && result.StatusCode < 500)
                {
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Upload attempt {Attempt} failed for job {JobId}: {Error}",
                    attempt, jobId, ex.Message);
                
                if (attempt == _settings.RetryCount)
                {
                    return new UploadResult
                    {
                        Success = false,
                        ErrorMessage = ex.Message
                    };
                }
            }
        }

        return new UploadResult
        {
            Success = false,
            ErrorMessage = "Max retries exceeded"
        };
    }

    private async Task<UploadResult> UploadWithStreamingAsync(
        string filePath,
        string url,
        string jobId,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken)
    {
        using var httpClient = _httpClientFactory.CreateClient("Upload");
        httpClient.Timeout = TimeSpan.FromSeconds(_settings.TimeoutSeconds);

        await using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: _settings.ChunkSizeBytes,
            useAsync: true);

        using var content = new MultipartFormDataContent();
        using var streamContent = new StreamContent(fileStream, _settings.ChunkSizeBytes);
        
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(streamContent, "file", Path.GetFileName(filePath));
        content.Add(new StringContent(jobId), "job_id");

        if (metadata != null)
        {
            var metadataJson = System.Text.Json.JsonSerializer.Serialize(metadata);
            content.Add(new StringContent(metadataJson), "metadata");
        }

        var response = await httpClient.PostAsync(url, content, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            _logger.LogInformation("Upload completed for job {JobId}", jobId);
            return new UploadResult
            {
                Success = true,
                StatusCode = (int)response.StatusCode,
                Response = responseBody
            };
        }

        _logger.LogWarning("Upload failed for job {JobId}: {StatusCode} - {Response}",
            jobId, response.StatusCode, responseBody);
        
        return new UploadResult
        {
            Success = false,
            StatusCode = (int)response.StatusCode,
            ErrorMessage = responseBody
        };
    }
}
