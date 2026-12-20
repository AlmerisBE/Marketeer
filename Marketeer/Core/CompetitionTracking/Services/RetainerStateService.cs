using Dalamud.Plugin.Services;
using Marketeer.Core.CompetitionTracking.Contracts;
using Marketeer.Core.CompetitionTracking.Models;
using Marketeer.Core.Configuration.Contracts;
using System.Collections.Generic;
using System.Linq;

namespace Marketeer.Core.CompetitionTracking.Services;

public class RetainerStateService : IRetainerStateService {
    private IConfigurationService configurationService;
    private IObjectTable objectTable;
    private List<RetainerListing> currentListings;

    public event System.Action<IEnumerable<RetainerListing>>? ListingsUpdated;

    public RetainerStateService(IConfigurationService configurationService, IObjectTable objectTable) {
        this.configurationService = configurationService;
        this.objectTable = objectTable;
        this.currentListings = new List<RetainerListing>();
    }

    public IReadOnlyList<RetainerListing> GetCurrentListings() {
        if (this.currentListings.Any()) {
            return this.currentListings;
        }

        var localPlayer = this.objectTable.LocalPlayer;
        if (localPlayer == null || localPlayer.HomeWorld.RowId == 0) return new List<RetainerListing>();

        var playerName = localPlayer.Name.TextValue;
        var worldId = localPlayer.HomeWorld.RowId;
        var characterKey = $"{playerName}_{worldId}";

        var config = this.configurationService.GetConfig();
        var extractedListings = new List<RetainerListing>();

        lock (config) {
            if (!config.FinancialRecords.TryGetValue(characterKey, out var characterData)) return extractedListings;

            foreach (var retainer in characterData.Retainers.Values) {
                foreach (var listingKvp in retainer.MarketListings) {
                    extractedListings.Add(new RetainerListing {
                        SlotIndex = listingKvp.Key,
                        ItemId = listingKvp.Value.ItemId,
                        Quantity = listingKvp.Value.Quantity,
                        RetainerName = retainer.Name,
                        CurrentPrice = listingKvp.Value.PricePerUnit,
                        IsHq = listingKvp.Value.IsHq
                    });
                }
            }
        }
        return extractedListings;
    }

    public void UpdateListings(IEnumerable<RetainerListing> listings) {
        this.currentListings = listings.ToList();
        this.ListingsUpdated?.Invoke(this.currentListings);
    }

    public IReadOnlyList<CharacterMarketData> GetAllCharactersListings() {
        var config = this.configurationService.GetConfig();
        var result = new List<CharacterMarketData>();

        lock (config) {
            foreach (var charData in config.FinancialRecords.Values) {
                var marketData = new CharacterMarketData {
                    CharacterName = charData.CharacterName,
                    HomeWorldId = charData.HomeWorldId
                };

                foreach (var retainer in charData.Retainers.Values) {
                    foreach (var listingKvp in retainer.MarketListings) {
                        marketData.Listings.Add(new RetainerListing {
                            SlotIndex = listingKvp.Key,
                            ItemId = listingKvp.Value.ItemId,
                            Quantity = listingKvp.Value.Quantity,
                            RetainerName = retainer.Name,
                            CurrentPrice = listingKvp.Value.PricePerUnit,
                            IsHq = listingKvp.Value.IsHq
                        });
                    }
                }

                result.Add(marketData);
            }
        }

        return result;
    }
}