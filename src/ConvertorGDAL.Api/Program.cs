using ConvertorGDAL.Api.Configuration;
using ConvertorGDAL.Api.Endpoints;
using ConvertorGDAL.Api.Services;
using Prometheus;
using Serilog;
using Serilog.Formatting.Compact;

// ============================================================================
// Serilog Configuration
// ============================================================================
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter())
    .CreateLogger();

try
{
    Log.Information("Starting GDAL JP2 Conversion Service (C# / .NET 6 / Kakadu)");

    var builder = WebApplication.CreateBuilder(args);

    // ============================================================================
    // Configuration
    // ============================================================================
    builder.Services.Configure<GdalSettings>(builder.Configuration.GetSection(GdalSettings.SectionName));
    builder.Services.Configure<Jp2Settings>(builder.Configuration.GetSection(Jp2Settings.SectionName));
    builder.Services.Configure<ConversionSettings>(builder.Configuration.GetSection(ConversionSettings.SectionName));
    builder.Services.Configure<UploadSettings>(builder.Configuration.GetSection(UploadSettings.SectionName));

    // ============================================================================
    // Services
    // ============================================================================
    
    // Serilog
    builder.Host.UseSerilog();
    
    // GDAL Converter (singleton for GDAL initialization)
    builder.Services.AddSingleton<IGdalConverter, GdalKakaduConverter>();
    
    // Job Manager (singleton for state management)
    builder.Services.AddSingleton<ConversionJobManager>();
    
    // Upload Service
    builder.Services.AddTransient<IUploadService, HttpUploadService>();
    
    // HTTP Client Factory
    builder.Services.AddHttpClient("Upload", client =>
    {
        client.Timeout = TimeSpan.FromMinutes(60);
        client.DefaultRequestHeaders.Add("User-Agent", "GDAL-JP2-Converter/2.0");
    });

    // OpenAPI / Swagger
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new()
        {
            Title = "GDAL JP2 Conversion Service",
            Version = "v2.0.0",
            Description = "High-performance image conversion microservice using GDAL with Kakadu encoder"
        });
    });

    // ============================================================================
    // Build Application
    // ============================================================================
    var app = builder.Build();

    // Initialize GDAL on startup
    var converter = app.Services.GetRequiredService<IGdalConverter>();
    converter.Initialize();

    // Create temp directories
    var conversionSettings = app.Configuration.GetSection(ConversionSettings.SectionName).Get<ConversionSettings>();
    if (conversionSettings != null)
    {
        Directory.CreateDirectory(conversionSettings.TempDir);
        Directory.CreateDirectory(conversionSettings.OutputDir);
    }

    // ============================================================================
    // Middleware Pipeline
    // ============================================================================
    
    // Swagger UI (always enabled for this service)
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "GDAL JP2 Converter v2.0");
        c.RoutePrefix = "swagger";
    });

    // Request logging
    app.UseSerilogRequestLogging();

    // ============================================================================
    // Endpoints
    // ============================================================================
    app.MapConversionEndpoints();

    // ============================================================================
    // Run
    // ============================================================================
    Log.Information("Service started successfully");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
