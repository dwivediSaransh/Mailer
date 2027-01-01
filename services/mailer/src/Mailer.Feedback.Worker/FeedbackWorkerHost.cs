using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Mailer.Feedback.Worker;

/// <summary>
/// Coordinates configuration loading, fail-closed validation, console execution,
/// and opt-in Microsoft Generic Host Windows Service lifecycle for <see cref="SesFeedbackWorker"/>.
/// </summary>
public static class FeedbackWorkerHost
{
    public const string ServiceName = "Mailer.Feedback.Worker";
    public const string WindowsServiceFlag = "--windows-service";
    public const string ValidateConfigOnlyFlag = "--validate-config-only";
    public const string WindowsServiceSettingKey = "Mailer:Feedback:WindowsService";

    public static Task<int> RunAsync(
        string[] args,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            args,
            AwsSesFeedbackQueue.CreateDefault,
            static options => PostgresSesFeedbackPersistence.Create(options, TimeProvider.System),
            TimeProvider.System,
            Console.WriteLine,
            Console.Error.WriteLine,
            OperatingSystem.IsWindows,
            WindowsServiceHelpers.IsWindowsService,
            contentRootPath: null,
            environmentVariables: null,
            cancellationToken);

    public static async Task<int> RunAsync(
        string[] args,
        Func<SesFeedbackWorkerOptions, ISesFeedbackQueue> queueFactory,
        Func<SesFeedbackWorkerOptions, ISesFeedbackPersistence> persistenceFactory,
        TimeProvider clock,
        Action<string> writeOut,
        Action<string> writeError,
        Func<bool> isWindowsPlatform,
        Func<bool> isWindowsServiceProcess,
        string? contentRootPath = null,
        IReadOnlyDictionary<string, string?>? environmentVariables = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(queueFactory);
        ArgumentNullException.ThrowIfNull(persistenceFactory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(writeOut);
        ArgumentNullException.ThrowIfNull(writeError);
        ArgumentNullException.ThrowIfNull(isWindowsPlatform);
        ArgumentNullException.ThrowIfNull(isWindowsServiceProcess);

        bool? cliServiceMode;
        bool validateConfigOnly;
        string[] hostArgs;
        try
        {
            (cliServiceMode, validateConfigOnly, hostArgs) = ParseCliArguments(args);
        }
        catch (ArgumentException ex)
        {
            writeError(ex.Message);
            return 2;
        }

        bool isProcessService = isWindowsServiceProcess();
        string initialRoot = contentRootPath
            ?? (cliServiceMode == true || isProcessService
                ? AppContext.BaseDirectory
                : Directory.GetCurrentDirectory());

        Dictionary<string, string?> settings;
        try
        {
            settings = LoadConfiguration(initialRoot, environmentVariables);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            writeError(ex.Message);
            return 2;
        }

        bool configServiceMode;
        try
        {
            configServiceMode = ParseOptionalBool(settings, WindowsServiceSettingKey);
        }
        catch (InvalidOperationException ex)
        {
            writeError(ex.Message);
            return 2;
        }

        bool serviceModeRequested = cliServiceMode ?? (configServiceMode || isProcessService);
        if (serviceModeRequested && !isWindowsPlatform())
        {
            writeError("Mailer.Feedback.Worker Windows Service mode is only supported on Windows.");
            return 2;
        }

        string effectiveRoot = contentRootPath
            ?? (serviceModeRequested ? AppContext.BaseDirectory : Directory.GetCurrentDirectory());

        if (!string.Equals(effectiveRoot, initialRoot, StringComparison.Ordinal))
        {
            try
            {
                settings = LoadConfiguration(effectiveRoot, environmentVariables);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                writeError(ex.Message);
                return 2;
            }
        }

        SesFeedbackWorkerOptions options;
        try
        {
            options = SesFeedbackWorkerOptions.Parse(settings);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            writeError(ex.Message);
            return 2;
        }

        if (!options.LiveProviderRouteEnabled)
        {
            writeOut(
                $"Mailer.Feedback.Worker validated configuration for {options.Region} ({options.TenantId}/{options.AppId}/{options.StreamId}); " +
                "live provider route is disabled at release. Halting safely before creating AWS clients.");
            return 0;
        }

        if (options.RuntimeMode != RuntimeMode.Remote)
        {
            writeError("Mailer.Feedback.Worker requires RuntimeMode=Remote when LiveProviderRouteEnabled=true.");
            return 2;
        }

        if (validateConfigOnly)
        {
            writeOut(
                $"Mailer.Feedback.Worker validated configuration for {options.Region} ({options.TenantId}/{options.AppId}/{options.StreamId}) " +
                $"in {options.RuntimeMode} mode; exiting before constructing SQS, database, or Generic Host instances ({ValidateConfigOnlyFlag}). " +
                "Successful validation does not imply live connectivity.");
            return 0;
        }

        if (serviceModeRequested)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = hostArgs,
                ContentRootPath = effectiveRoot
            });

            builder.Services.AddWindowsService(serviceOptions =>
            {
                serviceOptions.ServiceName = ServiceName;
            });

            builder.Services.AddHostedService(_ => new SesFeedbackHostedService(
                options,
                queueFactory,
                persistenceFactory,
                clock,
                writeOut));

            using IHost host = builder.Build();
            await host.RunAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        EventHandler processExitHandler = (_, _) => cts.Cancel();

        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += processExitHandler;
        try
        {
            ISesFeedbackQueue queue = queueFactory(options);
            try
            {
                var worker = new SesFeedbackWorker(
                    options,
                    queue,
                    () => persistenceFactory(options),
                    clock,
                    writeOut);

                await worker.RunAsync(cts.Token).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                await DisposeQueueAsync(queue).ConfigureAwait(false);
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
        }
    }

    public static Dictionary<string, string?> LoadConfiguration(
        string rootPath,
        IReadOnlyDictionary<string, string?>? environmentVariables = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (string fileName in new[] { "appsettings.json", "appsettings.Development.json" })
        {
            string path = Path.Combine(rootPath, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            Flatten(document.RootElement, string.Empty, values);
        }

        if (environmentVariables is not null)
        {
            foreach (KeyValuePair<string, string?> entry in environmentVariables)
            {
                if (entry.Key.StartsWith("Mailer__", StringComparison.Ordinal))
                {
                    values[entry.Key.Replace("__", ":", StringComparison.Ordinal)] = entry.Value;
                }
            }
        }
        else
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && key.StartsWith("Mailer__", StringComparison.Ordinal))
                {
                    values[key.Replace("__", ":", StringComparison.Ordinal)] =
                        Convert.ToString(entry.Value, CultureInfo.InvariantCulture);
                }
            }
        }

        return values;
    }

    private static (bool? ServiceMode, bool ValidateConfigOnly, string[] FilteredArgs) ParseCliArguments(string[] args)
    {
        bool? serviceMode = null;
        bool validateConfigOnly = false;
        var filtered = new List<string>(args.Length);

        foreach (string arg in args)
        {
            if (string.Equals(arg, WindowsServiceFlag, StringComparison.OrdinalIgnoreCase))
            {
                serviceMode = true;
                continue;
            }

            if (arg.StartsWith(WindowsServiceFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                string rawValue = arg[(WindowsServiceFlag.Length + 1)..];
                if (!bool.TryParse(rawValue, out bool parsed))
                {
                    throw new ArgumentException($"{WindowsServiceFlag} must be true or false when a value is supplied.");
                }

                serviceMode = parsed;
                continue;
            }

            if (string.Equals(arg, ValidateConfigOnlyFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (validateConfigOnly)
                {
                    throw new ArgumentException($"{ValidateConfigOnlyFlag} cannot be specified more than once.");
                }

                validateConfigOnly = true;
                continue;
            }

            if (arg.StartsWith(ValidateConfigOnlyFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"{ValidateConfigOnlyFlag} does not accept a value.");
            }

            filtered.Add(arg);
        }

        return (serviceMode, validateConfigOnly, filtered.ToArray());
    }

    private static bool ParseOptionalBool(IReadOnlyDictionary<string, string?> settings, string key)
    {
        if (!settings.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (bool.TryParse(raw.Trim(), out bool parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException($"{key} must be a boolean.");
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string?> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    Flatten(
                        property.Value,
                        prefix.Length == 0 ? property.Name : prefix + ":" + property.Name,
                        target);
                }
                break;

            case JsonValueKind.Array:
                target[prefix] = string.Join(
                    ",",
                    element.EnumerateArray().Select(item => item.GetString() ?? string.Empty));
                break;

            case JsonValueKind.String:
                target[prefix] = element.GetString();
                break;

            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                target[prefix] = element.ToString();
                break;
        }
    }

    private sealed class SesFeedbackHostedService : BackgroundService
    {
        private readonly SesFeedbackWorkerOptions _options;
        private readonly Func<SesFeedbackWorkerOptions, ISesFeedbackQueue> _queueFactory;
        private readonly Func<SesFeedbackWorkerOptions, ISesFeedbackPersistence> _persistenceFactory;
        private readonly TimeProvider _clock;
        private readonly Action<string> _log;

        public SesFeedbackHostedService(
            SesFeedbackWorkerOptions options,
            Func<SesFeedbackWorkerOptions, ISesFeedbackQueue> queueFactory,
            Func<SesFeedbackWorkerOptions, ISesFeedbackPersistence> persistenceFactory,
            TimeProvider clock,
            Action<string> log)
        {
            _options = options;
            _queueFactory = queueFactory;
            _persistenceFactory = persistenceFactory;
            _clock = clock;
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            ISesFeedbackQueue queue = _queueFactory(_options);
            try
            {
                var worker = new SesFeedbackWorker(
                    _options,
                    queue,
                    () => _persistenceFactory(_options),
                    _clock,
                    _log);

                await worker.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                await DisposeQueueAsync(queue).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask DisposeQueueAsync(ISesFeedbackQueue queue)
    {
        if (queue is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (queue is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
