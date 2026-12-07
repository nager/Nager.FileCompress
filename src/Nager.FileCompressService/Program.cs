using Microsoft.Extensions.Options;
using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Jobs;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Optimizer;
using Nager.FileCompressService.Services;
using Quartz;
using Serilog;
using Serilog.Events;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

// Setup commands (e.g. /install). Other arguments (e.g. --FileProcessor:AnalyzeOnly=true) are passed to the host configuration.
if (args.Length > 0 && args[0].StartsWith('/'))
{
    var serviceName = "Nager.FileCompressService";

    static void showHelp()
    {
        Console.WriteLine("""
                ==========================================================
                Nager FileCompress Service - Command Line Setup Options
                ==========================================================

                Usage:
                  Nager.FileCompressService.exe [option]

                Options:
                  /install     Registers and starts the Windows Service.
                  /uninstall   Stops and removes the Windows Service.
                  /? , /help   Displays this help screen.

                Note: /install and /uninstall require Administrator privileges.
                """);
    }

    var command = args[0].ToLowerInvariant();

    if (command is "/?" or "/help")
    {
        showHelp();
        return;
    }

    if (command is not ("/install" or "/uninstall"))
    {
        Console.WriteLine($"Unknown option '{args[0]}'.");
        showHelp();
        Environment.ExitCode = 1;
        return;
    }

    if (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("/install and /uninstall are only supported on Windows.");
        Environment.ExitCode = 1;
        return;
    }

    if (!IsAdministrator())
    {
        Console.WriteLine("Administrator privileges are required to run this command.");
        Environment.ExitCode = 1;
        return;
    }

    if (command == "/install")
    {
        var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;

        // Register and start the service
        if (RunServiceControl(ServiceInstallHelper.BuildCreateArguments(serviceName, exePath)) == 0)
        {
            RunServiceControl(ServiceInstallHelper.BuildStartArguments(serviceName));
        }

        return;
    }

    // Stop and delete the service
    RunServiceControl(ServiceInstallHelper.BuildStopArguments(serviceName));
    RunServiceControl(ServiceInstallHelper.BuildDeleteArguments(serviceName));
    return;

    [SupportedOSPlatform("windows")]
    static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    static int RunServiceControl(string[] arguments)
    {
        var startInfo = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false
        };

        // ArgumentList escapes every argument correctly (e.g. the quoted binPath)
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            Console.WriteLine("sc.exe could not be started.");
            Environment.ExitCode = 1;
            return -1;
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            Console.WriteLine($"sc.exe {arguments[0]} failed with exit code {process.ExitCode}.");
            Environment.ExitCode = process.ExitCode;
        }

        return process.ExitCode;
    }
}

try
{
    var builder = Host.CreateApplicationBuilder(args);

    string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
    string logFilePath = Path.Combine(baseDirectory, "Logs", "log-.txt");
    string errorLogFilePath = Path.Combine(baseDirectory, "Logs", "error-log-.txt");

    Log.Logger = new LoggerConfiguration()
        .ReadFrom.Configuration(builder.Configuration)
        .WriteTo.Console() // Optional: remove if you don't need console output
        .WriteTo.File(
            path: logFilePath,
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 31,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
        )
        .WriteTo.File(
            path: errorLogFilePath,
            restrictedToMinimumLevel: LogEventLevel.Error,
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 31,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
        )
        .CreateLogger();

    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog();

    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "Nager File Compress Service";
    });

    builder.Services
        .AddOptions<FileProcessorOptions>()
        .Bind(builder.Configuration.GetSection(FileProcessorOptions.SectionName))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<FileProcessorOptions>, FileProcessorOptionsValidator>();

    builder.Services.AddSingleton<IImageOptimizer, NetVipsImageOptimizer>();
    builder.Services.AddSingleton<IFileCompressionHistoryService>(serviceProvider =>
    {
        var historyStore = serviceProvider.GetRequiredService<IOptions<FileProcessorOptions>>().Value.HistoryStore;

        // NtfsAds on other systems is rejected by the options validation at startup
        return historyStore == HistoryStore.NtfsAds && OperatingSystem.IsWindows()
            ? new NtfsAdsFileCompressionHistoryService()
            : new SqliteFileCompressionHistoryService();
    });
    builder.Services.AddTransient<IImageCompressionService, ImageCompressionService>();

    builder.Services.AddQuartz(q =>
    {
        var jobKey = new JobKey("FileCompressJob");

        q.AddJob<FileCompressJob>(opts => opts.WithIdentity(jobKey));

        if (Environment.UserInteractive)
        {
            q.AddTrigger(opts => opts
                .ForJob(jobKey)
                .WithIdentity("FileCompressStartupTrigger")
                .StartNow());
        }

        q.AddTrigger(opts => opts
            .ForJob(jobKey)
            .WithIdentity("FileCompressTrigger")
            .WithCronSchedule("0 0 2 * * ?")); // Daily at 02:00 AM
    });

    builder.Services.AddQuartzHostedService(options =>
    {
        options.WaitForJobsToComplete = false;
    });

    var host = builder.Build();

    // libvips writes warnings to stderr, which is not visible for a Windows Service
    LibvipsLogForwarder.Forward(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("libvips"));

    // Fails here (logged as fatal) if the native libvips library cannot be loaded
    var imageEngineInfo = $"libvips {NetVipsImageOptimizer.LibraryVersion}";

    // --- CONFIGURATION LOGGING ---
    var logger = host.Services.GetRequiredService<ILogger<Program>>();
    // Throws an OptionsValidationException with all configuration errors
    var options = host.Services.GetRequiredService<IOptions<FileProcessorOptions>>().Value;

    var imageOptimizer = host.Services.GetRequiredService<IImageOptimizer>();
    var effectiveParallelism = ImageCompressionService.GetMaxDegreeOfParallelism(options.MaxDegreeOfParallelism, imageOptimizer.MaxDegreeOfParallelism);
    var actualParallelism = options.MaxDegreeOfParallelism == 0
        ? $"{effectiveParallelism} files at the same time (decided by the image engine)"
        : $"{effectiveParallelism} files at the same time (configured limit {options.MaxDegreeOfParallelism}, image engine {imageOptimizer.MaxDegreeOfParallelism})";

    string extensionsInfo = "None configured";
    string qualityInfo = "N/A";
    string formatInfo = "NOT SET";
    string minimumSavingsInfo = "N/A";
    string keepInfo = "No (Original files will be DELETED after processing!)";

    if (options.ImageOptimizer != null)
    {
        var opt = options.ImageOptimizer;

        if (opt.FileExtensions != null && opt.FileExtensions.Length > 0)
        {
            extensionsInfo = string.Join(", ", opt.FileExtensions);
        }

        qualityInfo = $"{opt.Quality}%";

        if (opt.OutputFormat is not null)
        {
            formatInfo = opt.OutputFormat.Value.ToString().ToUpperInvariant();
        }

        minimumSavingsInfo = $"> {opt.MinimumSavingsPercentage}%";

        if (opt.KeepOriginal)
        {
            keepInfo = "YES (Original files will be NOT DELETED)";
        }
    }

    logger.LogInformation(
        "\n======================================================================\n" +
        " Nager File Compress Service - Starting Up\n" +
        "======================================================================\n" +
        " [Service Mode]           {Mode}\n" +
        " [Source Directory]       {SourceDir}\n" +
        " [Max Parallelism]        {Parallelism}\n" +
        " [History Store]          {HistoryStore}\n" +
        "----------------------------------------------------------------------\n" +
        " Engine Settings (ImageOptimizer):\n" +
        " [Image Engine]           {ImageEngine}\n" +
        " [Target Extensions]      {Extensions}\n" +
        " [Compression Quality]    {Quality}\n" +
        " [Output Format]          {OutputFormat}\n" +
        " [Minimum Savings]        {MinimumSavings}\n" +
        " [Keep Originals]         {KeepOriginal}\n" +
        "======================================================================",
        options.AnalyzeOnly ? "ANALYZE ONLY (Dry Run - No files will be modified)" : "PRODUCTION (Files will be optimized)",
        string.IsNullOrEmpty(options.SourceDirectory) ? "NOT SET (Service might fail)" : options.SourceDirectory,
        actualParallelism,
        options.HistoryStore == HistoryStore.NtfsAds
            ? "NTFS alternate data stream 'nagerfilecompress' of every file"
            : "SQLite database compression_history.sqlite",
        imageEngineInfo,
        extensionsInfo,
        qualityInfo,
        formatInfo,
        minimumSavingsInfo,
        keepInfo
    );
    // --- CONFIGURATION LOGGING END ---

    host.Run();
}
catch (Exception exception)
{
    Log.Fatal(exception, "Service terminated unexpectedly");
    Console.Error.WriteLine(exception.Message);
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}
