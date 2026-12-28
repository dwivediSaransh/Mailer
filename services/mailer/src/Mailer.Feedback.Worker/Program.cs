using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Amazon.SQS;
using Mailer.Feedback.Worker;
using Mailer.Infrastructure;

Dictionary<string, string?> settings = LoadConfiguration();

SesFeedbackWorkerOptions options;
try
{
    options = SesFeedbackWorkerOptions.Parse(settings);
}
catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

if (!options.LiveProviderRouteEnabled)
{
    Console.WriteLine(
        $"Mailer.Feedback.Worker validated configuration for {options.Region} ({options.TenantId}/{options.AppId}/{options.StreamId}); " +
        "live provider route is disabled at release. Halting safely before creating AWS clients.");
    return 0;
}

if (options.RuntimeMode != RuntimeMode.Remote)
{
    Console.Error.WriteLine("Mailer.Feedback.Worker requires RuntimeMode=Remote when LiveProviderRouteEnabled=true.");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

using IAmazonSQS sqs = AwsSesFeedbackQueue.CreateDefaultSqsClient(options);
var queue = new AwsSesFeedbackQueue(sqs, options);
var worker = new SesFeedbackWorker(
    options,
    queue,
    () => PostgresSesFeedbackPersistence.Create(options, TimeProvider.System),
    TimeProvider.System,
    Console.WriteLine);

await worker.RunAsync(cts.Token);
return 0;

static Dictionary<string, string?> LoadConfiguration()
{
    var values = new Dictionary<string, string?>(StringComparer.Ordinal);

    foreach (string path in new[] { "appsettings.json", "appsettings.Development.json" })
    {
        if (!File.Exists(path))
        {
            continue;
        }

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Flatten(document.RootElement, string.Empty, values);
    }

    foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
    {
        if (entry.Key is string key && key.StartsWith("Mailer__", StringComparison.Ordinal))
        {
            values[key.Replace("__", ":", StringComparison.Ordinal)] =
                Convert.ToString(entry.Value, CultureInfo.InvariantCulture);
        }
    }

    return values;
}

static void Flatten(JsonElement element, string prefix, Dictionary<string, string?> target)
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
