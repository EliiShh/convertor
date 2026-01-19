using System.Diagnostics;
using ConvertorGDAL.Api.Configuration;
using ConvertorGDAL.Api.Models;
using Microsoft.Extensions.Options;
using OSGeo.GDAL;

namespace ConvertorGDAL.Api.Services;

/// <summary>
/// High-performance GDAL converter using Kakadu (JP2KAK) driver.
/// Optimized for maximum speed with lossless quality.
/// </summary>
public class GdalKakaduConverter : IGdalConverter
{
    private readonly ILogger<GdalKakaduConverter> _logger;
    private readonly GdalSettings _gdalSettings;
    private readonly Jp2Settings _jp2Settings;
    private readonly ConversionSettings _conversionSettings;
    private readonly object _initLock = new();
    private bool _initialized;

    public GdalKakaduConverter(
        ILogger<GdalKakaduConverter> logger,
        IOptions<GdalSettings> gdalSettings,
        IOptions<Jp2Settings> jp2Settings,
        IOptions<ConversionSettings> conversionSettings)
    {
        _logger = logger;
        _gdalSettings = gdalSettings.Value;
        _jp2Settings = jp2Settings.Value;
        _conversionSettings = conversionSettings.Value;
    }

    /// <inheritdoc />
    public void Initialize()
    {
        lock (_initLock)
        {
            if (_initialized) return;

            _logger.LogInformation("Initializing GDAL with Kakadu driver...");

            // Register all GDAL drivers
            Gdal.AllRegister();

            // Apply GDAL configuration options
            foreach (var (key, value) in _gdalSettings.GetConfigOptions())
            {
                Gdal.SetConfigOption(key, value);
                _logger.LogDebug("Set GDAL config: {Key}={Value}", key, value);
            }

            // Check if JP2KAK driver is available
            var jp2kakDriver = Gdal.GetDriverByName("JP2KAK");
            if (jp2kakDriver != null)
            {
                _logger.LogInformation("Kakadu JP2KAK driver detected - using high-performance mode");
            }
            else
            {
                var jp2OpenJpegDriver = Gdal.GetDriverByName("JP2OpenJPEG");
                if (jp2OpenJpegDriver != null)
                {
                    _logger.LogWarning("JP2KAK driver not found, falling back to JP2OpenJPEG");
                }
                else
                {
                    throw new InvalidOperationException("No JP2 driver available (neither JP2KAK nor JP2OpenJPEG)");
                }
            }

            // Ensure temp directory exists
            Directory.CreateDirectory(_conversionSettings.TempDir);

            _initialized = true;
            _logger.LogInformation("GDAL initialized successfully. Version: {Version}", GetGdalVersion());
        }
    }

    /// <inheritdoc />
    public string? GetGdalVersion()
    {
        try
        {
            return Gdal.VersionInfo("RELEASE_NAME");
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<(bool IsValid, string? ErrorMessage, long FileSize)> ValidateInputFileAsync(
        string inputPath, 
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            if (!File.Exists(inputPath))
            {
                return (false, $"Input file does not exist: {inputPath}", 0L);
            }

            var fileInfo = new FileInfo(inputPath);
            var fileSize = fileInfo.Length;

            try
            {
                using var dataset = Gdal.Open(inputPath, Access.GA_ReadOnly);
                if (dataset == null)
                {
                    return (false, "Failed to open file as raster dataset", fileSize);
                }

                return (true, null, fileSize)!;
            }
            catch (Exception ex)
            {
                return (false, $"Invalid raster file: {ex.Message}", fileSize);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ConversionResult> ConvertAsync(
        ConversionJob job, 
        CancellationToken cancellationToken = default)
    {
        Initialize();

        var stopwatch = Stopwatch.StartNew();
        job.Status = ConversionStatus.Running;
        job.StartedAt = DateTime.UtcNow;

        // Create unique output filename in temp directory
        var outputFileName = $"{job.JobId}.jp2";
        var outputPath = Path.Combine(_conversionSettings.TempDir, outputFileName);
        job.OutputPath = outputPath;

        _logger.LogInformation(
            "Starting conversion for job {JobId}: {InputPath} -> {OutputPath}",
            job.JobId, job.InputPath, outputPath);

        try
        {
            // Run conversion in thread pool to avoid blocking
            await Task.Run(() => PerformConversion(job, outputPath, cancellationToken), cancellationToken);

            // Verify output exists and has size
            if (!File.Exists(outputPath))
            {
                throw new InvalidOperationException("Output file was not created");
            }

            var outputInfo = new FileInfo(outputPath);
            job.OutputSizeBytes = outputInfo.Length;

            if (job.OutputSizeBytes == 0)
            {
                throw new InvalidOperationException("Output file is empty");
            }

            // Success
            job.Status = ConversionStatus.Completed;
            job.CompletedAt = DateTime.UtcNow;
            stopwatch.Stop();

            var compressionRatio = job.InputSizeBytes > 0 
                ? (double)job.InputSizeBytes / job.OutputSizeBytes 
                : 0;

            _logger.LogInformation(
                "Conversion completed for job {JobId} in {Duration:F2}s. " +
                "Input: {InputMb:F2}MB, Output: {OutputMb:F2}MB, Ratio: {Ratio:F2}x",
                job.JobId,
                stopwatch.Elapsed.TotalSeconds,
                job.InputSizeBytes / (1024.0 * 1024.0),
                job.OutputSizeBytes / (1024.0 * 1024.0),
                compressionRatio);

            return new ConversionResult
            {
                Success = true,
                Job = job,
                DurationSeconds = stopwatch.Elapsed.TotalSeconds,
                OutputPath = outputPath
            };
        }
        catch (OperationCanceledException)
        {
            job.Status = ConversionStatus.Cancelled;
            job.ErrorMessage = "Operation was cancelled";
            job.CompletedAt = DateTime.UtcNow;
            stopwatch.Stop();

            CleanupPartialOutput(outputPath);

            return new ConversionResult
            {
                Success = false,
                Job = job,
                DurationSeconds = stopwatch.Elapsed.TotalSeconds
            };
        }
        catch (Exception ex)
        {
            job.Status = ConversionStatus.Failed;
            job.ErrorMessage = ex.Message;
            job.CompletedAt = DateTime.UtcNow;
            stopwatch.Stop();

            _logger.LogError(ex, 
                "Conversion failed for job {JobId} after {Duration:F2}s: {Error}",
                job.JobId, stopwatch.Elapsed.TotalSeconds, ex.Message);

            CleanupPartialOutput(outputPath);

            return new ConversionResult
            {
                Success = false,
                Job = job,
                DurationSeconds = stopwatch.Elapsed.TotalSeconds
            };
        }
    }

    /// <summary>
    /// Perform the actual GDAL conversion using Kakadu driver.
    /// </summary>
    private void PerformConversion(ConversionJob job, string outputPath, CancellationToken cancellationToken)
    {
        // Open input dataset
        using var inputDataset = Gdal.Open(job.InputPath, Access.GA_ReadOnly);
        if (inputDataset == null)
        {
            throw new InvalidOperationException($"Failed to open input file: {job.InputPath}");
        }

        // Get the JP2 driver (prefer JP2KAK for Kakadu, fallback to JP2OpenJPEG)
        var driver = Gdal.GetDriverByName("JP2KAK") ?? Gdal.GetDriverByName("JP2OpenJPEG");
        if (driver == null)
        {
            throw new InvalidOperationException("No JP2 driver available");
        }

        var driverName = driver.ShortName;
        _logger.LogDebug("Using driver: {Driver}", driverName);

        // Build creation options based on driver
        var creationOptions = BuildCreationOptions(job, driverName);

        _logger.LogDebug("Creation options: {Options}", string.Join(", ", creationOptions));

        cancellationToken.ThrowIfCancellationRequested();

        // Perform the conversion using CreateCopy (more efficient for large files)
        using var outputDataset = driver.CreateCopy(
            outputPath,
            inputDataset,
            0, // not strict
            creationOptions,
            new Gdal.GDALProgressFuncDelegate(ProgressCallback),
            $"Converting {Path.GetFileName(job.InputPath)}");

        if (outputDataset == null)
        {
            var lastError = Gdal.GetLastErrorMsg();
            throw new InvalidOperationException($"Failed to create output file: {lastError}");
        }

        // Flush to ensure all data is written
        outputDataset.FlushCache();
    }

    /// <summary>
    /// Build creation options based on driver type and job settings.
    /// </summary>
    private string[] BuildCreationOptions(ConversionJob job, string driverName)
    {
        var options = new List<string>();

        if (driverName == "JP2KAK")
        {
            // Kakadu-specific options for maximum speed with lossless quality
            var quality = job.Quality ?? _jp2Settings.Quality;
            var blockSize = job.BlockSize ?? _jp2Settings.BlockXSize;

            if (_jp2Settings.Reversible || quality >= 100)
            {
                // Lossless mode
                options.Add("Creversible=yes");
                options.Add("QUALITY=100");
            }
            else
            {
                options.Add($"QUALITY={quality}");
            }

            options.Add($"BLOCKXSIZE={blockSize}");
            options.Add($"BLOCKYSIZE={blockSize}");
            options.Add("FLUSH=YES");
            options.Add($"Clevels={_jp2Settings.ResolutionLevels - 1}");
            options.Add($"Corder={_jp2Settings.ProgressionOrder}");
            options.Add($"Cblk={{{_jp2Settings.CodeblockWidth},{_jp2Settings.CodeblockHeight}}}");
            options.Add("Clayers=1");

            if (_jp2Settings.UseLazyCoding)
            {
                // BYPASS mode for faster encoding
                options.Add("Cmodes=BYPASS");
            }
        }
        else
        {
            // JP2OpenJPEG fallback options
            var quality = job.Quality ?? _jp2Settings.Quality;
            var blockSize = job.BlockSize ?? _jp2Settings.BlockXSize;

            options.Add($"QUALITY={quality}");
            options.Add($"BLOCKXSIZE={blockSize}");
            options.Add($"BLOCKYSIZE={blockSize}");
            options.Add($"REVERSIBLE={(_jp2Settings.Reversible ? "YES" : "NO")}");
            options.Add($"RESOLUTIONS={_jp2Settings.ResolutionLevels}");
            options.Add($"PROGRESSION={_jp2Settings.ProgressionOrder}");
            options.Add($"CODEBLOCK_WIDTH={_jp2Settings.CodeblockWidth}");
            options.Add($"CODEBLOCK_HEIGHT={_jp2Settings.CodeblockHeight}");
            options.Add($"NUM_THREADS={_gdalSettings.NumThreads}");
        }

        return options.ToArray();
    }

    /// <summary>
    /// GDAL progress callback.
    /// </summary>
    private int ProgressCallback(double complete, IntPtr message, IntPtr data)
    {
        if (complete > 0 && complete < 1)
        {
            _logger.LogDebug("Conversion progress: {Progress:P0}", complete);
        }
        return 1; // Continue
    }

    /// <summary>
    /// Clean up partial output file on failure.
    /// </summary>
    private void CleanupPartialOutput(string outputPath)
    {
        try
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
                _logger.LogDebug("Cleaned up partial output: {Path}", outputPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cleanup partial output: {Path}", outputPath);
        }
    }
}
