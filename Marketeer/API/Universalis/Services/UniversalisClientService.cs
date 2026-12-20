using Marketeer.API.Universalis.Contracts;
using Marketeer.API.Universalis.Models;
using Marketeer.Core.Logging.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Marketeer.API.Universalis.Services;

public class UniversalisClientService : IUniversalisClient, IDisposable {
    private HttpClient httpClient;
    private ILoggerService logger;
    private CancellationTokenSource disposeCts = new();

    public UniversalisClientService(ILoggerService logger, HttpMessageHandler? handler = null) {
        this.logger = logger;

        var httpHandler = handler ?? new HttpClientHandler {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        this.httpClient = new HttpClient(httpHandler) {
            BaseAddress = new Uri("https://universalis.app/api/v2/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        this.httpClient.DefaultRequestHeaders.Add("User-Agent", "Marketeer/1.0.0.0 (Dalamud Plugin)");
    }

    public async Task<IReadOnlyList<UniversalisItemData>> FetchDataAsync(IEnumerable<uint> baseItemIds, uint worldId) {
        var results = new List<UniversalisItemData>();
        var idsList = baseItemIds.Distinct().ToList();

        if (idsList.Count == 0) return results;

        // Universalis API v2 allows up to 100 comma-separated IDs per request.
        // Maximizing the batch size drastically reduces HTTP overhead and prevents rate limiting.
        int batchSize = 100;
        int maxRetries = 3;

        try {
            for (int i = 0; i < idsList.Count; i += batchSize) {
                var batch = idsList.Skip(i).Take(batchSize).ToList();
                var idsString = string.Join(",", batch);

                var cancellationToken = this.disposeCts.Token;
                string? content = null;
                bool success = false;
                bool is404 = false;
                int attemptsUsed = 0;

                for (int attempt = 1; attempt <= maxRetries; attempt++) {
                    attemptsUsed = attempt;
                    try {
                        using var response = await this.httpClient.GetAsync($"{worldId}/{idsString}?entries=10", cancellationToken);

                        if (response.IsSuccessStatusCode) {
                            content = await response.Content.ReadAsStringAsync(cancellationToken);
                            success = true;
                            break;
                        }

                        if (response.StatusCode == HttpStatusCode.NotFound) {
                            is404 = true;
                            success = true;
                            break;
                        }

                        if (this.IsTransientError(response.StatusCode)) {
                            if (attempt < maxRetries) {
                                this.logger.Warning($"Universalis API returned {response.StatusCode} for batch on world {worldId} (Attempt {attempt}/{maxRetries}). Retrying in {attempt * 2}s...");
                                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                            }
                            else {
                                this.logger.Warning($"Universalis API returned {response.StatusCode} for batch on world {worldId} (Attempt {attempt}/{maxRetries}).");
                            }
                        }
                        else {
                            this.logger.Warning($"Universalis API returned {response.StatusCode} for batch on world {worldId}. Skipping batch.");
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                        return results; // Abort cleanly if plugin is disposing/reloading
                    }
                    catch (TaskCanceledException) {
                        if (attempt < maxRetries) {
                            this.logger.Warning($"Universalis API request timed out for batch on world {worldId} (Attempt {attempt}/{maxRetries}). Retrying...");
                            await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                        }
                        else {
                            this.logger.Warning($"Universalis API request timed out for batch on world {worldId} (Attempt {attempt}/{maxRetries}).");
                        }
                    }
                    catch (ObjectDisposedException) {
                        return results; // Abort entirely and silently if plugin reloads
                    }
                    catch (Exception ex) {
                        // Downgraded to Warning: Transient network issues are not fatal plugin errors
                        this.logger.Warning($"Exception during Universalis API call for batch on world {worldId} (Attempt {attempt}/{maxRetries}): {ex.Message}");
                        if (attempt < maxRetries) {
                            await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                        }
                    }
                }

                if (!success) {
                    this.logger.Warning($"Failed to fetch data from Universalis for batch on world {worldId} after {attemptsUsed} attempts.");
                    continue;
                }

                if (is404 || content == null) continue;

                if (batch.Count == 1) {
                    var data = JsonSerializer.Deserialize<UniversalisResponse>(content);
                    this.ExtractData(data, batch[0], results);
                }
                else {
                    var multiData = JsonSerializer.Deserialize<UniversalisMultiResponse>(content);
                    if (multiData?.Items != null) {
                        foreach (var id in batch) {
                            if (multiData.Items.TryGetValue(id, out var data)) this.ExtractData(data, id, results);
                        }
                    }
                }
            }
        }
        catch (Exception ex) {
            this.logger.Warning($"Critical failure while processing Universalis API data for world {worldId}: {ex.Message}");
        }

        return results;
    }

    private bool IsTransientError(HttpStatusCode statusCode) {
        return statusCode == HttpStatusCode.GatewayTimeout ||
               statusCode == HttpStatusCode.BadGateway ||
               statusCode == HttpStatusCode.ServiceUnavailable ||
               statusCode == HttpStatusCode.TooManyRequests ||
               statusCode == HttpStatusCode.RequestTimeout;
    }

    private void ExtractData(UniversalisResponse? data, uint baseItemId, List<UniversalisItemData> results) {
        if (data != null) {
            var itemData = new UniversalisItemData {
                BaseItemId = baseItemId,
                AveragePriceNq = (uint)Math.Round(Math.Max(0, data.AveragePriceNq)),
                AveragePriceHq = (uint)Math.Round(Math.Max(0, data.AveragePriceHq)),
                NqSaleVelocity = data.NqSaleVelocity,
                HqSaleVelocity = data.HqSaleVelocity
            };

            if (data.Listings != null) {
                foreach (var listing in data.Listings) {
                    itemData.Listings.Add(new LowestPriceResult {
                        ItemId = listing.IsHq ? baseItemId + 1000000u : baseItemId,
                        Price = listing.PricePerUnit,
                        RetainerName = listing.RetainerName ?? string.Empty,
                        IsHq = listing.IsHq
                    });
                }
            }
            results.Add(itemData);
        }
    }

    public void Dispose() {
        this.disposeCts.Cancel();
        this.httpClient?.Dispose();
        this.disposeCts.Dispose();
    }
}