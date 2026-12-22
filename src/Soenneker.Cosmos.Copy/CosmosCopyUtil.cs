using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Soenneker.Cosmos.Copy.Abstract;
using Soenneker.Cosmos.Copy.Dtos;
using Soenneker.Cosmos.Container.Abstract;
using Soenneker.Cosmos.Container.Setup.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Cosmos.Copy;

public sealed class CosmosCopyUtil : ICosmosCopyUtil
{
    private static readonly Action<ILogger, string, string, DateTimeOffset?, Exception?> _logCopyDatabase =
        LoggerMessage.Define<string, string, DateTimeOffset?>(LogLevel.Information, default,
            "Starting CopyDatabase from {sourceDb} to {destDb}. Global cutoff: {cutoff}");

    private static readonly Action<ILogger, int, string, Exception?> _logExcluded =
        LoggerMessage.Define<int, string>(LogLevel.Information, default,
            "Excluding {count} container(s) from copy: {containers}");

    private static readonly Action<ILogger, string, Exception?> _logCustomCutoffs =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Containers with custom cutoff times: {containers}");

    private static readonly Action<ILogger, string, Exception?> _logContainersDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Finished deleting containers in destination database {destDb}");

    private static readonly Action<ILogger, string, Exception?> _logSkipped =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Skipping excluded container: {container}");

    private static readonly Action<ILogger, string, string, Exception?> _logDatabaseCopied =
        LoggerMessage.Define<string, string>(LogLevel.Information, default,
            "Completed CopyDatabase from {sourceDb} to {destDb}");

    private static readonly Action<ILogger, string, string, string, string, DateTimeOffset?, Exception?> _logCopyContainer =
        LoggerMessage.Define<string, string, string, string, DateTimeOffset?>(LogLevel.Information, default,
            "Starting CopyContainer from {sourceDb}/{sourceContainer} to {destDb}/{destContainer}. Cutoff: {cutoff}");

    private static readonly Action<ILogger, string, Exception?> _logQuery =
        LoggerMessage.Define<string>(LogLevel.Debug, default,
            "Querying source with: {query}");

    private static readonly Action<ILogger, DateTimeOffset?, Exception?> _logCutoff =
        LoggerMessage.Define<DateTimeOffset?>(LogLevel.Debug, default,
            "Applied cutoff parameter: {cutoff}");

    private static readonly Action<ILogger, string, string, long, TimeSpan, Exception?> _logContainerCopied =
        LoggerMessage.Define<string, string, long, TimeSpan>(LogLevel.Information, default,
            "Completed CopyContainer to {destDb}/{destContainer}. Total items copied: {copied}. Duration: {duration}");

    private static readonly Action<ILogger, int, int, string, Exception?> _logPage =
        LoggerMessage.Define<int, int, string>(LogLevel.Information, default, "Processing page {pageIndex} with {count} items from {sourceContainer}",
            new LogDefineOptions { SkipEnabledCheck = true });

    private readonly ILogger<CosmosCopyUtil> _logger;
    private readonly ICosmosContainerUtil _containerUtil;
    private readonly ICosmosContainerSetupUtil _containerSetupUtil;

    public CosmosCopyUtil(ILogger<CosmosCopyUtil> logger, ICosmosContainerUtil containerUtil, ICosmosContainerSetupUtil containerSetupUtil)
    {
        _logger = logger;
        _containerUtil = containerUtil;
        _containerSetupUtil = containerSetupUtil;
    }

    public async ValueTask CopyDatabase(string sourceEndpoint, string sourceAccountKey, string sourceDatabaseName, string destinationEndpoint,
        string destinationAccountKey, string destinationDatabaseName, DateTimeOffset? cutoffUtc = null, int numTasks = 50,
        IEnumerable<ContainerCopyConfig>? containerConfigs = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(numTasks, 1);

        if (IsSameDatabase(sourceEndpoint, sourceDatabaseName, destinationEndpoint, destinationDatabaseName))
            throw new InvalidOperationException("The source and destination databases must be different because the destination is cleared before copying.");

        if (_logger.IsEnabled(LogLevel.Information))
            _logCopyDatabase(_logger, sourceDatabaseName, destinationDatabaseName,
                cutoffUtc, null);

        // Build a dictionary for quick lookup of container configurations (case-insensitive)
        Dictionary<string, ContainerCopyConfig>? configDict = null;
        if (containerConfigs != null)
        {
            configDict = containerConfigs.ToDictionary(c => c.ContainerName, c => c, StringComparer.OrdinalIgnoreCase);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                List<string>? excluded = null;
                List<string>? custom = null;
                foreach (ContainerCopyConfig config in configDict.Values)
                {
                    if (config.Exclude)
                        (excluded ??= []).Add(config.ContainerName);
                    else if (config.CutoffUtc.HasValue)
                        (custom ??= []).Add($"{config.ContainerName} (cutoff: {config.CutoffUtc})");
                }

                if (excluded is not null)
                    _logExcluded(_logger, excluded.Count, string.Join(", ", excluded), null);
                if (custom is not null)
                    _logCustomCutoffs(_logger, string.Join(", ", custom), null);
            }
        }

        await _containerUtil.DeleteAll(destinationEndpoint, destinationAccountKey, destinationDatabaseName, cancellationToken)
                            .NoSync();

        if (_logger.IsEnabled(LogLevel.Information))
            _logContainersDeleted(_logger, destinationDatabaseName, null);

        // Enumerate source containers, create in dest, then copy contents
        IReadOnlyList<ContainerProperties> sourceContainers = await _containerUtil
                                                                    .GetAll(sourceEndpoint, sourceAccountKey, sourceDatabaseName, cancellationToken)
                                                                    .NoSync();

        foreach (ContainerProperties props in sourceContainers)
        {
            // Check if container has specific configuration
            if (configDict != null && configDict.TryGetValue(props.Id, out ContainerCopyConfig? config))
            {
                if (config.Exclude)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                        _logSkipped(_logger, props.Id, null);
                    continue;
                }

                // Use container-specific cutoff if provided, otherwise fall back to global cutoff
                DateTimeOffset? containerCutoff = config.CutoffUtc ?? cutoffUtc;
                await CopyContainer(sourceEndpoint, sourceAccountKey, sourceDatabaseName, props.Id, destinationEndpoint, destinationAccountKey,
                        destinationDatabaseName, props.Id, containerCutoff, numTasks, cancellationToken)
                    .NoSync();
            }
            else
            {
                // No specific config, use global cutoff
                await CopyContainer(sourceEndpoint, sourceAccountKey, sourceDatabaseName, props.Id, destinationEndpoint, destinationAccountKey,
                        destinationDatabaseName, props.Id, cutoffUtc, numTasks, cancellationToken)
                    .NoSync();
            }
        }

        if (_logger.IsEnabled(LogLevel.Information))
            _logDatabaseCopied(_logger, sourceDatabaseName, destinationDatabaseName, null);
    }

    private static bool IsSameDatabase(string sourceEndpoint, string sourceDatabaseName, string destinationEndpoint, string destinationDatabaseName)
    {
        var sourceUri = new Uri(sourceEndpoint);
        var destinationUri = new Uri(destinationEndpoint);

        return Uri.Compare(sourceUri, destinationUri, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.SafeUnescaped,
                   StringComparison.OrdinalIgnoreCase) == 0 &&
               string.Equals(sourceDatabaseName, destinationDatabaseName, StringComparison.Ordinal);
    }

    public async ValueTask CopyContainer(string sourceEndpoint, string sourceAccountKey, string sourceDatabaseName, string sourceContainerName,
        string destinationEndpoint, string destinationAccountKey, string destinationDatabaseName, string destinationContainerName,
        DateTimeOffset? cutoffUtc = null, int numTasks = 50, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(numTasks, 1);

        if (_logger.IsEnabled(LogLevel.Information))
            _logCopyContainer(_logger, sourceDatabaseName,
                sourceContainerName, destinationDatabaseName, destinationContainerName, cutoffUtc, null);


        Microsoft.Azure.Cosmos.Container sourceContainer = await _containerUtil
                                                                 .Get(sourceEndpoint, sourceAccountKey, sourceDatabaseName, sourceContainerName,
                                                                     cancellationToken)
                                                                 .NoSync();

        ContainerResponse containerResponse = await _containerSetupUtil
                                                    .Ensure(destinationEndpoint, destinationAccountKey, destinationDatabaseName, destinationContainerName,
                                                        cancellationToken)
                                                    .NoSync()
                                                ?? throw new InvalidOperationException(
                                                    $"Could not ensure destination container '{destinationDatabaseName}/{destinationContainerName}'.");

        Microsoft.Azure.Cosmos.Container destContainer = containerResponse.Container;

        string queryText = cutoffUtc.HasValue ? "SELECT * FROM c WHERE c.createdAt >= @cutoff" : "SELECT * FROM c";
        if (_logger.IsEnabled(LogLevel.Debug))
            _logQuery(_logger, queryText, null);

        var queryDef = new QueryDefinition(queryText);

        if (cutoffUtc.HasValue)
        {
            queryDef.WithParameter("@cutoff", cutoffUtc.Value);
            if (_logger.IsEnabled(LogLevel.Debug))
                _logCutoff(_logger, cutoffUtc, null);
        }

        using FeedIterator<JsonElement>? feedIterator = sourceContainer.GetItemQueryIterator<JsonElement>(queryDef);

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = numTasks, CancellationToken = cancellationToken };
        var writeOptions = new ItemRequestOptions { EnableContentResponseOnWrite = false };
        Func<JsonElement, CancellationToken, ValueTask> copyItem = (doc, token) =>
            new(destContainer.UpsertItemAsync(doc, requestOptions: writeOptions, cancellationToken: token));
        long copied = 0;
        var pageIndex = 0;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        while (feedIterator.HasMoreResults)
        {
            pageIndex++;
            FeedResponse<JsonElement> page = await feedIterator.ReadNextAsync(cancellationToken)
                                                               .NoSync();

            if (_logger.IsEnabled(LogLevel.Information))
                _logPage(_logger, pageIndex, page.Count, sourceContainerName, null);
            if (page.Count == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }

            // Keep workers busy as individual writes finish, and settle them before releasing this page.
            await Parallel.ForEachAsync(page.Resource, parallelOptions, copyItem).NoSync();
            copied += page.Count;
        }

        TimeSpan duration = DateTimeOffset.UtcNow - startedAt;
        if (_logger.IsEnabled(LogLevel.Information))
            _logContainerCopied(_logger, destinationDatabaseName, destinationContainerName, copied, duration, null);
    }

}
